using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickTranslate
{
    internal static class TesseractRecognition
    {
        public const int SingleLine = 7;
        private const int SparseText = 11;
        private const string Library = "tesseract55.dll";
        private static readonly string Directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocr");
        private static readonly Lazy<IntPtr> NativeLibrary = new Lazy<IntPtr>(LoadNativeLibrary);

        public static readonly Model English = new Model("eng");
        public static readonly Model SimplifiedChinese = new Model("chi_sim");
        public static readonly Model TraditionalChinese = new Model("chi_tra");

        internal sealed class Model
        {
            public readonly string Language;
            public readonly Lazy<byte[]> Data;

            public Model(string language)
            {
                Language = language;
                Data = new Lazy<byte[]>(() =>
                {
                    string path = Path.Combine(Directory, language + ".traineddata");
                    if (!File.Exists(path))
                    {
                        throw new InvalidOperationException("图片识别模型缺失，请完整解压程序文件夹。");
                    }
                    return File.ReadAllBytes(path);
                });
            }
        }

        internal sealed class Result
        {
            public readonly string Text;
            public readonly int Confidence;

            public Result(string text, int confidence)
            {
                Text = text;
                Confidence = confidence;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr reserved, uint flags);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr TessBaseAPICreate();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int TessBaseAPIInit5(IntPtr engine, byte[] data, int dataSize,
            string language, int mode, IntPtr configurations, int configurationCount, IntPtr names,
            IntPtr values, UIntPtr variableCount, int setOnlyNonDebugParameters);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void TessBaseAPISetPageSegMode(IntPtr engine, int mode);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void TessBaseAPISetImage(IntPtr engine, byte[] pixels, int width,
            int height, int bytesPerPixel, int bytesPerLine);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void TessBaseAPISetSourceResolution(IntPtr engine, int ppi);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr TessBaseAPIGetUTF8Text(IntPtr engine);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int TessBaseAPIMeanTextConf(IntPtr engine);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void TessDeleteText(IntPtr text);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void TessBaseAPIDelete(IntPtr engine);

        private static IntPtr LoadNativeLibrary()
        {
            string libraryFile = Path.Combine(Directory, Library);
            if (!File.Exists(libraryFile) || !File.Exists(Path.Combine(Directory, "leptonica-1.87.0.dll")))
            {
                throw new InvalidOperationException("图片识别组件缺失，请完整解压程序文件夹。");
            }

            const uint loadDllDirectoryAndDefaults = 0x00000100 | 0x00001000;
            return LoadLibraryEx(libraryFile, IntPtr.Zero, loadDllDirectoryAndDefaults);
        }

        public static Result Read(Model model, byte[] pixels, int width, int height, int pageSegMode = SparseText)
        {
            if (NativeLibrary.Value == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法加载图片识别组件，请检查 Visual C++ x64 运行库。");
            }
            byte[] data = model.Data.Value;
            IntPtr engine = TessBaseAPICreate();
            try
            {
                const int lstmOnly = 1;
                if (TessBaseAPIInit5(engine, data, data.Length, model.Language, lstmOnly, IntPtr.Zero,
                    0, IntPtr.Zero, IntPtr.Zero, UIntPtr.Zero, 0) != 0)
                {
                    throw new InvalidOperationException("无法启动图片识别，请检查程序文件是否完整。");
                }

                TessBaseAPISetPageSegMode(engine, pageSegMode);
                TessBaseAPISetImage(engine, pixels, width, height, 1, width);
                TessBaseAPISetSourceResolution(engine, 150);
                IntPtr text = TessBaseAPIGetUTF8Text(engine);
                if (text == IntPtr.Zero) return new Result("", 0);
                try
                {
                    int length = 0;
                    while (Marshal.ReadByte(text, length) != 0) length++;
                    var bytes = new byte[length];
                    Marshal.Copy(text, bytes, 0, length);
                    return new Result(Encoding.UTF8.GetString(bytes).Trim(), TessBaseAPIMeanTextConf(engine));
                }
                finally
                {
                    TessDeleteText(text);
                }
            }
            finally
            {
                TessBaseAPIDelete(engine);
            }
        }
    }
}
