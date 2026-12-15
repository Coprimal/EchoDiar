using System.Collections.Concurrent;
using System.Xml.Linq;

// MRT Core resources for the Linux head (Loc.cs), which reads every text through them. Uno's ResourceManager,
// ResourceMap, ResourceCandidate and KnownResourceQualifierName are all NotImplemented, and its ResourceLoader tells no
// Chinese script from the other. These shadows (CS0436, suppressed in the csproj) read the .resw files copied loose to
// Strings/<language>/<file>.resw next to the app binary, and report the language each value came from, as Loc.Plural
// needs to pick the "one" form only in that same language.

namespace Microsoft.Windows.ApplicationModel.Resources
{
    /// <summary>Only the Language qualifier is supported.</summary>
    public sealed class ResourceManager
    {
        public ResourceMap MainResourceMap { get; } = new(null);
    }

    public sealed class ResourceMap
    {
        private static readonly string StringsDir = Path.Combine(global::System.AppContext.BaseDirectory, "Strings");
        private static readonly Lazy<string[]> Folders = new(ReadFolders);
        private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Files = new();

        // The .resw file name (without extension) of a subtree; null for the main map, whose names are "<file>/<key>".
        private readonly string? _file;

        internal ResourceMap(string? file) => _file = file;

        public ResourceMap GetSubtree(string reference) => new(reference);

        /// <summary>
        /// The value of <paramref name="resource"/> in the first language that has it, in the order Uno's ResourceLoader
        /// searches; null when no language has it, the
        /// files are missing, or the file name is not a plain name.
        /// </summary>
        public ResourceCandidate? TryGetValue(string resource)
        {
            var file = _file;
            var key = resource;
            if (file is null)
            {
                var slash = resource.IndexOf('/');
                if (slash <= 0) return null;
                file = resource[..slash];
                key = resource[(slash + 1)..];
            }
            if (!IsPlainName(file)) return null;
            foreach (var language in Languages())
            {
                if (Read(language, file).TryGetValue(key, out var value)) return new ResourceCandidate(value, language);
            }
            return null;
        }

        /// <summary>The language folders to search, in order: one per <see cref="RequestedTags"/> entry that has one.</summary>
        private static IEnumerable<string> Languages()
        {
            var folders = Folders.Value;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in RequestedTags())
            {
                if (Match(tag, folders) is { } folder && seen.Add(folder)) yield return folder;
            }
        }

        /// <summary>
        /// Uno 7's ResourceLoader language preferences (its GetLanguagePreferences), read live as it reads them: the
        /// app language override (or the UI culture, when Uno is set not to use the override), then
        /// ApplicationLanguages.Languages, then ResourceLoader.DefaultLanguage ("en", the en-US fallback); the tags of
        /// the first one's language first. An override set in Settings applies at once to both, as Uno's loader reloads.
        /// </summary>
        private static IEnumerable<string> RequestedTags()
        {
            string? first;
            IEnumerable<string> languages;
            string? fallback;
            try
            {
                first = global::Uno.WinRTFeatureConfiguration.ResourceLoader.UsePrimaryLanguageOverride
                    ? global::Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride
                    : global::System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag;
                languages = global::Windows.Globalization.ApplicationLanguages.Languages ?? [];
                fallback = global::Windows.ApplicationModel.Resources.ResourceLoader.DefaultLanguage;
            }
            catch (Exception)
            {
                // Uno's language list unavailable: the UI culture, then English.
                return [global::System.Globalization.CultureInfo.CurrentUICulture.Name, "en"];
            }
            return languages.Prepend(first).Append(fallback).Distinct()
                .OrderBy(tag => !string.IsNullOrEmpty(first) && !SameLanguage(tag, first))
                .Where(tag => !string.IsNullOrEmpty(tag))
                .OfType<string>()
                .ToArray();
        }

        /// <summary>Uno's base-culture comparison: the part before the first '-', ignoring case.</summary>
        private static bool SameLanguage(string? a, string b) =>
            a is not null && Base(a).Equals(Base(b), StringComparison.OrdinalIgnoreCase);

        private static string Base(string tag) => tag.IndexOf('-') is var dash and >= 0 ? tag[..dash] : tag;

        /// <summary>
        /// The folder for a language tag, ignoring case: the same tag, else a folder the tag starts with ("fr-FR" is fr,
        /// "zh-Hans-CN" is zh-Hans), else the script of a Chinese region ("zh-TW", "zh-HK" and "zh-MO" are zh-Hant, other
        /// "zh" tags zh-Hans), else a folder of the same language ("en" and "en-GB" are en-US).
        /// </summary>
        private static string? Match(string tag, string[] folders)
        {
            foreach (var folder in folders)
            {
                if (tag.Equals(folder, StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith(folder + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return folder;
                }
            }
            var language = Base(tag);
            if (language.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                language = tag[(tag.LastIndexOf('-') + 1)..].ToUpperInvariant() is "TW" or "HK" or "MO" ? "zh-Hant" : "zh-Hans";
                return folders.FirstOrDefault(f => f.Equals(language, StringComparison.OrdinalIgnoreCase));
            }
            foreach (var folder in folders)
            {
                if (folder.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase)) return folder;
            }
            return null;
        }

        /// <summary>A single path segment: not empty, without a slash, a backslash or "..".</summary>
        private static bool IsPlainName(string name) =>
            name.Length > 0 && name.IndexOfAny(['/', '\\']) < 0 && !name.Contains("..", StringComparison.Ordinal);

        private static string[] ReadFolders()
        {
            try
            {
                return Directory.Exists(StringsDir)
                    ? [.. Directory.GetDirectories(StringsDir).Select(d => Path.GetFileName(d)).Where(IsPlainName)
                        .Order(StringComparer.Ordinal)]
                    : [];
            }
            catch (Exception)
            {
                return [];
            }
        }

        private static IReadOnlyDictionary<string, string> Read(string language, string file) =>
            Files.GetOrAdd(Path.Combine(StringsDir, language, file + ".resw"), Load);

        /// <summary>A .resw file's data entries by name (MRT names ignore case); empty when missing or unreadable.</summary>
        private static IReadOnlyDictionary<string, string> Load(string path)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return values;
                foreach (var data in XDocument.Load(path).Root?.Elements("data") ?? Enumerable.Empty<XElement>())
                {
                    if (data.Attribute("name")?.Value is { } name && data.Element("value")?.Value is { } value)
                    {
                        values[name] = value;
                    }
                }
            }
            catch (Exception)
            {
                values.Clear();
            }
            return values;
        }
    }

    public sealed class ResourceCandidate
    {
        internal ResourceCandidate(string value, string language)
        {
            ValueAsString = value;
            QualifierValues = new Dictionary<string, string> { [KnownResourceQualifierName.Language] = language };
        }

        public string ValueAsString { get; }

        public IReadOnlyDictionary<string, string> QualifierValues { get; }
    }

    public static class KnownResourceQualifierName
    {
        public static string Language => "Language";
    }
}
