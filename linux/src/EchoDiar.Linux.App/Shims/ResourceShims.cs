using System.Collections.Concurrent;
using System.Xml.Linq;

// MRT Core resources for the Linux head (Loc.cs). ResourceLoader is Uno's own and is not shimmed: it reads the .resw
// files linked as PRIResource (spike 1.1: Loc.T and x:Uid texts show). Uno's ResourceManager, ResourceMap,
// ResourceCandidate and KnownResourceQualifierName are all NotImplemented, so Loc.Plural found no resource and fell back
// to the English source text. These shadows (CS0436, suppressed in the csproj) read the Windows .resw files themselves
// from Strings/<language>/<file>.resw next to the app binary, and report the language each value came from, as
// Loc.Plural needs to pick the "one" form only in that same language.

namespace Microsoft.Windows.ApplicationModel.Resources
{
    // LINUX-STUB: 4.4 (resources). Finds nothing until 3.3 copies the .resw files to Strings/ next to the binary; only the
    // Language qualifier is supported.
    public sealed class ResourceManager
    {
        public ResourceMap MainResourceMap { get; } = new(null);
    }

    public sealed class ResourceMap
    {
        private const string DefaultLanguage = "en-US";

        private static readonly string StringsDir = Path.Combine(global::System.AppContext.BaseDirectory, "Strings");
        private static readonly Lazy<string[]> Folders = new(ReadFolders);
        private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Files = new();

        // The .resw file name (without extension) of a subtree; null for the main map, whose names are "<file>/<key>".
        private readonly string? _file;

        internal ResourceMap(string? file) => _file = file;

        public ResourceMap GetSubtree(string reference) => new(reference);

        /// <summary>
        /// The value of <paramref name="resource"/> in the first app language that has it (as MRT resolves a candidate),
        /// en-US last; null when no language has it or the files are missing.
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
            foreach (var language in Languages())
            {
                if (Read(language, file).TryGetValue(key, out var value)) return new ResourceCandidate(value, language);
            }
            return null;
        }

        /// <summary>The language folders to search, in order: the app languages (override first), then en-US.</summary>
        private static IEnumerable<string> Languages()
        {
            var folders = Folders.Value;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in RequestedTags())
            {
                if (Match(tag, folders) is { } folder && seen.Add(folder)) yield return folder;
            }
        }

        private static List<string?> RequestedTags()
        {
            var tags = new List<string?>();
            try
            {
                tags.Add(global::Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride);
                tags.AddRange(global::Windows.Globalization.ApplicationLanguages.Languages);
            }
            catch (Exception)
            {
                // Uno's language list unavailable: the UI culture alone.
            }
            tags.Add(global::System.Globalization.CultureInfo.CurrentUICulture.Name);
            tags.Add(DefaultLanguage);
            return tags;
        }

        /// <summary>
        /// The folder for a language tag, ignoring case: the same tag, else a folder the tag starts with ("fr-FR" is fr,
        /// "zh-Hans-CN" is zh-Hans), else a folder of the same language ("en-GB" is en-US, "zh-CN" is zh-Hans).
        /// </summary>
        private static string? Match(string? tag, string[] folders)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            foreach (var folder in folders)
            {
                if (tag.Equals(folder, StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith(folder + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return folder;
                }
            }
            var dash = tag.IndexOf('-');
            var language = dash < 0 ? tag : tag[..dash];
            foreach (var folder in folders)
            {
                if (folder.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase)) return folder;
            }
            return null;
        }

        private static string[] ReadFolders()
        {
            try
            {
                return Directory.Exists(StringsDir)
                    ? [.. Directory.GetDirectories(StringsDir).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal)]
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
