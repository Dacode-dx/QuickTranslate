using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
            Directory.CreateDirectory(stage);
            try
            {
                string zip = Path.Combine(stage, "release.zip");
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    await release.DownloadAsync(zip, progress, timeout.Token).ConfigureAwait(false);
                    progress.Report(null);
                    await Task.Run(() => Extract(zip, stage, release.Number, timeout.Token), timeout.Token)
                        .ConfigureAwait(false);
                }
                cancellation.ThrowIfCancellationRequested();
                File.Delete(zip);
                string helper = Path.Combine(stage, HelperName);
                File.Copy(Executable, helper);
                File.WriteAllText(Path.Combine(stage, "target.txt"), Path.GetFileName(Executable));
                using (var current = Process.GetCurrentProcess())
                using (var process = Start(helper, ApplyArgument + " " + current.Id + TraySwitch(startInTray)))
                {
                    if (process == null) throw new IOException("无法启动更新程序。");
                }
            }
            catch
            {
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
                    if (path == "ocr\\" || path == "dictionary\\") continue;
                    var parts = path.Split('\\');
                    if (parts.Length > 2 || (parts.Length == 2 && parts[0] != "ocr" && parts[0] != "dictionary") ||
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
            using (var installation = new Mutex(false, InstallMutex))
            {
                if (!Acquire(installation, 15000)) return;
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
            bool startInTray = args.Contains(UserSettings.TrayArgument);
            var installed = new System.Collections.Generic.List<InstalledFile>();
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
                    try { ReplaceFiles(parent, stage, targetName, installed); }
                    finally { instance.ReleaseMutex(); }
                }

                if (!Restart(target, stage, startInTray, false))
                    throw new IOException("新版轻译启动失败。");
            }
            catch (Exception error)
            {
                string detail = error.Message;
                try { RestoreFiles(installed); }
                catch (IOException restoreError) { detail += "\n" + restoreError.Message; }
                catch (UnauthorizedAccessException restoreError) { detail += "\n" + restoreError.Message; }
                if (target != null && installed.Count == 0 && Restart(target, stage, startInTray, true)) return;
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
            if (!File.Exists(target)) return false;
            string stageName = Path.GetFileName(stage);
            try
            {
                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(stageName)))
                using (var current = Process.GetCurrentProcess())
                using (var child = Start(target, FinishArgument + " " + stageName + " " + current.Id +
                    TraySwitch(startInTray) + (failed ? " " + FailedArgument : "")))
                {
                    if (child == null) return false;
                    for (int attempt = 0; attempt < 60; attempt++)
                    {
                        if (ready.WaitOne(250)) return true;
                        if (child.HasExited) return false;
                    }
                    try { child.Kill(); }
                    catch (InvalidOperationException) { if (!child.HasExited) throw; }
                    child.WaitForExit(5000);
                    return false;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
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
            catch (WaitHandleCannotBeOpenedException) { return false; }

            Task.Run(() =>
            {
                if (!WaitForExit(helperId, 20000)) return;
                if (File.Exists(Path.Combine(stage, HelperName)) && File.Exists(Path.Combine(stage, "target.txt")) &&
                    (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0)
                    TryDelete(stage);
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

        private static void TryDelete(string path)
        {
            try { Directory.Delete(path, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
