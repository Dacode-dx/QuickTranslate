using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace QuickTranslate
{
    internal static class LocalDictionary
    {
        private static readonly Regex EnglishPhrase = new Regex(@"^[A-Za-z]+(?:[ '\-][A-Za-z]+)*$");
        private static readonly string[] EnglishAlternatives = { "; " };
        private static readonly Regex Spaces = new Regex(@"[ \t]+");
        private static readonly Lazy<Index> Entries = new Lazy<Index>(Load);

        private sealed class Index
        {
            public readonly Dictionary<string, List<string>> Chinese =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<string>> EnglishToSimplified =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<string>> EnglishToTraditional =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        public static void WarmUp()
        {
            Task.Run(() => Entries.Value);
        }

        public static string Lookup(string text, Language source, Language target)
        {
            bool toEnglish = source.IsChinese && target == Language.English;
            bool toChinese = source == Language.English && target.IsChinese;
            if (!toEnglish && !toChinese) return null;

            string key = text.Trim();
            if (key.Length == 0 || key.Length > 64 || key.IndexOf('\n') >= 0 || key.IndexOf('\r') >= 0)
            {
                return null;
            }
            key = Spaces.Replace(key.Replace('’', '\''), " ");
            if (toChinese && !EnglishPhrase.IsMatch(key)) return null;
            var entries = Entries.Value;
            if (entries == null) return null;

            var index = toEnglish ? entries.Chinese : target == Language.SimplifiedChinese
                ? entries.EnglishToSimplified : entries.EnglishToTraditional;
            List<string> result;
            return index.TryGetValue(key, out result) ? string.Join("；", result) : null;
        }

        private static Index Load()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dictionary", "cedict.txt.gz");
            try
            {
                var index = new Index();
                using (var file = File.OpenRead(path))
                using (var decompressed = new GZipStream(file, CompressionMode.Decompress))
                using (var reader = new StreamReader(decompressed))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        int firstSpace = line.IndexOf(' ');
                        int secondSpace = firstSpace < 0 ? -1 : line.IndexOf(' ', firstSpace + 1);
                        int start = secondSpace < 0 ? -1 : line.IndexOf("] /", secondSpace, StringComparison.Ordinal);
                        if (start < 0) continue;

                        string traditional = line.Substring(0, firstSpace);
                        string simplified = line.Substring(firstSpace + 1, secondSpace - firstSpace - 1);
                        foreach (string raw in line.Substring(start + 3).Split('/'))
                        {
                            string definition = raw.Trim();
                            if (definition.Length == 0 || definition.StartsWith("CL:", StringComparison.Ordinal) ||
                                definition.StartsWith("variant of ", StringComparison.Ordinal) ||
                                definition.StartsWith("see ", StringComparison.Ordinal)) continue;

                            Add(index.Chinese, simplified, definition, 7);
                            if (traditional != simplified) Add(index.Chinese, traditional, definition, 7);

                            foreach (string meaning in definition.Split(EnglishAlternatives, StringSplitOptions.None))
                            {
                                string reverse = meaning.Trim().Replace('’', '\'');
                                if (reverse.StartsWith("to ", StringComparison.Ordinal)) reverse = reverse.Substring(3);
                                if (reverse.Length > 40 || !EnglishPhrase.IsMatch(reverse)) continue;
                                Add(index.EnglishToSimplified, reverse, simplified, 5);
                                Add(index.EnglishToTraditional, reverse, traditional, 5);
                            }
                        }
                    }
                }
                return index;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        private static void Add(Dictionary<string, List<string>> index, string key, string value, int limit)
        {
            List<string> existing;
            if (!index.TryGetValue(key, out existing))
            {
                existing = new List<string>(2);
                index.Add(key, existing);
            }
            if (existing.Count < limit && !existing.Contains(value)) existing.Add(value);
        }
    }
}
