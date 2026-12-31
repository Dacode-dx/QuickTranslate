using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LanguageDetector = global::LanguageDetection.LanguageDetector;

namespace QuickTranslate
{
    internal static class LanguageDetection
    {
        private static readonly Regex Letters = new Regex(@"\p{L}");
        private static readonly Regex Words = new Regex(@"\p{L}+");
        private static readonly Regex ShortAsciiWord = new Regex(@"\A[^\p{L}]*[A-Za-z]{1,6}[^\p{L}]*\z");
        private static readonly Regex LatinLetterCharacters = new Regex(
            @"[\u0041-\u024F\u1E00-\u1EFF\u2C60-\u2C7F\uA720-\uA7FF\uAB30-\uAB6F\uFF21-\uFF3A\uFF41-\uFF5A]");
        private static readonly Regex Han = new Regex(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]");
        private static readonly Regex Kana = new Regex(@"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d]");
        private static readonly Regex Hangul = new Regex(@"[\u1100-\u11ff\u3131-\u318e\uac00-\ud7a3]");
        // Supplementary CJK ideographs are represented by surrogate pairs in .NET Framework.
        private const string SupplementaryHan =
            @"[\uD840-\uD87A][\uDC00-\uDFFF]|\uD87B[\uDC00-\uDE5F]|\uD87E[\uDC00-\uDE1F]|" +
            @"[\uD880-\uD88C][\uDC00-\uDFFF]|\uD88D[\uDC00-\uDC79]";
        private const string LatinLetters =
            @"[\u0041-\u007A\u00C0-\u024F\u1E00-\u1EFF\u2C60-\u2C7F" +
            @"\uA720-\uA7FF\uAB30-\uAB6F\uFF21-\uFF3A\uFF41-\uFF5A-[^\p{L}]]+";
        private static readonly Regex ChineseEnglishLetters = new Regex(
            @"(?<han>" + Han + "|" + SupplementaryHan + @")|(?<latin>" + LatinLetters + @")|\p{L}");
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

        public static string DetectChineseEnglish(string text)
        {
            text = NormalizeSample(text);
            if (string.IsNullOrEmpty(text)) return null;

            int hanCount = 0;
            int latinCount = 0;
            int latinWordCount = 0;
            int otherLetterCount = 0;
            var chineseText = new StringBuilder();
            foreach (Match match in ChineseEnglishLetters.Matches(text))
            {
                if (match.Groups["han"].Success)
                {
                    hanCount++;
                    chineseText.Append(match.Value);
                }
                else if (match.Groups["latin"].Success)
                {
                    latinCount += match.Length;
                    latinWordCount++;
                }
                else
                {
                    otherLetterCount++;
                }
            }

            if (hanCount + latinCount == 0 || otherLetterCount > hanCount + latinCount) return null;
            // Chinese with a short Latin name can have fewer letters than the name.
            bool mixedChinese = hanCount >= 2 && latinWordCount <= 2 * hanCount;
            if (hanCount == 0 || (4 * hanCount < latinCount && !mixedChinese)) return "en";

            string chineseSample = chineseText.ToString();
            string chineseVariant = ChineseVariantFromWindows(DetectWithWindows(chineseSample));
            if (otherLetterCount > 0 && (Kana.IsMatch(text) || Hangul.IsMatch(text)))
            {
                string windowsTag = DetectWithWindows(text);
                if ((windowsTag == "ja" || windowsTag == "ko") &&
                    (chineseVariant == null || 2 * otherLetterCount >= hanCount))
                {
                    return latinCount > hanCount + otherLetterCount ? "en" : null;
                }
            }
            return chineseVariant ?? (DetectWithModel(chineseSample) == "zh-tw" ? "zh-TW" : "zh-CN");
        }

        public static string Detect(string text)
        {
            text = NormalizeSample(text);
            if (string.IsNullOrEmpty(text)) return null;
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
                string chineseVariant = ChineseVariantFromWindows(windowsTag);
                if (chineseVariant != null) return chineseVariant;
            }
            else
            {
                if (windowsTag == "en" && text.Length <= 60) return "en";
                // The model can confidently misclassify short words where Windows has no result.
                if (string.IsNullOrEmpty(windowsTag) && ShortAsciiWord.IsMatch(text)) return "en";
            }

            ModelResult modelResult = DetectWithModelAll(text);
            string modelTag = modelResult == null ? null : modelResult.Language;

            if (likelyChinese)
            {
                if (windowsTag == "ja" && modelTag == "ja" && hanCount == letterCount) return "ja";
                return modelTag == "zh-tw" ? "zh-TW" : "zh-CN";
            }

            if (IsMostlyLatin(text, letterCount))
            {
                if (!HasEnoughLatinContext(text, letterCount) || !IsConfident(modelResult))
                {
                    if (modelResult == null || string.Equals(modelTag, windowsTag,
                        StringComparison.OrdinalIgnoreCase))
                        return windowsTag;
                    return null;
                }
            }

            return string.IsNullOrEmpty(modelTag) ? windowsTag : modelTag;
        }

        private static string NormalizeSample(string text)
        {
            const int sampleLength = 4096;
            if (text == null) return null;
            text = text.Trim();
            if (text.Length > sampleLength)
            {
                int length = char.IsHighSurrogate(text[sampleLength - 1]) ? sampleLength - 1 : sampleLength;
                text = text.Substring(0, length);
            }

            try
            {
                return text.Normalize();
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static string ChineseVariantFromWindows(string windowsTag)
        {
            if (string.Equals(windowsTag, "zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            if (string.Equals(windowsTag, "zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
            return null;
        }

        private static string DetectWithModel(string text)
        {
            var model = Model.Value;
            lock (model)
            {
                return model.Detect(text);
            }
        }

        private static ModelResult DetectWithModelAll(string text)
        {
            var model = Model.Value;
            lock (model)
            {
                ModelResult result = null;
                double secondProbability = 0;
                foreach (var candidate in model.DetectAll(text))
                {
                    if (result == null)
                    {
                        result = new ModelResult(candidate.Language, candidate.Probability);
                    }
                    else
                    {
                        secondProbability = candidate.Probability;
                        break;
                    }
                }

                if (result != null) result.SecondProbability = secondProbability;
                return result;
            }
        }

        private static bool IsMostlyLatin(string text, int letterCount)
        {
            return 5 * LatinLetterCharacters.Matches(text).Count >= 4 * letterCount;
        }

        private static bool HasEnoughLatinContext(string text, int letterCount)
        {
            return letterCount >= 12 && Words.Matches(text).Count >= 3;
        }

        private static bool IsConfident(ModelResult result)
        {
            return result != null && result.Probability >= 0.65 &&
                result.Probability - result.SecondProbability >= 0.20;
        }

        private sealed class ModelResult
        {
            public readonly string Language;
            public readonly double Probability;
            public double SecondProbability;

            public ModelResult(string language, double probability)
            {
                Language = language;
                Probability = probability;
            }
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
