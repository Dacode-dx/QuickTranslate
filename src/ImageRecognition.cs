using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Imaging = Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace QuickTranslate
{
    internal static class ImageRecognition
    {
        public const int MinimumAutomaticTranslationConfidence = 50;
        private const string EastAsianCharacters = @"[\u3001-\u30ff\u3400-\u9fff\uf900-\ufaff\uff01-\uff60]";
        private static readonly Regex Han = new Regex(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]");
        private static readonly Regex EastAsianSpacing = new Regex(
            "(?<=" + EastAsianCharacters + @")[ \t]+(?=" + EastAsianCharacters + ")");

        private static readonly MethodInfo AsTask = typeof(WindowsRuntimeSystemExtensions).GetMethods()
            .Single(method => method.Name == "AsTask" && method.IsGenericMethodDefinition &&
                method.GetParameters().Length == 2 && method.GetParameters()[0].ParameterType.IsGenericType &&
                method.GetParameters()[1].ParameterType == typeof(CancellationToken) &&
                method.GetParameters()[0].ParameterType.GetGenericTypeDefinition().FullName ==
                    "Windows.Foundation.IAsyncOperation`1");

        internal sealed class Result
        {
            public readonly string Text;
            public readonly int? Confidence;

            public Result(string text, int? confidence)
            {
                Text = text;
                Confidence = confidence;
            }
        }

        public static BitmapSource OpenImage(string path)
        {
            using (var stream = File.OpenRead(path))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }

        public static async Task<Result> ReadAsync(BitmapSource image, Language sourceLanguage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (sourceLanguage == null || sourceLanguage == Language.English || sourceLanguage.IsChinese)
            {
                return ReadBundled(image, sourceLanguage, token);
            }

            var installed = OcrEngine.AvailableRecognizerLanguages;
            var requested = new Windows.Globalization.Language(sourceLanguage.OcrTag);
            var language = installed.FirstOrDefault(candidate => string.Equals(
                candidate.LanguageTag, requested.LanguageTag, StringComparison.OrdinalIgnoreCase));
            language = language ?? installed.FirstOrDefault(candidate => string.Equals(
                candidate.Script, requested.Script, StringComparison.OrdinalIgnoreCase) &&
                candidate.LanguageTag.Split('-')[0] == requested.LanguageTag.Split('-')[0]);

            if (language == null)
            {
                throw new InvalidOperationException("请在 Windows「设置 → 时间和语言 → 语言」中安装" +
                    sourceLanguage.Name + "语言的光学字符识别组件。");
            }

            var engine = OcrEngine.TryCreateFromLanguage(language);
            if (engine == null) throw new InvalidOperationException("无法启动 Windows 图片识别，请检查语言组件。");

            image = ToGrayscale(image, (int)OcrEngine.MaxImageDimension);
            using (var writer = new DataWriter())
            {
                writer.WriteBytes(CopyPixels(image));
                using (var bitmap = Imaging.SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(),
                    Imaging.BitmapPixelFormat.Gray8, image.PixelWidth, image.PixelHeight))
                {
                    token.ThrowIfCancellationRequested();
                    var result = await Await<OcrResult>(engine.RecognizeAsync(bitmap), token);
                    string text = string.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
                    text = sourceLanguage.Code == "ja" ? EastAsianSpacing.Replace(text, "") : text;
                    return new Result(text, null);
                }
            }
        }

        private static Result ReadBundled(BitmapSource image, Language source, CancellationToken token)
        {
            image = ToGrayscale(image, 4096);
            byte[] pixels = CopyPixels(image);
            var result = ReadBundledPixels(image, pixels, source, token);
            token.ThrowIfCancellationRequested();
            if (result.Confidence >= 65 || image.PixelHeight > 160 || image.PixelWidth > 1024 ||
                image.PixelWidth < 2 * image.PixelHeight) return new Result(result.Text, result.Confidence);

            var band = FindDarkBand(pixels, image.PixelWidth, image.PixelHeight);
            if (!band.IsEmpty)
            {
                var enlarged = ToGrayscale(new CroppedBitmap(image, band), 4096, 2.0);
                var inverted = CopyPixels(enlarged);
                for (int i = 0; i < inverted.Length; i++) inverted[i] = (byte)(255 - inverted[i]);
                var retry = ReadBundledPixels(enlarged, inverted, source, token);
                token.ThrowIfCancellationRequested();
                if (retry.Confidence >= 65 && retry.Text.Any(char.IsLetterOrDigit))
                    return new Result(retry.Text, retry.Confidence);
            }

            // Light lettering on textured buttons can be lost among darker borders and shadows.
            const byte lightTextThreshold = 220;
            for (int i = 0; i < pixels.Length; i++) pixels[i] = pixels[i] >= lightTextThreshold ? (byte)0 : (byte)255;
            var highContrast = BitmapSource.Create(image.PixelWidth, image.PixelHeight, image.DpiX, image.DpiY,
                PixelFormats.Gray8, null, pixels, image.PixelWidth);
            var lightText = ReadBundledPixels(highContrast, pixels, source, token);
            token.ThrowIfCancellationRequested();
            var selected = lightText.Confidence >= 75 && lightText.Text.Any(char.IsLetterOrDigit)
                ? lightText : result;
            return new Result(selected.Text, selected.Confidence);
        }

        private static TesseractRecognition.Result ReadBundledPixels(BitmapSource image, byte[] pixels, Language source,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int width = image.PixelWidth;
            int height = image.PixelHeight;

            if (source == Language.English)
            {
                return TesseractRecognition.Read(TesseractRecognition.English, pixels, width, height);
            }

            var model = source != null && source.Code == "zh-TW" ? TesseractRecognition.TraditionalChinese :
                TesseractRecognition.SimplifiedChinese;
            var chinese = TesseractRecognition.Read(model, pixels, width, height);
            if (chinese.Confidence < 70 && width <= 180 && height <= 52 &&
                chinese.Text.Split('\n').Count(line => line.Trim().Length > 1) <= 1)
            {
                token.ThrowIfCancellationRequested();
                // Short Chinese labels can benefit from a second pass as one enlarged line.
                var enlarged = ToGrayscale(image, 4096, 3.0);
                var retry = TesseractRecognition.Read(model, CopyPixels(enlarged), enlarged.PixelWidth,
                    enlarged.PixelHeight, TesseractRecognition.SingleLine);
                if (retry.Confidence > chinese.Confidence) chinese = retry;
            }

            int hanCount = Han.Matches(chinese.Text).Count;
            int letterCount = chinese.Text.Count(char.IsLetter);
            bool likelyChinese = hanCount >= 2 && 2 * hanCount >= letterCount && chinese.Confidence >= 60;
            if (source == null && !likelyChinese)
            {
                token.ThrowIfCancellationRequested();
                var english = TesseractRecognition.Read(TesseractRecognition.English, pixels, width, height);
                if (english.Text.Length > 0 && (hanCount == 0 || chinese.Confidence < english.Confidence))
                    return english;
            }
            return new TesseractRecognition.Result(EastAsianSpacing.Replace(chinese.Text, ""), chinese.Confidence);
        }

        private static Int32Rect FindDarkBand(byte[] pixels, int width, int height)
        {
            const byte dark = 100;
            int left = 0;
            int runWidth = Math.Max(48, width / 2) - 1;
            int anchorRow = -1;
            for (int y = 0; y < height; y++)
            {
                int runStart = 0;
                int row = y * width;
                for (int x = 0; x <= width; x++)
                {
                    if (x < width && pixels[row + x] <= dark) continue;
                    if (x - runStart > runWidth)
                    {
                        left = runStart;
                        runWidth = x - runStart;
                        anchorRow = y;
                    }
                    runStart = x + 1;
                }
            }
            if (anchorRow < 0) return Int32Rect.Empty;

            // Follow the solid sides of the tooltip so the text inside can interrupt dark runs.
            int inset = Math.Max(3, Math.Min(7, runWidth / 50));
            int right = left + runWidth;
            int leftProbe = left + inset;
            int rightProbe = right - inset - 1;
            int top = anchorRow;
            int bottom = anchorRow + 1;
            while (top > 0 && pixels[(top - 1) * width + leftProbe] <= dark &&
                pixels[(top - 1) * width + rightProbe] <= dark) top--;
            while (bottom < height && pixels[bottom * width + leftProbe] <= dark &&
                pixels[bottom * width + rightProbe] <= dark) bottom++;
            if (bottom - top < 14 || bottom - top > 72) return Int32Rect.Empty;

            int verticalInset = Math.Max(2, (bottom - top) / 10);
            if (left > 0) left += inset;
            if (right < width) right -= inset;
            if (top > 0) top += verticalInset;
            if (bottom < height) bottom -= verticalInset;
            return new Int32Rect(left, top, right - left, bottom - top);
        }

        private static BitmapSource ToGrayscale(BitmapSource image, int maxDimension, double preferredScale = 1.0)
        {
            double scale = Math.Min(preferredScale, maxDimension / (double)Math.Max(image.PixelWidth, image.PixelHeight));
            if (scale != 1.0) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            return image.Format == PixelFormats.Gray8 ? image : new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
        }

        private static byte[] CopyPixels(BitmapSource image)
        {
            var pixels = new byte[image.PixelWidth * image.PixelHeight];
            image.CopyPixels(pixels, image.PixelWidth, 0);
            return pixels;
        }

        // Resolve the projected WinRT interface at runtime when built with the in-box Framework compiler.
        private static Task<T> Await<T>(object operation, CancellationToken token)
        {
            return (Task<T>)AsTask.MakeGenericMethod(typeof(T)).Invoke(null, new[] { operation, (object)token });
        }
    }
}
