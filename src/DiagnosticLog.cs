using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace QuickTranslate
{
    internal static class DiagnosticLog
    {
        private const long MaxFileBytes = 512 * 1024;
        private const int MaxFieldLength = 16384;
        private const string WriteMutexName = @"Local\QuickTranslate.DiagnosticLog";

        // Details must contain only predefined diagnostics, never translation or credential data.
        public static void Info(string name, string details = null)
        {
            Write("INFO", name, details);
        }

        public static void Error(string name, Exception error)
        {
            try
            {
                string details = null;
                if (error != null)
                {
                    details = string.Format(CultureInfo.InvariantCulture, "{0} HRESULT=0x{1:X8} {2}",
                        error.GetType().FullName, error.HResult, new StackTrace(error, false));
                }
                Write("ERROR", name, details);
            }
            catch (Exception)
            {
                // Diagnostics must not interfere with handling the original error.
            }
        }

        private static void Write(string level, string name, string details)
        {
            try
            {
                string localData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(localData))
                    localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(localData) || !Path.IsPathRooted(localData)) return;

                string directory = Path.Combine(localData, "QuickTranslate", "logs");
                int processId;
                using (var process = Process.GetCurrentProcess()) processId = process.Id;
                string line = string.Format(CultureInfo.InvariantCulture, "{0:O}\tPID={1}\t{2}\t{3}\t{4}{5}",
                    DateTimeOffset.Now, processId, level, OneLine(name), OneLine(details), Environment.NewLine);
                byte[] bytes = Encoding.UTF8.GetBytes(line);

                using (var mutex = new Mutex(false, WriteMutexName))
                {
                    if (!TryAcquire(mutex)) return;
                    try
                    {
                        Directory.CreateDirectory(directory);
                        var current = new FileInfo(Path.Combine(directory, "diagnostics.log"));
                        if (current.Exists && current.Length + bytes.Length > MaxFileBytes)
                        {
                            string recent = Path.Combine(directory, "diagnostics.1.log");
                            string oldest = Path.Combine(directory, "diagnostics.2.log");
                            if (File.Exists(recent))
                            {
                                File.Delete(oldest);
                                File.Move(recent, oldest);
                            }
                            File.Move(current.FullName, recent);
                        }
                        using (var stream = new FileStream(current.FullName, FileMode.Append, FileAccess.Write, FileShare.Read))
                        {
                            stream.Write(bytes, 0, bytes.Length);
                        }
                    }
                    finally
                    {
                        mutex.ReleaseMutex();
                    }
                }
            }
            catch (Exception)
            {
                // The application must continue if the log is locked or unavailable.
            }
        }

        private static bool TryAcquire(Mutex mutex)
        {
            try { return mutex.WaitOne(250); }
            catch (AbandonedMutexException) { return true; }
        }

        private static string OneLine(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.Length > MaxFieldLength)
            {
                int length = char.IsHighSurrogate(value[MaxFieldLength - 1]) ? MaxFieldLength - 1 : MaxFieldLength;
                value = value.Substring(0, length) + "…";
            }
            return value.Replace("\\", "\\\\").Replace("\r\n", "\n").Replace("\r", "\\r")
                .Replace("\n", "\\n").Replace("\t", "\\t");
        }
    }
}
