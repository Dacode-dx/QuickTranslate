using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace QuickTranslate
{
    internal static class UpdateInstaller
    {
        public const string InstanceMutex = @"Local\QuickTranslate";
        public const string ApplyArgument = "--apply-update";
        public const string FinishArgument = "--finish-update";
        private const string FailedArgument = "--update-failed";
        private const string StagePrefix = ".quicktranslate-update-";
        private const string ExecutableName = "轻译.exe";
        private const string HelperName = "apply.exe";
        private const string InstallMutex = @"Local\QuickTranslate.InstallUpdate";
        private static readonly string Executable = Assembly.GetExecutingAssembly().Location;
        private static readonly string InstallDirectory = Path.GetDirectoryName(Executable);

        public static async Task PrepareAsync(ReleaseUpdate release, bool startInTray, IProgress<double?> progress,
            CancellationToken cancellation)
        {
            string stage = Path.Combine(InstallDirectory, StagePrefix + Guid.NewGuid().ToString("N"));
            string phase = "stage_create";
            var timer = Stopwatch.StartNew();
            DiagnosticLog.Info("update.prepare.begin", "version=" + release.Version + " package=" + release.PackageName);
            try
            {
                Directory.CreateDirectory(stage);
                string zip = Path.Combine(stage, "release.zip");
                phase = "download";
                timer.Restart();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    await release.DownloadAsync(zip, progress, timeout.Token).ConfigureAwait(false);
                    progress.Report(null);
                    LogPhase("update.prepare.download", "success", timer, null);
                    phase = "extract_validate";
                    timer.Restart();
                    await Task.Run(() => Extract(zip, stage, release.Number, timeout.Token), timeout.Token)
                        .ConfigureAwait(false);
                    LogPhase("update.prepare.extract", "success", timer, null);
                }
                cancellation.ThrowIfCancellationRequested();
                File.Delete(zip);
                phase = "stage_helper";
                timer.Restart();
                string helper = Path.Combine(stage, HelperName);
                File.Copy(Executable, helper);
                File.WriteAllText(Path.Combine(stage, "target.txt"), Path.GetFileName(Executable));
                LogPhase("update.prepare.helper", "success", timer, null);
                phase = "start_helper";
                timer.Restart();
                using (var current = Process.GetCurrentProcess())
                using (var process = Start(helper, ApplyArgument + " " + current.Id + TraySwitch(startInTray)))
                {
                    if (process == null) throw new IOException("无法启动更新程序。");
                }
                LogPhase("update.prepare.complete", "success", timer, null);
            }
            catch (Exception error)
            {
                string code = error is OperationCanceledException && !cancellation.IsCancellationRequested
                    ? "timeout"
                    : ResultCode(error);
                LogPhase("update.prepare.failed", "failure phase=" + phase, timer, code);
                TryDelete(stage);
                throw;
            }
        }

        private static void Extract(string zip, string stage, Version version, CancellationToken token)
        {
            string payload = Path.Combine(stage, "payload");
            Directory.CreateDirectory(payload);
            long bytes = 0;
            var buffer = new byte[81920];
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string path = entry.FullName.Replace('/', '\\');
                    if (path == "ocr\\") continue;
                    var parts = path.Split('\\');
                    if (parts.Length > 2 || (parts.Length == 2 && parts[0] != "ocr") ||
                        parts.Any(part => !IsFileName(part)))
                        throw new InvalidDataException("更新包包含无效的文件路径。");

                    string target = Path.Combine(payload, path == ExecutableName ? Path.GetFileName(Executable) : path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var input = entry.Open())
                    using (var output = new FileStream(target, FileMode.CreateNew))
                    {
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            token.ThrowIfCancellationRequested();
                            bytes += read;
                            if (bytes > 1024L * 1024 * 1024) throw new InvalidDataException("更新包解压后超过大小限制。");
                            output.Write(buffer, 0, read);
                        }
                    }
                }
            }

            string candidate = Path.Combine(payload, Path.GetFileName(Executable));
            if (!File.Exists(candidate)) throw new InvalidDataException("更新包缺少轻译程序。");
            var assembly = AssemblyName.GetAssemblyName(candidate);
            if (assembly.Name != typeof(UpdateInstaller).Assembly.GetName().Name || assembly.Version != version)
                throw new InvalidDataException("更新包里的程序版本与发行版本不一致。");
        }

        public static void Apply(string[] args)
        {
            string stage = InstallDirectory;
            if (!IsStageName(Path.GetFileName(stage)) || Path.GetFileName(Executable) != HelperName) return;
            DiagnosticLog.Info("update.apply.begin", "result=started");
            using (var installation = new Mutex(false, InstallMutex))
            {
                if (!Acquire(installation, 15000))
                {
                    DiagnosticLog.Info("update.apply.lock", "result=failure code=timeout");
                    return;
                }
                try { ApplyPackage(args, stage); }
                finally { installation.ReleaseMutex(); }
            }
        }

        public static bool WaitForInstallation(string[] args)
        {
            if (args.Length >= 3 && args[0] == FinishArgument && IsStageName(args[1]))
            {
                EventWaitHandle ready;
                if (EventWaitHandle.TryOpenExisting(ReadyName(args[1]), out ready))
                {
                    ready.Dispose();
                    return true;
                }
            }
            using (var installation = new Mutex(false, InstallMutex))
            {
                if (!Acquire(installation, 20000)) return false;
                installation.ReleaseMutex();
                return true;
            }
        }

        private static void ApplyPackage(string[] args, string stage)
        {
            string target = null;
            string phase = "validate";
            bool startInTray = args.Contains(UserSettings.TrayArgument);
            var installed = new System.Collections.Generic.List<InstalledFile>();
            var timer = Stopwatch.StartNew();
            try
            {
                string parent = Path.GetDirectoryName(stage);
                string targetName = File.ReadAllText(Path.Combine(stage, "target.txt"));
                if (!IsFileName(targetName) || !targetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新目标无效。");
                target = Path.Combine(parent, targetName);
                int processId;
                if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out processId))
                    throw new InvalidDataException("更新进程无效。");
                using (var instance = new Mutex(false, InstanceMutex))
                {
                    if (!WaitForExit(processId, 15000)) throw new IOException("轻译没有及时退出。");
                    if (!Acquire(instance, 0)) throw new IOException("轻译仍在运行。");
                    phase = "replace_files";
                    timer.Restart();
                    try
                    {
                        ReplaceFiles(parent, stage, targetName, installed);
                        LogPhase("update.apply.replace", "success", timer, null);
                    }
                    finally { instance.ReleaseMutex(); }
                }

                phase = "restart";
                timer.Restart();
                if (!Restart(target, stage, startInTray, false))
                    throw new IOException("新版轻译启动失败。");
                LogPhase("update.apply.complete", "success", timer, null);
            }
            catch (Exception error)
            {
                LogPhase("update.apply.failed", "failure phase=" + phase, timer, ResultCode(error));
                string detail = error.Message;
                bool rollbackSucceeded = true;
                timer.Restart();
                try { RestoreFiles(installed); }
                catch (Exception restoreError)
                {
                    rollbackSucceeded = false;
                    detail += "\n" + restoreError.Message;
                    LogPhase("update.apply.rollback", "failure", timer, ResultCode(restoreError));
                }
                if (rollbackSucceeded)
                    LogPhase("update.apply.rollback", "success", timer, null);
                if (rollbackSucceeded && target != null && installed.Count == 0 &&
                    Restart(target, stage, startInTray, true))
                {
                    DiagnosticLog.Info("update.apply.recovery", "result=old_version_started");
                    return;
                }
                System.Windows.MessageBox.Show("无法完成更新。\n\n" + detail + "\n\n更新文件位于 " + stage,
                    "轻译更新", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
        }

        private static void ReplaceFiles(string destination, string stage, string targetName,
            System.Collections.Generic.List<InstalledFile> installed)
        {
            string payload = Path.Combine(stage, "payload");
            string backup = Path.Combine(stage, "backup");
            var files = Directory.GetFiles(payload, "*", SearchOption.AllDirectories)
                .Select(path => path.Substring(payload.Length + 1))
                .OrderBy(path => string.Equals(path, targetName, StringComparison.OrdinalIgnoreCase));
            foreach (string path in files)
            {
                string target = Path.Combine(destination, path);
                string saved = Path.Combine(backup, path);
                string folder = Path.GetDirectoryName(target);
                Directory.CreateDirectory(folder);
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                    (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0))
                    throw new IOException("更新目录中存在链接文件。");
                if (File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(saved));
                    File.Replace(Path.Combine(payload, path), target, saved);
                    installed.Add(new InstalledFile(target, saved));
                }
                else
                {
                    File.Move(Path.Combine(payload, path), target);
                    installed.Add(new InstalledFile(target, null));
                }
            }
        }

        private static void RestoreFiles(System.Collections.Generic.List<InstalledFile> files)
        {
            while (files.Count != 0)
            {
                var file = files[files.Count - 1];
                if (file.Backup == null) File.Delete(file.Target);
                else if (File.Exists(file.Target)) File.Replace(file.Backup, file.Target, null);
                else File.Move(file.Backup, file.Target);
                files.RemoveAt(files.Count - 1);
            }
        }

        private static bool Restart(string target, string stage, bool startInTray, bool failed)
        {
            var timer = Stopwatch.StartNew();
            bool succeeded = false;
            string code = "unexpected";
            string stageName = Path.GetFileName(stage);
            try
            {
                if (!File.Exists(target))
                {
                    code = "missing_target";
                    return false;
                }
                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(stageName)))
                using (var current = Process.GetCurrentProcess())
                using (var child = Start(target, FinishArgument + " " + stageName + " " + current.Id +
                    TraySwitch(startInTray) + (failed ? " " + FailedArgument : "")))
                {
                    if (child == null)
                    {
                        code = "process_start_failed";
                        return false;
                    }
                    for (int attempt = 0; attempt < 60; attempt++)
                    {
                        if (ready.WaitOne(250))
                        {
                            succeeded = true;
                            code = null;
                            return true;
                        }
                        if (child.HasExited)
                        {
                            code = "process_exited_early";
                            return false;
                        }
                    }
                    try { child.Kill(); }
                    catch (InvalidOperationException) { if (!child.HasExited) throw; }
                    child.WaitForExit(5000);
                    code = "startup_timeout";
                    return false;
                }
            }
            catch (System.ComponentModel.Win32Exception) { code = "process_start_failed"; return false; }
            finally { LogPhase("update.restart", succeeded ? "success" : "failure", timer, code); }
        }

        public static bool Complete(string[] args)
        {
            int helperId;
            if (args.Length < 3 || args[0] != FinishArgument || !IsStageName(args[1]) ||
                !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out helperId)) return false;
            string stage = Path.Combine(InstallDirectory, args[1]);
            try
            {
                using (var ready = EventWaitHandle.OpenExisting(ReadyName(args[1]))) ready.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                DiagnosticLog.Info("update.finish", "result=failure code=ready_event_missing");
                return false;
            }

            DiagnosticLog.Info("update.finish", "result=ready_signaled");

            Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    if (!WaitForExit(helperId, 20000))
                    {
                        LogPhase("update.finish.helper_exit", "failure", timer, "timeout");
                        return;
                    }
                    LogPhase("update.finish.helper_exit", "success", timer, null);
                    if (File.Exists(Path.Combine(stage, HelperName)) && File.Exists(Path.Combine(stage, "target.txt")) &&
                        (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0)
                        TryDelete(stage);
                    else
                        DiagnosticLog.Info("update.finish.cleanup", "result=skipped code=stage_validation_failed");
                }
                catch (Exception error)
                {
                    DiagnosticLog.Info("update.finish.cleanup", "result=failure code=" + ResultCode(error));
                }
            });
            return true;
        }

        public static bool Failed(string[] args) { return args.Contains(FailedArgument); }

        private static bool WaitForExit(int id, int milliseconds)
        {
            try { using (var process = Process.GetProcessById(id)) return process.WaitForExit(milliseconds); }
            catch (ArgumentException) { return true; }
        }

        private static bool Acquire(Mutex mutex, int milliseconds)
        {
            try { return mutex.WaitOne(milliseconds); }
            catch (AbandonedMutexException) { return true; }
        }

        private static Process Start(string path, string arguments)
        {
            return Process.Start(new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(path)
            });
        }

        private static string TraySwitch(bool inTray) { return inTray ? " " + UserSettings.TrayArgument : ""; }
        private static string ReadyName(string stage) { return @"Local\QuickTranslate.UpdateReady." + stage; }

        private static bool IsStageName(string name)
        {
            Guid parsed;
            return name.StartsWith(StagePrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.Substring(StagePrefix.Length), "N", out parsed);
        }

        private static bool IsFileName(string value)
        {
            return value.Length > 0 && !value.EndsWith(".", StringComparison.Ordinal) && !value.EndsWith(" ", StringComparison.Ordinal) &&
                value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        private static bool TryDelete(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                DiagnosticLog.Info("update.stage_cleanup", "result=success");
                return true;
            }
            catch (IOException error)
            {
                DiagnosticLog.Info("update.stage_cleanup", "result=failure code=" + ResultCode(error));
                return false;
            }
            catch (UnauthorizedAccessException error)
            {
                DiagnosticLog.Info("update.stage_cleanup", "result=failure code=" + ResultCode(error));
                return false;
            }
        }

        private static void LogPhase(string name, string result, Stopwatch timer, string code)
        {
            string details = "result=" + result + " elapsed_ms=" + timer.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(code)) details += " code=" + code;
            DiagnosticLog.Info(name, details);
        }

        private static string ResultCode(Exception error)
        {
            if (error is OperationCanceledException) return "cancelled";
            if (error is TimeoutException) return "timeout";
            if (error is InvalidDataException) return "invalid_package";
            if (error is UnauthorizedAccessException) return "access_denied";
            if (error is HttpRequestException) return "network_failure";
            if (error is IOException) return "io_failure";
            if (error is System.ComponentModel.Win32Exception) return "process_failure";
            return "unexpected";
        }

        private sealed class InstalledFile
        {
            public readonly string Target;
            public readonly string Backup;

            public InstalledFile(string target, string backup)
            {
                Target = target;
                Backup = backup;
            }
        }
    }
}
