using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using PostHogUnity;
using PostHogUnity.SessionReplay;

namespace PostHogUnity.Tests
{
    public class ReplaySettingsTests
    {
        static Dictionary<string, object> Answer(object sessionRecording) =>
            new() { ["flags"] = new Dictionary<string, object>(), ["sessionRecording"] = sessionRecording };

        [Fact]
        public void AnAnswerWithoutTheKeyLeavesTheSettingUnknown()
        {
            Assert.Null(ReplaySettings.FromFlagsResponse(new Dictionary<string, object> { ["flags"] = null }));
        }

        [Fact]
        public void FalseIsOff()
        {
            var settings = ReplaySettings.FromFlagsResponse(Answer(false));
            Assert.False(settings.Enabled);
        }

        [Fact]
        public void ReadsTheProjectsSettingAsPostHogSendsIt()
        {
            var settings = ReplaySettings.FromFlagsResponse(
                Answer(
                    new Dictionary<string, object>
                    {
                        ["endpoint"] = "/s/",
                        ["sampleRate"] = "0.25",
                        ["minimumDurationMilliseconds"] = 5000L,
                        ["linkedFlag"] = null,
                    }
                )
            );
            Assert.True(settings.Enabled);
            Assert.Equal(0.25, settings.SampleRate);
            Assert.Equal(5000, settings.MinimumDurationMs);
            Assert.Null(settings.LinkedFlag);
        }

        [Fact]
        public void NullsMeanEverySessionAtOnce()
        {
            var settings = ReplaySettings.FromFlagsResponse(
                Answer(
                    new Dictionary<string, object>
                    {
                        ["sampleRate"] = null,
                        ["minimumDurationMilliseconds"] = null,
                    }
                )
            );
            Assert.Equal(1.0, settings.SampleRate);
            Assert.Equal(0, settings.MinimumDurationMs);
            Assert.True(settings.Samples("any"));
        }

        [Fact]
        public void SamplesAboutTheRateAndTheSameSessionAlike()
        {
            var settings = new ReplaySettings { Enabled = true, SampleRate = 0.3 };
            var ids = Enumerable.Range(0, 4000).Select(i => $"01a2{i:x8}-0000-7000-8000-000000000000").ToList();
            var share = ids.Count(settings.Samples) / (double)ids.Count;
            Assert.InRange(share, 0.25, 0.35);
            Assert.All(ids.Take(50), id => Assert.Equal(settings.Samples(id), settings.Samples(id)));
            Assert.False(new ReplaySettings { SampleRate = 0 }.Samples("x"));
        }

        [Fact]
        public void TheLinkedFlagMustBeOn()
        {
            var flags = new Dictionary<string, object> { ["on"] = true, ["off"] = false, ["multi"] = "test" };
            object Get(string key) => flags.TryGetValue(key, out var value) ? value : null;

            Assert.True(new ReplaySettings { LinkedFlag = "on" }.LinkedFlagAllows(Get));
            Assert.False(new ReplaySettings { LinkedFlag = "off" }.LinkedFlagAllows(Get));
            Assert.False(new ReplaySettings { LinkedFlag = "missing" }.LinkedFlagAllows(Get));
            Assert.True(new ReplaySettings { LinkedFlag = "multi", LinkedFlagVariant = "test" }.LinkedFlagAllows(Get));
            Assert.False(new ReplaySettings { LinkedFlag = "multi", LinkedFlagVariant = "control" }.LinkedFlagAllows(Get));
            Assert.True(new ReplaySettings().LinkedFlagAllows(Get));
        }

        [Fact]
        public void ReadsALinkedFlagWithItsVariant()
        {
            var settings = ReplaySettings.FromFlagsResponse(
                Answer(
                    new Dictionary<string, object>
                    {
                        ["linkedFlag"] = new Dictionary<string, object> { ["flag"] = "rec", ["variant"] = "on" },
                    }
                )
            );
            Assert.Equal("rec", settings.LinkedFlag);
            Assert.Equal("on", settings.LinkedFlagVariant);
        }

        [Fact]
        public void IsKeptAcrossLaunches()
        {
            var settings = new ReplaySettings
            {
                Enabled = true,
                SampleRate = 0.5,
                MinimumDurationMs = 5000,
                LinkedFlag = "rec",
            };
            var read = ReplaySettings.FromJson(settings.ToJson());
            Assert.True(read.Enabled);
            Assert.Equal(0.5, read.SampleRate);
            Assert.Equal(5000, read.MinimumDurationMs);
            Assert.Equal("rec", read.LinkedFlag);
            Assert.Null(ReplaySettings.FromJson(""));
            Assert.Null(ReplaySettings.FromJson("not json"));
        }
    }

    public class ReplayQueueHoldAndBackgroundTests
    {
        long now;
        readonly List<List<string>> sent = new();
        int status = 200;

        ReplayQueue Queue(long minimumMs = 0)
        {
            var queue = new ReplayQueue(
                new PostHogSessionReplayConfig { FlushAt = 1000, MaxQueueSize = 1000 },
                "phc_test",
                "https://example.test",
                () => "distinct",
                () => "session"
            )
            {
                MinimumDurationMs = minimumMs,
                NowMs = () => now,
                SendBlocking = body =>
                {
                    sent.Add(Uuids(body));
                    return status;
                },
            };
            queue.Start(null);
            return queue;
        }

        static List<string> Uuids(byte[] gzipped)
        {
            using var input = new GZipStream(new MemoryStream(gzipped), CompressionMode.Decompress);
            using var reader = new StreamReader(input, Encoding.UTF8);
            var json = reader.ReadToEnd();
            return ((List<object>)JsonSerializer.DeserializeDictionary("{\"batch\":" + json + "}")["batch"])
                .Cast<Dictionary<string, object>>()
                .Select(evt => (string)evt["uuid"])
                .ToList();
        }

        void Frame(ReplayQueue queue, long atMs)
        {
            now = atMs;
            queue.Enqueue(new List<RREvent> { RREvent.CreateMeta(100, 200, "s", atMs) });
        }

        [Fact]
        public void HoldsASessionUnderTheMinimum()
        {
            var queue = Queue(5000);
            for (long t = 0; t < 5000; t += 1000)
                Frame(queue, t);

            Assert.True(queue.IsHeld);
            queue.FlushOnBackground().Wait();
            Assert.Empty(sent);
            Assert.Equal(5, queue.Count);
        }

        [Fact]
        public void SendsEverythingOnceTheMinimumIsReached()
        {
            var queue = Queue(5000);
            for (long t = 0; t <= 5000; t += 1000)
                Frame(queue, t);

            Assert.False(queue.IsHeld);
            queue.FlushOnBackground().Wait();
            Assert.Equal(6, sent.SelectMany(batch => batch).Count());
            Assert.Equal(0, queue.Count);
        }

        [Fact]
        public void AClearedSessionIsHeldAgain()
        {
            var queue = Queue(5000);
            for (long t = 0; t <= 5000; t += 1000)
                Frame(queue, t);
            Assert.False(queue.IsHeld);

            queue.Clear();
            Frame(queue, 6000);
            Assert.True(queue.IsHeld);
        }

        [Fact]
        public void TheBackgroundFlushLeavesTheCoroutinesBatchToIt()
        {
            var queue = Queue();
            for (long t = 0; t < 15; t++)
                Frame(queue, t);

            var coroutineBatch = queue.TakeBatch();
            Assert.Equal(10, coroutineBatch.Count);

            queue.FlushOnBackground().Wait();
            var sentIds = sent.SelectMany(batch => batch).ToList();
            Assert.Equal(5, sentIds.Count);
            Assert.Empty(sentIds.Intersect(coroutineBatch.Select(evt => evt.Uuid)));
            Assert.Equal(10, queue.Count);
        }

        [Fact]
        public void AFailedSendKeepsTheFramesAndAClientErrorDropsThem()
        {
            var queue = Queue();
            Frame(queue, 0);

            status = 503;
            queue.FlushOnBackground().Wait();
            Assert.Equal(1, queue.Count);

            status = 400;
            queue.FlushOnBackground().Wait();
            Assert.Equal(0, queue.Count);
        }
    }
}
