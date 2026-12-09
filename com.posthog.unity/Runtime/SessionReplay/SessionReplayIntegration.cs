using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;
#if POSTHOG_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem.EnhancedTouch;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;
#endif

namespace PostHogUnity.SessionReplay
{
    /// <summary>
    /// Main integration class for PostHog Session Replay.
    /// Manages screenshot capture, touch tracking, and event batching.
    /// </summary>
    class SessionReplayIntegration : MonoBehaviour
    {
        PostHogSessionReplayConfig _config;
        ScreenshotCapture _screenshotCapture;
        ReplayQueue _replayQueue;
        NetworkTelemetry _networkTelemetry;
        ConsoleLogCapture _consoleLogCapture;

        Func<string> _getSessionId;
        Func<string> _getDistinctId;
        Action _onSessionRotate;

        bool _isRunning;
        bool _isPaused;
        Coroutine _captureLoopCoroutine;
        string _lastSessionId;
        string _currentScreenName;

        // Touch tracking
        readonly List<RREvent> _pendingTouchEvents = new();
        readonly object _touchLock = new();

        // Screenshots are encoded on a worker thread and enqueued here on the main thread.
        readonly ConcurrentQueue<Action> _encodedScreenshots = new();

        // The project's setting (null until known: nothing is recorded before it is) and the
        // session it was last decided for.
        ReplaySettings _settings;
        Func<string, object> _getFlag;
        string _decidedSessionId;

        /// <summary>
        /// Whether session replay is currently active.
        /// </summary>
        public bool IsActive => _isRunning && !_isPaused;

        /// <summary>
        /// Whether this session is being recorded, also while the app is in the background.
        /// </summary>
        public bool IsRecording => _isRunning;

        /// <summary>
        /// Applies the project's setting: records the session if the project records, the
        /// session is in its sample and its linked flag allows it; stops otherwise. Decided again
        /// for each new session.
        /// </summary>
        public void ApplySettings(ReplaySettings settings, Func<string, object> getFlag)
        {
            _settings = settings;
            _getFlag = getFlag;
            _replayQueue.MinimumDurationMs = settings?.MinimumDurationMs ?? 0;
            Decide();
        }

        void Decide()
        {
            if (_settings == null)
                return;

            var sessionId = _getSessionId();
            _decidedSessionId = sessionId;
            bool record =
                _settings.Enabled
                && _settings.Samples(sessionId)
                && _settings.LinkedFlagAllows(_getFlag);

            if (record)
            {
                Start();
            }
            else if (_isRunning)
            {
                Stop();
                Clear();
            }
            PostHogLogger.Debug($"Session replay for session {sessionId}: {(record ? "recording" : "not recording")}");
        }

        /// <summary>
        /// Initializes the session replay integration.
        /// </summary>
        public void Initialize(
            PostHogSessionReplayConfig config,
            string apiKey,
            string host,
            Func<string> getSessionId,
            Func<string> getDistinctId,
            Action onSessionRotate
        )
        {
            _config = config;
            _getSessionId = getSessionId;
            _getDistinctId = getDistinctId;
            _onSessionRotate = onSessionRotate;

            _screenshotCapture = new ScreenshotCapture(config);
            _replayQueue = new ReplayQueue(config, apiKey, host, getDistinctId, getSessionId);

            if (config.CaptureNetworkTelemetry)
            {
                _networkTelemetry = new NetworkTelemetry();
            }

            if (config.CaptureLogs)
            {
                _consoleLogCapture = new ConsoleLogCapture(config.MinLogLevel);
            }

            PostHogLogger.Debug("Session replay integration initialized");
        }

        /// <summary>
        /// Starts the session replay capture.
        /// </summary>
        public void Start()
        {
            if (_isRunning)
                return;

            if (!SystemInfo.supportsAsyncGPUReadback)
            {
                PostHogLogger.Warning(
                    "Session replay disabled: AsyncGPUReadback not supported on this platform"
                );
                return;
            }

            _isRunning = true;
            _isPaused = false;
            _lastSessionId = _getSessionId();

            _replayQueue.Start(this);
#if POSTHOG_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            // Dalak: taps come from Enhanced Touch on the Input System (TrackInput). Enable and
            // Disable are counted, so a game that uses Enhanced Touch itself keeps it on.
            EnhancedTouchSupport.Enable();
#endif
            _networkTelemetry?.Start();
            _consoleLogCapture?.Start();

            StartCaptureLoop();
            SendMetaEvent();

            PostHogLogger.Info("Session replay started");
        }

        /// <summary>
        /// Stops the session replay capture.
        /// </summary>
        public void Stop()
        {
            if (!_isRunning)
                return;

            _isRunning = false;
            StopCaptureLoop();
#if POSTHOG_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            EnhancedTouchSupport.Disable();
#endif

            _consoleLogCapture?.Stop();
            _networkTelemetry?.Stop();
            _replayQueue.Stop();
            _screenshotCapture?.Dispose();

            PostHogLogger.Info("Session replay stopped");
        }

        /// <summary>
        /// Pauses capture (e.g., when app is backgrounded).
        /// </summary>
        public void Pause()
        {
            if (!_isRunning || _isPaused)
                return;

            _isPaused = true;
            _consoleLogCapture?.Pause();
            _networkTelemetry?.Pause();
            DrainEncodedScreenshots();
            BackgroundTask.Run(_replayQueue.FlushOnBackground);

            PostHogLogger.Debug("Session replay paused");
        }

        /// <summary>
        /// Resumes capture (e.g., when app is foregrounded).
        /// </summary>
        public void Resume()
        {
            if (!_isRunning || !_isPaused)
                return;

            _isPaused = false;
            _consoleLogCapture?.Resume();
            _networkTelemetry?.Resume();

            var currentSessionId = _getSessionId();
            if (currentSessionId != _lastSessionId)
            {
                OnSessionRotated();
            }

            _screenshotCapture.ResetThrottle();
            SendMetaEvent();

            PostHogLogger.Debug("Session replay resumed");
        }

        /// <summary>
        /// Flushes all pending replay events.
        /// </summary>
        public void Flush()
        {
            _replayQueue.Flush();
        }

        /// <summary>
        /// Clears all pending replay events.
        /// </summary>
        public void Clear()
        {
            _replayQueue.Clear();
            lock (_touchLock)
            {
                _pendingTouchEvents.Clear();
            }
        }

        /// <summary>
        /// Sets the current screen name for meta events.
        /// </summary>
        public void SetScreenName(string screenName)
        {
            _currentScreenName = screenName;
        }

        /// <summary>
        /// Records a touch event.
        /// </summary>
        public void RecordTouch(Vector2 position, TouchPhase phase)
        {
            if (!IsActive)
                return;

            int touchType;
            switch (phase)
            {
                case TouchPhase.Began:
                    touchType = RRTouchType.TouchStart;
                    break;
                case TouchPhase.Ended:
                case TouchPhase.Canceled:
                    touchType = RRTouchType.TouchEnd;
                    break;
                case TouchPhase.Moved:
                    touchType = RRTouchType.TouchMove;
                    break;
                default:
                    return;
            }

            // Convert from Unity coords (bottom-left origin) to web coords (top-left origin)
            var touchEvent = RREvent.CreatePointerEvent(
                position.x,
                Screen.height - position.y,
                touchType,
                ScreenshotCapture.GetTimestampMs()
            );

            lock (_touchLock)
            {
                _pendingTouchEvents.Add(touchEvent);
            }
        }

        void StartCaptureLoop()
        {
            StopCaptureLoop();
            _captureLoopCoroutine = StartCoroutine(CaptureLoopCoroutine());
        }

        void StopCaptureLoop()
        {
            if (_captureLoopCoroutine != null)
            {
                StopCoroutine(_captureLoopCoroutine);
                _captureLoopCoroutine = null;
            }
        }

        IEnumerator CaptureLoopCoroutine()
        {
            var waitForEndOfFrame = new WaitForEndOfFrame();

            while (_isRunning)
            {
                yield return waitForEndOfFrame;

                if (!IsActive)
                {
                    yield return null;
                    continue;
                }

                var currentSessionId = _getSessionId();
                if (currentSessionId != _lastSessionId)
                {
                    OnSessionRotated();
                    continue;
                }

                if (_screenshotCapture.CanCapture())
                {
                    CaptureAndEnqueueSnapshot();
                }

                yield return null;
            }
        }

        void CaptureAndEnqueueSnapshot()
        {
            // Collect auxiliary data BEFORE async capture (must be on main thread)
            List<RREvent> touchEvents;
            lock (_touchLock)
            {
                touchEvents = new List<RREvent>(_pendingTouchEvents);
                _pendingTouchEvents.Clear();
            }

            List<NetworkSample> networkSamples = null;
            if (_networkTelemetry != null)
            {
                networkSamples = _networkTelemetry.GetAndClearSamples();
            }

            List<LogEntry> logs = null;
            if (_consoleLogCapture != null)
            {
                logs = _consoleLogCapture.GetAndClearLogs();
            }

            var screenName = _currentScreenName;

            _screenshotCapture.CaptureScreenshotAsync(result =>
            {
                _encodedScreenshots.Enqueue(
                    () => OnScreenshotCaptured(result, touchEvents, networkSamples, logs, screenName)
                );
            });
        }

        void OnScreenshotCaptured(
            ScreenshotResult result,
            List<RREvent> touchEvents,
            List<NetworkSample> networkSamples,
            List<LogEntry> logs,
            string screenName
        )
        {
            if (result == null)
                return;

            var events = new List<RREvent>();

            events.Add(
                RREvent.CreateMeta(
                    result.OriginalWidth,
                    result.OriginalHeight,
                    screenName,
                    result.Timestamp
                )
            );

            var wireframe = RRWireframe.CreateScreenshot(
                result.OriginalWidth,
                result.OriginalHeight,
                result.Base64Data
            );
            events.Add(RREvent.CreateFullSnapshot(wireframe, result.Timestamp));

            if (touchEvents != null && touchEvents.Count > 0)
            {
                events.AddRange(touchEvents);
            }

            if (networkSamples != null && networkSamples.Count > 0)
            {
                events.Add(RREvent.CreateNetworkPlugin(networkSamples, result.Timestamp));
            }

            if (logs != null && logs.Count > 0)
            {
                events.Add(RREvent.CreateConsoleLogPlugin(logs, result.Timestamp));
            }

            PostHogLogger.Debug($"SessionReplay: Enqueueing {events.Count} events");
            _replayQueue.Enqueue(events);
        }

        void SendMetaEvent()
        {
            var timestamp = ScreenshotCapture.GetTimestampMs();
            var events = new List<RREvent>
            {
                RREvent.CreateMeta(Screen.width, Screen.height, _currentScreenName, timestamp),
            };
            _replayQueue.Enqueue(events);
        }

        void OnSessionRotated()
        {
            _lastSessionId = _getSessionId();

            Clear();
            _screenshotCapture.ResetThrottle();
            SendMetaEvent();

            _onSessionRotate?.Invoke();

            PostHogLogger.Debug($"Session rotated, new session: {_lastSessionId}");
        }

        void Update()
        {
            DrainEncodedScreenshots();

            if (_settings != null && _getSessionId() != _decidedSessionId)
            {
                if (_isRunning && _getSessionId() != _lastSessionId)
                {
                    OnSessionRotated();
                }
                Decide();
            }

            if (!IsActive)
                return;

            TrackInput();
        }

        void DrainEncodedScreenshots()
        {
            while (_encodedScreenshots.TryDequeue(out var enqueue))
            {
                if (_isRunning)
                {
                    enqueue();
                }
            }
        }

        // Dalak: a game set to the Input System reads its taps from Enhanced Touch. UnityEngine.Input
        // throws InvalidOperationException there on every call, which PostHog's exception capture
        // sends as $exception about once a second, and the recording shows no taps.
        void TrackInput()
        {
#if POSTHOG_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            foreach (var touch in UnityEngine.InputSystem.EnhancedTouch.Touch.activeTouches)
            {
                switch (touch.phase)
                {
                    case InputTouchPhase.Began:
                        RecordTouch(touch.screenPosition, TouchPhase.Began);
                        break;
                    case InputTouchPhase.Ended:
                        RecordTouch(touch.screenPosition, TouchPhase.Ended);
                        break;
                    case InputTouchPhase.Canceled:
                        RecordTouch(touch.screenPosition, TouchPhase.Canceled);
                        break;
                }
            }
#elif ENABLE_LEGACY_INPUT_MANAGER
            for (int i = 0; i < Input.touchCount; i++)
            {
                var touch = Input.GetTouch(i);
                if (
                    touch.phase == TouchPhase.Began
                    || touch.phase == TouchPhase.Ended
                    || touch.phase == TouchPhase.Canceled
                )
                {
                    RecordTouch(touch.position, touch.phase);
                }
            }

            if (Input.GetMouseButtonDown(0))
            {
                RecordTouch(Input.mousePosition, TouchPhase.Began);
            }
            else if (Input.GetMouseButtonUp(0))
            {
                RecordTouch(Input.mousePosition, TouchPhase.Ended);
            }
#endif
        }

        void OnDestroy()
        {
            Stop();
        }
    }
}
