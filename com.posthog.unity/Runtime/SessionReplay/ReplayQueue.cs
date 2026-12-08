using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace PostHogUnity.SessionReplay
{
    /// <summary>
    /// Manages the replay event queue with batching and automatic flushing.
    /// Sends snapshot events to the /s/ endpoint (separate from regular events).
    /// </summary>
    class ReplayQueue
    {
        readonly PostHogSessionReplayConfig _config;
        readonly string _apiKey;
        readonly string _host;
        readonly Func<string> _getDistinctId;
        readonly Func<string> _getSessionId;
        readonly object _lock = new();

        readonly List<SnapshotEvent> _queue = new();
        bool _isRunning;
        bool _isFlushing;
        Coroutine _flushTimerCoroutine;
        MonoBehaviour _coroutineRunner;
        DateTime? _pausedUntil;
        int _retryCount;

        // The events of a batch being sent: the coroutine flush and the background flush each
        // take only events not in it, so no event is sent twice.
        readonly HashSet<string> _inFlight = new();

        // Frames are held on the device until the session has recorded the project's minimum
        // duration: a shorter session is never sent. Once reached, the session is released.
        long _heldSinceMs = -1;
        long _lastEnqueuedMs;
        bool _released;

        /// <summary>The project's minimum session duration; 0 sends at once.</summary>
        public long MinimumDurationMs { get; set; }

        // Tests replace the clock and the blocking sender.
        internal Func<long> NowMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal Func<byte[], int> SendBlocking;

        static readonly HttpClient BlockingHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };

        const int TimeoutSeconds = 30;
        const int RetryDelaySeconds = 5;
        const int MaxRetryDelaySeconds = 30;
        const int MaxBatchSize = 10; // Snapshots are large, so smaller batches

        public ReplayQueue(
            PostHogSessionReplayConfig config,
            string apiKey,
            string host,
            Func<string> getDistinctId,
            Func<string> getSessionId
        )
        {
            _config = config;
            _apiKey = apiKey;
            _host = host.TrimEnd('/');
            _getDistinctId = getDistinctId;
            _getSessionId = getSessionId;
        }

        /// <summary>
        /// Starts the automatic flush timer.
        /// </summary>
        public void Start(MonoBehaviour coroutineRunner)
        {
            _coroutineRunner = coroutineRunner;
            _isRunning = true;
            StartFlushTimer();
            PostHogLogger.Debug("ReplayQueue started");
        }

        /// <summary>
        /// Stops the automatic flush timer.
        /// </summary>
        public void Stop()
        {
            _isRunning = false;
            StopFlushTimer();
            PostHogLogger.Debug("ReplayQueue stopped");
        }

        /// <summary>
        /// Enqueues a snapshot event for sending.
        /// </summary>
        public void Enqueue(List<RREvent> snapshotData)
        {
            if (snapshotData == null || snapshotData.Count == 0)
                return;

            var sessionId = _getSessionId();
            if (string.IsNullOrEmpty(sessionId))
            {
                PostHogLogger.Warning("No session ID available, skipping replay event");
                return;
            }

            var evt = new SnapshotEvent
            {
                Uuid = UuidV7.Generate(),
                Timestamp = DateTime.UtcNow.ToString("o"),
                DistinctId = _getDistinctId(),
                SessionId = sessionId,
                SnapshotData = snapshotData,
            };

            lock (_lock)
            {
                var now = NowMs();
                if (_heldSinceMs < 0)
                    _heldSinceMs = now;
                _lastEnqueuedMs = now;

                if (_queue.Count >= _config.MaxQueueSize && !_inFlight.Contains(_queue[0].Uuid))
                {
                    _queue.RemoveAt(0);
                    PostHogLogger.Warning(
                        $"Replay queue full ({_config.MaxQueueSize}), dropped oldest event"
                    );
                }

                _queue.Add(evt);
                PostHogLogger.Debug($"Enqueued replay event with {snapshotData.Count} snapshots");
            }

            FlushIfOverThreshold();
        }

        /// <summary>
        /// Gets the current number of events in the queue.
        /// </summary>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _queue.Count;
                }
            }
        }

        /// <summary>
        /// Flushes all events in the queue.
        /// </summary>
        public void Flush()
        {
            if (!_isRunning)
            {
                PostHogLogger.Debug("ReplayQueue not running, skipping flush");
                return;
            }

            if (_coroutineRunner != null)
            {
                _coroutineRunner.StartCoroutine(FlushCoroutine());
            }
        }

        /// <summary>
        /// Clears all events from the queue.
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _queue.Clear();
                _heldSinceMs = -1;
                _released = false;
                PostHogLogger.Debug("Replay queue cleared");
            }
        }

        /// <summary>
        /// Whether the session's frames are still held because it is shorter than the minimum.
        /// </summary>
        internal bool IsHeld
        {
            get
            {
                lock (_lock)
                {
                    if (_released || MinimumDurationMs <= 0)
                        return false;
                    if (_heldSinceMs >= 0 && _lastEnqueuedMs - _heldSinceMs >= MinimumDurationMs)
                        _released = true;
                    return !_released;
                }
            }
        }

        // Takes up to MaxBatchSize events not being sent by the other flush, and marks them.
        internal List<SnapshotEvent> TakeBatch()
        {
            lock (_lock)
            {
                var batch = new List<SnapshotEvent>();
                foreach (var evt in _queue)
                {
                    if (_inFlight.Contains(evt.Uuid))
                        continue;
                    batch.Add(evt);
                    if (batch.Count >= MaxBatchSize)
                        break;
                }
                foreach (var evt in batch)
                    _inFlight.Add(evt.Uuid);
                return batch;
            }
        }

        void EndBatch(List<SnapshotEvent> batch, bool remove)
        {
            lock (_lock)
            {
                var ids = new HashSet<string>();
                foreach (var evt in batch)
                {
                    _inFlight.Remove(evt.Uuid);
                    ids.Add(evt.Uuid);
                }
                if (remove)
                    _queue.RemoveAll(evt => ids.Contains(evt.Uuid));
            }
        }

        /// <summary>
        /// Sends the queue from a worker thread when the app goes to the background: a
        /// coroutine would wait for the player loop, which stops there, and the last frames of a
        /// player who never comes back would be lost. Ignores the retry pause, as the event
        /// queue's background flush does. A session still under the minimum stays held.
        /// </summary>
        public Task FlushOnBackground()
        {
            if (!_isRunning || IsHeld)
                return Task.CompletedTask;
#if UNITY_WEBGL && !UNITY_EDITOR
            Flush();
            return Task.CompletedTask;
#else
            return Task.Run(FlushBlocking);
#endif
        }

        internal void FlushBlocking()
        {
            while (true)
            {
                var batch = TakeBatch();
                if (batch.Count == 0)
                    return;

                bool sent = false;
                bool drop = false;
                try
                {
                    int status = (SendBlocking ?? SendHttpBlocking)(Payload(batch));
                    sent = status >= 200 && status < 300;
                    drop = !sent && ShouldDeleteEventsOnError(status);
                }
                catch (Exception ex)
                {
                    PostHogLogger.Warning($"Replay background flush failed: {ex.Message}");
                }
                finally
                {
                    EndBatch(batch, sent || drop);
                }

                if (!sent)
                    return;
                PostHogLogger.Debug($"Replay background flush sent {batch.Count} events");
            }
        }

        byte[] Payload(List<SnapshotEvent> events)
        {
            var batchList = new List<Dictionary<string, object>>();
            foreach (var evt in events)
            {
                batchList.Add(evt.ToDictionary(_apiKey));
            }
            return CompressGzip(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(batchList)));
        }

        int SendHttpBlocking(byte[] gzippedBody)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{_host}/s/");
                request.Content = new ByteArrayContent(gzippedBody);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                request.Content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip");
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var response = BlockingHttpClient
                    .SendAsync(request)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
                return (int)response.StatusCode;
            }
            catch (Exception ex)
            {
                PostHogLogger.Warning($"Replay batch send failed: {ex.Message} (status: 0)");
                return 0;
            }
        }

        void FlushIfOverThreshold()
        {
            int count = Count;
            if (count >= _config.FlushAt && !IsHeld)
            {
                PostHogLogger.Debug(
                    $"Replay queue at threshold ({count}/{_config.FlushAt}), triggering flush"
                );
                Flush();
            }
        }

        void StartFlushTimer()
        {
            StopFlushTimer();
            if (_coroutineRunner != null && _isRunning)
            {
                _flushTimerCoroutine = _coroutineRunner.StartCoroutine(FlushTimerCoroutine());
            }
        }

        void StopFlushTimer()
        {
            if (_flushTimerCoroutine != null && _coroutineRunner != null)
            {
                _coroutineRunner.StopCoroutine(_flushTimerCoroutine);
                _flushTimerCoroutine = null;
            }
        }

        IEnumerator FlushTimerCoroutine()
        {
            while (_isRunning)
            {
                yield return new WaitForSeconds(_config.FlushIntervalSeconds);

                if (_isRunning && Count > 0 && !IsHeld)
                {
                    PostHogLogger.Debug("Replay flush timer triggered");
                    yield return FlushCoroutine();
                }
            }
        }

        IEnumerator FlushCoroutine()
        {
            lock (_lock)
            {
                if (_isFlushing)
                {
                    PostHogLogger.Debug("Already flushing replay queue, skipping");
                    yield break;
                }
                _isFlushing = true;
            }

            if (_pausedUntil.HasValue && DateTime.UtcNow < _pausedUntil.Value)
            {
                PostHogLogger.Debug($"Replay queue paused until {_pausedUntil.Value}");
                _isFlushing = false;
                yield break;
            }

            if (Application.internetReachability == NetworkReachability.NotReachable)
            {
                PostHogLogger.Debug("No network connectivity, skipping replay flush");
                _isFlushing = false;
                yield break;
            }

            try
            {
                while (true)
                {
                    if (IsHeld)
                        break;

                    var batch = TakeBatch();
                    if (batch.Count == 0)
                        break;

                    PostHogLogger.Debug($"Flushing batch of {batch.Count} replay events");

                    bool success = false;
                    int statusCode = 0;

                    try
                    {
                        yield return SendBatch(
                            batch,
                            (result, code) =>
                            {
                                success = result;
                                statusCode = code;
                            }
                        );
                    }
                    finally
                    {
                        EndBatch(batch, success || (!success && ShouldDeleteEventsOnError(statusCode)));
                    }

                    if (success)
                    {
                        _retryCount = 0;
                        _pausedUntil = null;
                        PostHogLogger.Debug($"Successfully sent {batch.Count} replay events");
                    }
                    else
                    {
                        if (!ShouldDeleteEventsOnError(statusCode))
                        {
                            // Pause for retry
                            _retryCount++;
                            int delay = Math.Min(
                                _retryCount * RetryDelaySeconds,
                                MaxRetryDelaySeconds
                            );
                            _pausedUntil = DateTime.UtcNow.AddSeconds(delay);
                            PostHogLogger.Warning($"Replay flush failed, retrying in {delay}s");
                        }
                        break;
                    }
                }
            }
            finally
            {
                _isFlushing = false;
            }
        }

        IEnumerator SendBatch(List<SnapshotEvent> events, Action<bool, int> onComplete)
        {
            var url = $"{_host}/s/";

            var batchList = new List<Dictionary<string, object>>();
            foreach (var evt in events)
            {
                batchList.Add(evt.ToDictionary(_apiKey));
            }

            var json = JsonSerializer.Serialize(batchList);
            var bodyBytes = Encoding.UTF8.GetBytes(json);

            var (payloadBytes, useCompression) = PreparePayload(bodyBytes, CompressGzip);
            PostHogLogger.Debug(
                $"Sending replay batch to {url} (size: {payloadBytes.Length} bytes)"
            );

            using var request = new UnityWebRequest(url, "POST");
            request.uploadHandler = new UploadHandlerRaw(payloadBytes);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Accept", "application/json");

            if (useCompression)
            {
                request.SetRequestHeader("Content-Encoding", "gzip");
            }

            request.timeout = TimeoutSeconds;

            yield return request.SendWebRequest();

            int statusCode = (int)request.responseCode;

            if (request.result == UnityWebRequest.Result.Success)
            {
                PostHogLogger.Debug($"Replay batch sent successfully (status: {statusCode})");
                onComplete?.Invoke(true, statusCode);
            }
            else
            {
                PostHogLogger.Warning(
                    $"Replay batch send failed: {request.error} (status: {statusCode})"
                );
                onComplete?.Invoke(false, statusCode);
            }
        }

        internal static (byte[] PayloadBytes, bool UseCompression) PreparePayload(
            byte[] bodyBytes,
            Func<byte[], byte[]> compressGzip
        )
        {
            try
            {
                return (compressGzip(bodyBytes), true);
            }
            catch (Exception ex)
            {
                PostHogLogger.Warning(
                    $"Failed to gzip replay batch, sending uncompressed: {ex.Message}"
                );
                return (bodyBytes, false);
            }
        }

        static byte[] CompressGzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }

        static bool ShouldDeleteEventsOnError(int statusCode)
        {
            // Retry on network errors (0) and redirects (3xx)
            if (statusCode == 0 || (statusCode >= 300 && statusCode < 400))
                return false;

            // Don't retry on client errors (4xx) except 413
            if (statusCode >= 400 && statusCode < 500 && statusCode != 413)
                return true;

            // Retry on 413 (handled by reducing batch size)
            if (statusCode == 413)
                return false;

            // Retry on server errors (5xx)
            if (statusCode >= 500)
                return false;

            return false;
        }
    }

    /// <summary>
    /// Represents a $snapshot event for session replay.
    /// </summary>
    class SnapshotEvent
    {
        public string Uuid { get; set; }
        public string Timestamp { get; set; }
        public string DistinctId { get; set; }
        public string SessionId { get; set; }
        public List<RREvent> SnapshotData { get; set; }

        public Dictionary<string, object> ToDictionary(string apiKey)
        {
            var snapshotDataDicts = new List<Dictionary<string, object>>();
            foreach (var evt in SnapshotData)
            {
                snapshotDataDicts.Add(evt.ToDictionary());
            }

            return new Dictionary<string, object>
            {
                ["uuid"] = Uuid,
                ["event"] = "$snapshot",
                ["distinct_id"] = DistinctId,
                ["timestamp"] = Timestamp,
                ["api_key"] = apiKey,
                ["properties"] = new Dictionary<string, object>
                {
                    ["$snapshot_source"] = "mobile",
                    ["$session_id"] = SessionId,
                    ["$window_id"] = SessionId, // Required for session replay
                    ["$snapshot_data"] = snapshotDataDicts,
                    ["$lib"] = SdkInfo.LibraryName,
                    ["$lib_version"] = SdkInfo.Version,
                },
            };
        }
    }
}
