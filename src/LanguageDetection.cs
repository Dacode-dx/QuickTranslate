using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LanguageDetector = global::LanguageDetection.LanguageDetector;

namespace QuickTranslate
{
    internal static class LanguageDetection
    {
        private static readonly Regex Letters = new Regex(@"\p{L}");
        private static readonly Regex Han = new Regex(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]");
        private static readonly Regex Kana = new Regex(@"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d]");
        private static readonly Regex Hangul = new Regex(@"[\u1100-\u11ff\u3131-\u318e\uac00-\ud7a3]");
        private static readonly Lazy<LanguageDetector> Model = new Lazy<LanguageDetector>(() =>
        {
            var detector = new LanguageDetector { RandomSeed = 1 };
            detector.AddAllLanguages();
            return detector;
        });

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ServiceOptions
        {
            public UIntPtr Size;
            public string Category;
            public IntPtr InputLanguage;
            public IntPtr OutputLanguage;
            public IntPtr InputScript;
            public IntPtr OutputScript;
            public IntPtr InputContentType;
            public IntPtr OutputContentType;
            public IntPtr Guid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyBag
        {
            public UIntPtr Size;
            public IntPtr Ranges;
            public uint RangeCount;
            public IntPtr ServiceData;
            public uint ServiceDataSize;
            public IntPtr CallerData;
            public uint CallerDataSize;
            public IntPtr Context;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataRange
        {
            public uint Start;
            public uint End;
            public IntPtr Description;
            public uint DescriptionLength;
            public IntPtr Data;
            public uint DataSize;
            public IntPtr ContentType;
            public IntPtr ActionIds;
            public uint ActionCount;
            public IntPtr ActionNames;
        }

        [DllImport("elscore.dll")]
        private static extern int MappingGetServices(ref ServiceOptions options, out IntPtr services, out uint count);

        [DllImport("elscore.dll", CharSet = CharSet.Unicode)]
        private static extern int MappingRecognizeText(IntPtr service, string text, uint length, uint start,
            IntPtr options, ref PropertyBag bag);

        [DllImport("elscore.dll")]
        private static extern int MappingFreePropertyBag(ref PropertyBag bag);

        [DllImport("elscore.dll")]
        private static extern int MappingFreeServices(IntPtr services);

        public static string Detect(string text)
        {
            const int sampleLength = 4096;
            text = text.Trim();
            if (text.Length > sampleLength)
            {
                int length = char.IsHighSurrogate(text[sampleLength - 1]) ? sampleLength - 1 : sampleLength;
                text = text.Substring(0, length);
            }

            try
            {
                text = text.Normalize();
            }
            catch (ArgumentException)
            {
                return null;
            }

            int letterCount = Letters.Matches(text).Count;
            if (letterCount == 0) return null;
            int hanCount = Han.Matches(text).Count;
            int kanaCount = Kana.Matches(text).Count;
            int hangulCount = Hangul.Matches(text).Count;
            if (kanaCount > 0 && 2 * (kanaCount + hanCount) >= letterCount) return "ja";
            if (hangulCount > 0 && 2 * (hangulCount + hanCount) >= letterCount) return "ko";

            string windowsTag = DetectWithWindows(text);
            bool windowsDetectsChinese = windowsTag != null &&
                windowsTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            bool likelyChinese = windowsDetectsChinese || 2 * hanCount >= letterCount;
            if (likelyChinese)
            {
                if (string.Equals(windowsTag, "zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
                if (string.Equals(windowsTag, "zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
            }
            else
            {
                if (windowsTag == "en" && text.Length <= 60) return "en";
                if (hanCount == 0 && text.Length <= 40 &&
                    LocalDictionary.Lookup(text, Language.English, Language.SimplifiedChinese) != null)
                {
                    return "en";
                }
            }

            string modelTag;
            var model = Model.Value;
            lock (model)
            {
                modelTag = model.Detect(text);
            }

            if (likelyChinese)
            {
                if (windowsTag == "ja" && modelTag == "ja" && hanCount == letterCount) return "ja";
                return modelTag == "zh-tw" ? "zh-TW" : "zh-CN";
            }
            return string.IsNullOrEmpty(modelTag) ? windowsTag : modelTag;
        }

        private static string DetectWithWindows(string text)
        {
            var options = new ServiceOptions
            {
                Size = (UIntPtr)Marshal.SizeOf(typeof(ServiceOptions)),
                Category = "Language Detection"
            };
            IntPtr services;
            uint count;
            if (MappingGetServices(ref options, out services, out count) < 0) return null;
            try
            {
                if (count == 0) return null;
                var bag = new PropertyBag { Size = (UIntPtr)Marshal.SizeOf(typeof(PropertyBag)) };
                if (MappingRecognizeText(services, text, (uint)text.Length, 0, IntPtr.Zero, ref bag) < 0)
                {
                    return null;
                }
                try
                {
                    if (bag.RangeCount == 0 || bag.Ranges == IntPtr.Zero) return null;
                    var range = (DataRange)Marshal.PtrToStructure(bag.Ranges, typeof(DataRange));
                    if (range.Data == IntPtr.Zero || range.DataSize < sizeof(char)) return null;
                    // Windows returns a UTF-16 list of language tags ordered by relevance.
                    string languages = Marshal.PtrToStringUni(range.Data, checked((int)(range.DataSize / sizeof(char))));
                    int separator = languages.IndexOf('\0');
                    return separator < 0 ? languages : languages.Substring(0, separator);
                }
                finally
                {
                    MappingFreePropertyBag(ref bag);
                }
            }
            finally
            {
                if (services != IntPtr.Zero) MappingFreeServices(services);
            }
        }
    }
}
