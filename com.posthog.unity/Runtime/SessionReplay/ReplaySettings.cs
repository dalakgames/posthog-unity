using System;
using System.Collections.Generic;
using System.Globalization;

namespace PostHogUnity.SessionReplay
{
    /// <summary>
    /// The project's session replay setting, as PostHog's /flags answers it with config=true
    /// ("sessionRecording"). PostHogConfig.SessionReplay says whether the app may record at all;
    /// this says whether the project wants recordings, and which sessions.
    /// </summary>
    class ReplaySettings
    {
        internal const string StorageKey = "session_replay_settings";

        /// <summary>The project's "Record user sessions" switch.</summary>
        public bool Enabled { get; set; }

        /// <summary>Share of sessions recorded, 0 to 1; 1 when the project sets none.</summary>
        public double SampleRate { get; set; } = 1.0;

        /// <summary>A session shorter than this is never sent; 0 when the project sets none.</summary>
        public long MinimumDurationMs { get; set; }

        /// <summary>A flag that must be on (or on this variant) for a session to be recorded.</summary>
        public string LinkedFlag { get; set; }

        public string LinkedFlagVariant { get; set; }

        /// <summary>
        /// Reads "sessionRecording" from a /flags answer. Null when the answer has no such key
        /// (asked without config=true): the setting is unknown, not off.
        /// </summary>
        public static ReplaySettings FromFlagsResponse(Dictionary<string, object> response)
        {
            if (response == null || !response.TryGetValue("sessionRecording", out var value))
                return null;

            if (value is not Dictionary<string, object> recording)
                return new ReplaySettings { Enabled = false };

            var settings = new ReplaySettings { Enabled = true };

            // The API sends sampleRate as a string ("0.50"); accept a number too.
            if (recording.TryGetValue("sampleRate", out var rate) && ToDouble(rate) is double sampleRate)
                settings.SampleRate = Math.Max(0.0, Math.Min(1.0, sampleRate));

            if (
                recording.TryGetValue("minimumDurationMilliseconds", out var minimum)
                && ToDouble(minimum) is double minimumMs
            )
                settings.MinimumDurationMs = Math.Max(0L, (long)minimumMs);

            if (recording.TryGetValue("linkedFlag", out var linked))
            {
                if (linked is string flag && flag.Length > 0)
                {
                    settings.LinkedFlag = flag;
                }
                else if (linked is Dictionary<string, object> flagWithVariant)
                {
                    settings.LinkedFlag = flagWithVariant.TryGetValue("flag", out var key)
                        ? key?.ToString()
                        : null;
                    settings.LinkedFlagVariant = flagWithVariant.TryGetValue("variant", out var variant)
                        ? variant?.ToString()
                        : null;
                }
            }

            return settings;
        }

        /// <summary>
        /// Whether this session is in the sample. Decided from the session id, so the same
        /// session gets the same answer after a restart of the app.
        /// </summary>
        public bool Samples(string sessionId)
        {
            if (SampleRate >= 1.0)
                return true;
            if (SampleRate <= 0.0 || string.IsNullOrEmpty(sessionId))
                return false;

            // FNV-1a: stable across runtimes, unlike string.GetHashCode.
            uint hash = 2166136261;
            foreach (var character in sessionId)
            {
                hash ^= character;
                hash *= 16777619;
            }
            return hash / (double)uint.MaxValue < SampleRate;
        }

        /// <summary>Whether the linked flag, if any, lets this device record.</summary>
        public bool LinkedFlagAllows(Func<string, object> getFlag)
        {
            if (string.IsNullOrEmpty(LinkedFlag))
                return true;

            var value = getFlag?.Invoke(LinkedFlag);
            if (!string.IsNullOrEmpty(LinkedFlagVariant))
                return value is string variant && variant == LinkedFlagVariant;

            return value switch
            {
                bool enabled => enabled,
                string variant => variant.Length > 0,
                _ => false,
            };
        }

        public string ToJson()
        {
            return JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    ["enabled"] = Enabled,
                    ["sampleRate"] = SampleRate,
                    ["minimumDurationMs"] = MinimumDurationMs,
                    ["linkedFlag"] = LinkedFlag,
                    ["linkedFlagVariant"] = LinkedFlagVariant,
                }
            );
        }

        public static ReplaySettings FromJson(string json)
        {
            if (string.IsNullOrEmpty(json))
                return null;

            Dictionary<string, object> dict;
            try
            {
                dict = JsonSerializer.DeserializeDictionary(json);
            }
            catch (Exception)
            {
                return null;
            }
            if (dict == null || !dict.TryGetValue("enabled", out var enabled) || enabled is not bool isEnabled)
                return null;

            return new ReplaySettings
            {
                Enabled = isEnabled,
                SampleRate = dict.TryGetValue("sampleRate", out var rate) && ToDouble(rate) is double r ? r : 1.0,
                MinimumDurationMs =
                    dict.TryGetValue("minimumDurationMs", out var minimum) && ToDouble(minimum) is double m ? (long)m : 0,
                LinkedFlag = dict.TryGetValue("linkedFlag", out var flag) ? flag as string : null,
                LinkedFlagVariant = dict.TryGetValue("linkedFlagVariant", out var variant) ? variant as string : null,
            };
        }

        static double? ToDouble(object value)
        {
            return value switch
            {
                double d => d,
                float f => f,
                long l => l,
                int i => i,
                string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };
        }
    }
}
