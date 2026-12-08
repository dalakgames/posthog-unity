using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

// Dalak patch: the whole of it is this file and the three lines DALAK.md lists.
//
// The flush made when the app goes to the background runs on a worker thread, not in a
// coroutine. A coroutine continues only when Unity's player loop runs, and the loop stops
// while the app is in the background: the request is sent and answered, but the events are
// deleted only when the app is next in the foreground. An app killed in the background
// therefore keeps events the server already has and sends them again on its next launch,
// with the same uuid, which the server stores as a second row.
//
// A worker thread deletes the events as soon as the server answers, so the events are at
// risk only for as long as the request takes.
namespace PostHogUnity
{
    partial class EventQueue
    {
        /// <summary>
        /// Flushes the queue when the app goes to the background.
        /// </summary>
        public void FlushOnBackground()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // No threads on WebGL.
            Flush();
#else
            if (!_isRunning)
            {
                PostHogLogger.Debug("EventQueue not running, skipping flush");
                return;
            }

            if (!TryBeginFlush())
            {
                PostHogLogger.Debug("Background flush running, it sends these events too");
                return;
            }

            // Application.internetReachability can only be read on the main thread
            if (Application.internetReachability == NetworkReachability.NotReachable)
            {
                PostHogLogger.Debug("No network connectivity, skipping flush");
                EndFlush();
                return;
            }

            BackgroundTask.Run(() => Task.Run(FlushBlocking));
#endif
        }

        /// <summary>
        /// Sends every batch in the queue on the calling thread, which is never the main
        /// one. The caller holds the flush (<see cref="TryBeginFlush"/>); it is released here.
        /// Mirrors <see cref="FlushCoroutine"/>, which is the reference for the handling of
        /// each result.
        /// </summary>
        internal void FlushBlocking()
        {
            bool ended = false;
            try
            {
                // Not held back by the retry pause of an earlier failure, which the coroutine
                // keeps to: this may be the last chance to send before the app is killed, and a
                // send cut off by the previous background fails (status 0) and pauses the queue
                // for 5 s, so a player who leaves again within those seconds kept every event on
                // the device. A failure here still sets the pause, for the coroutine.

                // Process all batches
                while (true)
                {
                    var batchIds = TakeBatch();
                    if (batchIds.Count == 0)
                    {
                        if (TryEndFlush())
                        {
                            ended = true;
                            return;
                        }
                        continue;
                    }
                    try
                    {
                        var events = LoadEvents(batchIds);

                        if (events.Count == 0)
                        {
                            break;
                        }

                        PostHogLogger.Debug($"Flushing batch of {events.Count} events");

                        var payload = new BatchPayload(_config.ApiKey, events);
                        bool success = _networkClient.SendBatchBlocking(payload, out int statusCode);

                        if (success)
                        {
                            // Delete successfully sent events
                            foreach (var id in batchIds)
                            {
                                _storage.DeleteEvent(id);
                            }

                            _retryCount = 0;
                            _pausedUntil = null;
                            PostHogLogger.Debug($"Successfully sent {events.Count} events");
                        }
                        else
                        {
                            if (ShouldDeleteEventsOnError(statusCode))
                            {
                                // Delete events on non-retryable errors
                                foreach (var id in batchIds)
                                {
                                    _storage.DeleteEvent(id);
                                }
                            }
                            else
                            {
                                // Pause for retry
                                _retryCount++;
                                int delay = Math.Min(
                                    _retryCount * RetryDelaySeconds,
                                    MaxRetryDelaySeconds
                                );
                                _pausedUntil = DateTime.UtcNow.AddSeconds(delay);
                                PostHogLogger.Warning($"Flush failed, retrying in {delay}s");
                            }
                            break;
                        }
                    }
                    finally
                    {
                        ReleaseBatch(batchIds);
                    }
                }
            }
            catch (Exception ex)
            {
                // Nothing observes an exception thrown on a thread pool thread
                PostHogLogger.Error("Background flush failed", ex);
            }
            finally
            {
                if (ended == false)
                {
                    EndFlush();
                }
            }
        }

        // The background flush has a flag of its own, not the coroutine's _isFlushing: a coroutine
        // flush of the timer or the batch threshold that is waiting for its answer when the app
        // goes to the background stops with the player loop and keeps _isFlushing set until the
        // app is in the foreground again, so sharing it would leave every event captured on the
        // way to the background (Application Backgrounded, a game's last events) on the device,
        // and lost if the app is killed there.
        bool _isFlushingOnWorker;

        // The ids of the batches being sent, by either flush. Each takes only ids not in here, so
        // the two never send an event twice (the server stores a resend as a second row).
        readonly HashSet<string> _inFlight = new HashSet<string>();

        // A background flush asked for while one runs: the running one goes round once more
        // before it stops, because what was asked to be sent may have been captured after its
        // last look at the queue (a game's event on the pause, after PostHog's own).
        bool _flushAgain;

        internal bool TryBeginFlush()
        {
            lock (_lock)
            {
                if (_isFlushingOnWorker)
                {
                    _flushAgain = true;
                    return false;
                }
                _isFlushingOnWorker = true;
                _flushAgain = false;
                return true;
            }
        }

        // Stops the flush when the queue was empty and nothing asked for another round since
        // it began this one; the check and the stop are one step, so a request cannot fall
        // between them.
        bool TryEndFlush()
        {
            lock (_lock)
            {
                if (_flushAgain)
                {
                    _flushAgain = false;
                    return false;
                }
                _isFlushingOnWorker = false;
                return true;
            }
        }

        void EndFlush()
        {
            lock (_lock)
            {
                _isFlushingOnWorker = false;
            }
        }

        // The next batch: the oldest events no flush is sending, marked as being sent.
        // Enqueue adds to the list behind GetEventIds under the same lock.
        internal List<string> TakeBatch()
        {
            lock (_lock)
            {
                var eventIds = _storage.GetEventIds();
                var batchIds = new List<string>(Math.Min(eventIds.Count, _adjustedMaxBatchSize));
                for (int i = 0; i < eventIds.Count && batchIds.Count < _adjustedMaxBatchSize; i++)
                {
                    if (_inFlight.Contains(eventIds[i]) == false)
                    {
                        batchIds.Add(eventIds[i]);
                    }
                }
                foreach (var id in batchIds)
                {
                    _inFlight.Add(id);
                }
                return batchIds;
            }
        }

        internal void ReleaseBatch(List<string> batchIds)
        {
            lock (_lock)
            {
                foreach (var id in batchIds)
                {
                    _inFlight.Remove(id);
                }
            }
        }
    }

    partial class NetworkClient
    {
        // UnityWebRequest cannot be used off the main thread
        static readonly HttpClient BlockingHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };

        /// <summary>
        /// Sends a batch of events to the PostHog API and waits for the answer. Never call
        /// it on the main thread.
        /// </summary>
        /// <param name="payload">The batch payload to send</param>
        /// <param name="statusCode">The HTTP status, 0 when there was no answer</param>
        /// <returns>True if the server accepted the batch</returns>
        public bool SendBatchBlocking(BatchPayload payload, out int statusCode)
        {
            statusCode = 0;
            var url = GetBatchUrl();
            var json = JsonSerializer.SerializeBatch(payload);

            PostHogLogger.Debug($"Sending batch to {url}");

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("User-Agent", SdkInfo.UserAgent);

                using var response = BlockingHttpClient
                    .SendAsync(request)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();

                statusCode = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    PostHogLogger.Debug($"Batch sent successfully (status: {statusCode})");
                    return true;
                }

                PostHogLogger.Warning($"Batch send failed (status: {statusCode})");
                return false;
            }
            catch (Exception ex)
            {
                PostHogLogger.Warning($"Batch send failed: {ex.Message} (status: 0)");
                return false;
            }
        }
    }
}
