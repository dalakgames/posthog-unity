using System;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace PostHogUnity.SessionReplay
{
    /// <summary>
    /// Captures and encodes screenshots for session replay with frame sampling.
    /// The main thread only copies the screen and scales and flips it on the GPU; the readback is
    /// asynchronous, and the JPEG and base64 encoding run on a worker thread, so a capture costs
    /// the frame no CPU pass over the pixels.
    /// </summary>
    class ScreenshotCapture
    {
        readonly PostHogSessionReplayConfig _config;
        float _lastCaptureTime;
        volatile bool _isCapturing;

        // Reusable render textures to avoid allocations
        RenderTexture _fullRT;
        RenderTexture _scaledRT;
        int _lastScreenWidth;
        int _lastScreenHeight;
        int _lastScaledWidth;
        int _lastScaledHeight;

        public ScreenshotCapture(PostHogSessionReplayConfig config)
        {
            _config = config;
            _lastCaptureTime = 0;
        }

        /// <summary>
        /// Checks if enough time has passed since the last capture based on throttle settings.
        /// </summary>
        public bool CanCapture()
        {
            if (_isCapturing)
                return false;

            float currentTime = Time.unscaledTime;
            return (currentTime - _lastCaptureTime) >= _config.ThrottleDelaySeconds;
        }

        /// <summary>
        /// Captures a screenshot asynchronously using AsyncGPUReadback.
        /// Requires AsyncGPUReadback support (checked at session replay start).
        /// </summary>
        /// <param name="onComplete">Callback with the screenshot result, or null if capture failed.
        /// Called on a worker thread: it must not touch Unity objects.</param>
        public void CaptureScreenshotAsync(Action<ScreenshotResult> onComplete)
        {
            if (!CanCapture())
            {
                onComplete?.Invoke(null);
                return;
            }

            _isCapturing = true;
            _lastCaptureTime = Time.unscaledTime;

            try
            {
                int screenWidth = Screen.width;
                int screenHeight = Screen.height;
                int scaledWidth = Mathf.RoundToInt(screenWidth * _config.ScreenshotScale);
                int scaledHeight = Mathf.RoundToInt(screenHeight * _config.ScreenshotScale);

                scaledWidth = Mathf.Max(scaledWidth, 64);
                scaledHeight = Mathf.Max(scaledHeight, 64);

                long timestamp = GetTimestampMs();
                int quality = _config.ScreenshotQuality;

                EnsureRenderTextures(screenWidth, screenHeight, scaledWidth, scaledHeight);
                ScreenCapture.CaptureScreenshotIntoRenderTexture(_fullRT);
                // Scale and flip in one pass: a render texture's origin is bottom-left, an
                // image's top-left.
                Graphics.Blit(_fullRT, _scaledRT, new Vector2(1f, -1f), new Vector2(0f, 1f));

                AsyncGPUReadback.Request(
                    _scaledRT,
                    0,
                    TextureFormat.RGBA32,
                    request =>
                    {
                        OnReadbackComplete(
                            request,
                            scaledWidth,
                            scaledHeight,
                            screenWidth,
                            screenHeight,
                            timestamp,
                            quality,
                            onComplete
                        );
                    }
                );
            }
            catch (Exception ex)
            {
                PostHogLogger.Error("Failed to capture screenshot", ex);
                _isCapturing = false;
                onComplete?.Invoke(null);
            }
        }

        void EnsureRenderTextures(
            int screenWidth,
            int screenHeight,
            int scaledWidth,
            int scaledHeight
        )
        {
            if (
                _fullRT == null
                || _lastScreenWidth != screenWidth
                || _lastScreenHeight != screenHeight
            )
            {
                if (_fullRT != null)
                {
                    _fullRT.Release();
                    UnityEngine.Object.Destroy(_fullRT);
                }

                _fullRT = new RenderTexture(
                    screenWidth,
                    screenHeight,
                    0,
                    RenderTextureFormat.ARGB32
                );
                _fullRT.Create();
                _lastScreenWidth = screenWidth;
                _lastScreenHeight = screenHeight;
            }

            if (
                _scaledRT == null
                || _lastScaledWidth != scaledWidth
                || _lastScaledHeight != scaledHeight
            )
            {
                if (_scaledRT != null)
                {
                    _scaledRT.Release();
                    UnityEngine.Object.Destroy(_scaledRT);
                }

                _scaledRT = new RenderTexture(
                    scaledWidth,
                    scaledHeight,
                    0,
                    RenderTextureFormat.ARGB32
                );
                _scaledRT.filterMode = FilterMode.Bilinear;
                _scaledRT.Create();
                _lastScaledWidth = scaledWidth;
                _lastScaledHeight = scaledHeight;
            }
        }

        void OnReadbackComplete(
            AsyncGPUReadbackRequest request,
            int scaledWidth,
            int scaledHeight,
            int screenWidth,
            int screenHeight,
            long timestamp,
            int quality,
            Action<ScreenshotResult> onComplete
        )
        {
            if (request.hasError)
            {
                _isCapturing = false;
                PostHogLogger.Error("AsyncGPUReadback error during screenshot capture");
                onComplete?.Invoke(null);
                return;
            }

            byte[] pixels;
            try
            {
                // The readback's buffer is valid only inside this callback.
                pixels = request.GetData<byte>().ToArray();
            }
            catch (Exception ex)
            {
                _isCapturing = false;
                PostHogLogger.Error("Failed to read the screenshot readback", ex);
                onComplete?.Invoke(null);
                return;
            }

            Task.Run(() =>
            {
                ScreenshotResult result = null;
                try
                {
                    // Thread safe, unlike Texture2D.EncodeToJPG.
                    byte[] jpegBytes = ImageConversion.EncodeArrayToJPG(
                        pixels,
                        GraphicsFormat.R8G8B8A8_UNorm,
                        (uint)scaledWidth,
                        (uint)scaledHeight,
                        0,
                        quality
                    );
                    result = new ScreenshotResult
                    {
                        Base64Data = "data:image/jpeg;base64," + Convert.ToBase64String(jpegBytes),
                        Width = scaledWidth,
                        Height = scaledHeight,
                        OriginalWidth = screenWidth,
                        OriginalHeight = screenHeight,
                        Timestamp = timestamp,
                    };
                }
                catch (Exception ex)
                {
                    PostHogLogger.Error("Failed to encode the screenshot", ex);
                }
                finally
                {
                    _isCapturing = false;
                }
                onComplete?.Invoke(result);
            });
        }

        /// <summary>
        /// Gets the current Unix timestamp in milliseconds.
        /// </summary>
        public static long GetTimestampMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// Resets the throttle timer, allowing immediate capture.
        /// </summary>
        public void ResetThrottle()
        {
            _lastCaptureTime = 0;
        }

        /// <summary>
        /// Releases render texture resources.
        /// </summary>
        public void Dispose()
        {
            if (_fullRT != null)
            {
                _fullRT.Release();
                UnityEngine.Object.Destroy(_fullRT);
                _fullRT = null;
            }

            if (_scaledRT != null)
            {
                _scaledRT.Release();
                UnityEngine.Object.Destroy(_scaledRT);
                _scaledRT = null;
            }
        }
    }

    /// <summary>
    /// Result of a screenshot capture operation.
    /// </summary>
    class ScreenshotResult
    {
        /// <summary>
        /// Base64-encoded image data with data URL prefix.
        /// Format: "data:image/jpeg;base64,..."
        /// </summary>
        public string Base64Data { get; set; }

        /// <summary>
        /// Scaled width of the captured image.
        /// </summary>
        public int Width { get; set; }

        /// <summary>
        /// Scaled height of the captured image.
        /// </summary>
        public int Height { get; set; }

        /// <summary>
        /// Original screen width before scaling.
        /// </summary>
        public int OriginalWidth { get; set; }

        /// <summary>
        /// Original screen height before scaling.
        /// </summary>
        public int OriginalHeight { get; set; }

        /// <summary>
        /// Unix timestamp in milliseconds when the screenshot was taken.
        /// </summary>
        public long Timestamp { get; set; }
    }
}
