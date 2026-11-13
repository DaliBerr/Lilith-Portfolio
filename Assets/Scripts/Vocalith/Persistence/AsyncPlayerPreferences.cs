using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using Vocalith.Logging;

namespace Vocalith.Persistence
{
    /// <summary>Runtime preferences use background JSON writes; existing PlayerPrefs remain a read fallback.</summary>
    public static class AsyncPlayerPreferences
    {
        private static bool runtimePersistenceEnabled;
        private static Dictionary<string, string> values;
        private static Dictionary<string, string> queued;
        private static string path;
        private static Task<PersistentJsonSaveResult> pending;
        private static bool dirty;
        private static readonly JsonSerializerSettings Settings = new() { Formatting = Formatting.Indented };
        public static bool HasPendingWrites => queued != null || pending != null;
        public static string LastSaveError { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            runtimePersistenceEnabled = Application.isPlaying;
            values = null;
            queued = null;
            path = null;
            LastSaveError = null;
            dirty = false;
            // Keep an in-flight task so another runtime session cannot overtake its atomic boundary.
        }

        private static void EnsureLoaded()
        {
            if (values != null) return;
            path = Path.Combine(SavePathUtility.GetSaveDirectoryPath(), "player-preferences.json");
            var loaded = PersistentJsonFileStore.LoadWithBackupRecovery<Dictionary<string, string>>(path, Settings, Encoding.UTF8,
                repairPrimary: false);
            values = loaded.Success && loaded.Value != null ? loaded.Value : new Dictionary<string, string>(StringComparer.Ordinal);
            if (loaded.LoadedFromBackup) { dirty = true; Save(); }
        }

        private static bool TryGet(string key, string kind, out string value)
        {
            EnsureLoaded();
            if (values.TryGetValue(key, out string stored) && stored != null && stored.StartsWith(kind, StringComparison.Ordinal))
            { value = stored.Substring(kind.Length); return true; }
            value = null;
            return false;
        }

        public static bool HasKey(string key)
        {
            if (!runtimePersistenceEnabled) return PlayerPrefs.HasKey(key);
            EnsureLoaded();
            return values.ContainsKey(key) || PlayerPrefs.HasKey(key);
        }
        public static int GetInt(string key, int fallback = 0) => runtimePersistenceEnabled && TryGet(key, "i:", out string value) &&
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed : PlayerPrefs.GetInt(key, fallback);
        public static float GetFloat(string key, float fallback = 0f) => runtimePersistenceEnabled && TryGet(key, "f:", out string value) &&
            float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed : PlayerPrefs.GetFloat(key, fallback);
        public static string GetString(string key, string fallback = "") => runtimePersistenceEnabled && TryGet(key, "s:", out string value)
            ? value : PlayerPrefs.GetString(key, fallback);
        public static void SetInt(string key, int value)
        {
            if (!runtimePersistenceEnabled) { PlayerPrefs.SetInt(key, value); return; }
            Set(key, "i:" + value.ToString(CultureInfo.InvariantCulture));
        }
        public static void SetFloat(string key, float value)
        {
            if (!runtimePersistenceEnabled) { PlayerPrefs.SetFloat(key, value); return; }
            Set(key, "f:" + value.ToString("R", CultureInfo.InvariantCulture));
        }
        public static void SetString(string key, string value)
        {
            if (!runtimePersistenceEnabled) { PlayerPrefs.SetString(key, value); return; }
            Set(key, "s:" + (value ?? string.Empty));
        }
        private static void Set(string key, string value)
        {
            EnsureLoaded();
            if (values.TryGetValue(key, out string previous) && previous == value) return;
            values[key] = value;
            dirty = true;
        }
        public static void Save()
        {
            if (!runtimePersistenceEnabled) { PlayerPrefs.Save(); return; }
            EnsureLoaded();
            if (!dirty) return;
            queued = new Dictionary<string, string>(values, StringComparer.Ordinal);
            dirty = false;
        }

        public static void AdvancePendingWrites()
        {
            if (pending != null)
            {
                if (!pending.IsCompleted) return;
                try
                {
                    var result = pending.GetAwaiter().GetResult();
                    LastSaveError = result.Success ? null : result.Exception?.ToString() ?? "Preferences save failed.";
                }
                catch (Exception exception) { LastSaveError = exception.ToString(); }
                pending = null;
                if (LastSaveError != null) { dirty = true; GameDebug.LogError("[AsyncPlayerPreferences] " + LastSaveError); }
            }
            if (queued == null) return;
            Dictionary<string, string> detached = queued;
            string destination = path;
            queued = null;
            pending = BackgroundPersistence.Run(() => PersistentJsonFileStore.SaveAtomicStrict(destination, detached, Settings, Encoding.UTF8));
        }
    }
}
