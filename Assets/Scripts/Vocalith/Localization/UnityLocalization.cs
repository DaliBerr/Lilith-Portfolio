using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.Localization.Tables;
using Vocalith.Logging;

namespace Vocalith.Localization
{
    public static class UnityLocalization
    {
        public const string PlayerPrefsLanguageKey = "LanguageTag";
        public const string SourceLocaleCode = "zh-Hans-CN";
        public const string EnglishLocaleCode = "en-US";

        public static string SelectedLocaleCode
        {
            get
            {
                Locale locale = LocalizationSettings.SelectedLocale;
                return locale != null ? locale.Identifier.Code : SourceLocaleCode;
            }
        }

        public static bool TrySelectLocale(string localeCode, out string errorMessage)
        {
            errorMessage = null;
            string normalizedCode = NormalizeLocaleCode(localeCode);
            if (string.IsNullOrWhiteSpace(normalizedCode))
            {
                errorMessage = "Locale code is empty.";
                return false;
            }

            Locale locale = LocalizationSettings.AvailableLocales.GetLocale(normalizedCode);
            if (locale == null)
            {
                errorMessage = $"Locale '{normalizedCode}' is not available.";
                return false;
            }

            LocalizationSettings.SelectedLocale = locale;
            Vocalith.Persistence.AsyncPlayerPreferences.SetString(PlayerPrefsLanguageKey, normalizedCode);
            return true;
        }

        public static string GetString(string tableName, string key, string fallback)
        {
            return GetString(tableName, key, fallback, (IList<object>)null);
        }

        public static string GetString(string tableName, string key, string fallback, params object[] args)
        {
            return GetString(tableName, key, fallback, (IList<object>)args);
        }

        public static string GetString(string tableName, string key, string fallback, IList<object> args)
        {
            return GetString(tableName, key, fallback, args, null);
        }

        public static string GetStringForLocale(string tableName, string key, string localeCode, string fallback)
        {
            string normalizedLocaleCode = NormalizeLocaleCode(localeCode);
            if (string.IsNullOrWhiteSpace(normalizedLocaleCode))
            {
                return fallback ?? string.Empty;
            }

            Locale locale = LocalizationSettings.AvailableLocales.GetLocale(normalizedLocaleCode);
            return locale != null
                ? GetString(tableName, key, fallback, null, locale)
                : fallback ?? string.Empty;
        }

        private static string GetString(
            string tableName,
            string key,
            string fallback,
            IList<object> args,
            Locale locale)
        {
            string normalizedFallback = fallback ?? string.Empty;
            if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(key))
            {
                return normalizedFallback;
            }

            try
            {
                StringTable table = LocalizationSettings.StringDatabase.GetTable(tableName.Trim(), locale);
                if (locale != null
                    && !string.Equals(
                        table?.LocaleIdentifier.Code,
                        locale.Identifier.Code,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return normalizedFallback;
                }

                StringTableEntry entry = table?.GetEntry(key.Trim());
                if (entry == null)
                {
                    return normalizedFallback;
                }

                string localized = entry.GetLocalizedString(args);
                return string.IsNullOrWhiteSpace(localized) ? normalizedFallback : localized;
            }
            catch (Exception exception)
            {
                GameDebug.LogWarning($"[UnityLocalization] Failed to resolve '{tableName}/{key}': {exception.Message}");
                return normalizedFallback;
            }
        }

        public static string NormalizeLocaleCode(string localeCode)
        {
            return string.IsNullOrWhiteSpace(localeCode) ? string.Empty : localeCode.Trim();
        }
    }
}
