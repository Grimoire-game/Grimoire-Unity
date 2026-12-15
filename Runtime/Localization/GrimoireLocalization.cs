using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace Grimoire.PluginV2
{
    /// <summary>
    /// Shared language source for all plugin-owned localized data. Editor code
    /// supplies the Connect locale; builds use the language set by
    /// <see cref="GrimoireBootstrap"/>.
    /// </summary>
    public static class GrimoireLocalization
    {
        internal const string MissingTranslation = "-no translation yet-";
        private const string BreakTagPattern = @"<br\s*/?>";
        private const RegexOptions TagOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex BreakTag = new Regex(BreakTagPattern, TagOptions);
        private static readonly Regex TrailingBreakTags = new Regex(
            "(?:" + BreakTagPattern + @"\s*)+\z", TagOptions | RegexOptions.RightToLeft);

        private static string _runtimeLanguage = "";

        public static event Action LanguageChanged;

#if UNITY_EDITOR
        public static Func<string> EditorLanguageResolver;
#endif

        public static string ActiveLanguage => ResolveLanguage(null);

        public static string ResolveLanguage(string languageOverride)
        {
            if (!string.IsNullOrWhiteSpace(languageOverride))
            {
                return languageOverride.Trim();
            }

#if UNITY_EDITOR
            if (Application.isPlaying && !string.IsNullOrEmpty(_runtimeLanguage))
            {
                return _runtimeLanguage;
            }

            if (EditorLanguageResolver != null)
            {
                return Normalize(EditorLanguageResolver.Invoke());
            }
#endif

            return _runtimeLanguage;
        }

        public static void SetRuntimeLanguage(string languageCode)
        {
            var next = Normalize(languageCode);
            if (string.Equals(_runtimeLanguage, next, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _runtimeLanguage = next;
            LanguageChanged?.Invoke();
        }

        /// <summary>Notify listeners after an external language source changed.</summary>
        public static void NotifyLanguageChanged() => LanguageChanged?.Invoke();

        public static string Resolve(
            string sourceText,
            IReadOnlyList<GrimoireLocalizedText> translations,
            string languageCode = null)
        {
            return FindTranslation(translations, ResolveLanguage(languageCode)) ?? sourceText ?? "";
        }

        internal static string FindTranslation(IReadOnlyList<GrimoireLocalizedText> translations, string language)
        {
            if (!string.IsNullOrEmpty(language) && translations != null)
            {
                for (var i = 0; i < translations.Count; i++)
                {
                    var row = translations[i];
                    if (row != null &&
                        string.Equals(row.LanguageCode, language, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(row.Text))
                    {
                        return row.Text;
                    }
                }
            }

            return null;
        }

        internal static string DisplayText(string source, string translation, string language, string sourceLanguage)
        {
            var useSource = string.IsNullOrWhiteSpace(language) ||
                string.Equals(language, sourceLanguage, StringComparison.OrdinalIgnoreCase);
            var text = FormatLineBreaks(useSource ? source : translation);
            return !useSource && string.IsNullOrWhiteSpace(text) ? MissingTranslation : text;
        }

        internal static string FormatLineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("<br", StringComparison.OrdinalIgnoreCase) < 0)
                return text ?? "";

            return BreakTag.Replace(TrailingBreakTags.Replace(text, ""), "\n");
        }

        private static string Normalize(string languageCode) =>
            string.IsNullOrWhiteSpace(languageCode) ? "" : languageCode.Trim();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            _runtimeLanguage = "";
        }
    }

    /// <summary>A serializable localized text row used by non-dialog runtime data.</summary>
    [Serializable]
    public class GrimoireLocalizedText
    {
        [SerializeField] private string _languageCode = "";
        [SerializeField] private string _text = "";

        public GrimoireLocalizedText()
        {
        }

        public GrimoireLocalizedText(string languageCode, string text)
        {
            _languageCode = languageCode ?? "";
            _text = text ?? "";
        }

        public string LanguageCode
        {
            get => _languageCode;
            set => _languageCode = value ?? "";
        }

        public string Text
        {
            get => _text;
            set => _text = value ?? "";
        }
    }
}
