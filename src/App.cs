using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("轻译")]
[assembly: AssemblyDescription("Windows 桌面文字与图片翻译")]
[assembly: AssemblyVersion("1.6.24.0")]
[assembly: AssemblyFileVersion("1.6.24.0")]

namespace QuickTranslate
{
    internal sealed class App
    {
        private static readonly Language[] ChineseLanguages = Language.All.Where(language => language.IsChinese).ToArray();
        private static readonly Language[] EnglishLanguage = { Language.English };
        private static readonly Language[] ChineseEnglishLanguages = EnglishLanguage.Concat(ChineseLanguages).ToArray();

        private readonly Window window;
        private readonly TextBox input;
        private readonly TextBox output;
        private readonly ComboBox from;
        private readonly ComboBox to;
        private readonly Button translateButton;
        private readonly ChannelSettings channelSettings = new ChannelSettings();
        private readonly UserSettings settings = new UserSettings();
        private readonly TextBlock status;
        private readonly Forms.NotifyIcon trayIcon;
        private readonly ObservableCollection<Language> languages = new ObservableCollection<Language>(Language.All);
        private GlobalShortcuts shortcuts;
        private CancellationTokenSource currentWork;
        private CancellationTokenSource startupUpdateCheck;
        private ReleaseUpdate pendingStartupUpdate;
        private BitmapSource recognitionImage;
        private bool settingInput;
        private bool switching;
        private bool capturing;
        private int modalDepth;
        private bool recognizing;
        private bool detectingClipboard;
        private bool closed;
        private bool manualSource;
        private bool manualTarget;

        private TranslationService ActiveService
        {
            get { return TranslationService.All.First(service => service.Channel == settings.SelectedChannel); }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            bool updateHelper = args.FirstOrDefault() == UpdateInstaller.ApplyArgument;
            bool startInTray = args.Contains(UserSettings.TrayArgument);
            string exitDetails = "reason=returned";
            DiagnosticLog.Info("process.start", "version=" + ReleaseUpdate.CurrentVersion +
                " mode=" + (updateHelper ? "update-helper" : startInTray ? "tray" : "window"));
            AppDomain.CurrentDomain.UnhandledException += (sender, argsForError) =>
                DiagnosticLog.Error("process.unhandled", argsForError.ExceptionObject as Exception);
            try
            {
                if (updateHelper)
                {
                    exitDetails = "reason=update-helper";
                    UpdateInstaller.Apply(args);
                    return;
                }
                if (!UpdateInstaller.WaitForInstallation(args))
                {
                    exitDetails = "reason=update-lock-timeout";
                    return;
                }
                bool firstInstance;
                using (var showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\QuickTranslate.ShowWindow"))
                using (var instance = new Mutex(true, UpdateInstaller.InstanceMutex, out firstInstance))
                {
                    if (!firstInstance)
                    {
                        exitDetails = "reason=instance-already-running";
                        if (!startInTray) showWindow.Set();
                        return;
                    }

                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    application.DispatcherUnhandledException += (sender, error) =>
                        DiagnosticLog.Error("app.dispatcher_exception", error.Exception);
                    using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                    {
                        var app = new App((Window)XamlReader.Load(xaml));
                        application.MainWindow = app.window;
                        application.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
                        {
                            if (app.closed) return;
                            if (UpdateInstaller.Complete(args))
                            {
                                bool failed = UpdateInstaller.Failed(args);
                                DiagnosticLog.Info("update.restarted", "rollback=" + failed);
                                if (failed)
                                    MessageBox.Show("更新失败，已恢复原版本。", "轻译更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                            }
                            else if (app.settings.CheckUpdatesOnStartup)
                            {
                                await app.CheckForUpdatesAtStartupAsync();
                            }
                        }));
                        var visibilityWait = ThreadPool.RegisterWaitForSingleObject(showWindow, (state, timedOut) =>
                        {
                            application.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!app.closed) app.Reveal();
                            }));
                        }, null, Timeout.Infinite, false);
                        try
                        {
                            int code = app.Run(application, startInTray);
                            exitDetails = "reason=dispatcher-ended code=" + code;
                        }
                        finally
                        {
                            visibilityWait.Unregister(null);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                exitDetails = "reason=exception";
                DiagnosticLog.Error("process.failed", error);
                MessageBox.Show(error.GetBaseException().Message, "轻译启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { DiagnosticLog.Info("process.exit", exitDetails); }
        }

        private int Run(Application application, bool startInTray)
        {
            var heartbeat = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(2) };
            heartbeat.Tick += (sender, args) => DiagnosticLog.Info("app.heartbeat",
                "window=" + window.IsVisible + " tray=" + trayIcon.Visible);
            application.SessionEnding += (sender, args) =>
                DiagnosticLog.Info("app.session_ending", "reason=" + args.ReasonSessionEnding);

            bool observingPower = false;
            bool observingSession = false;
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                observingPower = true;
                SystemEvents.SessionSwitch += OnSessionSwitch;
                observingSession = true;
            }
            catch (Exception error) { DiagnosticLog.Error("system.events_unavailable", error); }

            heartbeat.Start();
            try
            {
                if (!startInTray) return application.Run(window);
                new WindowInteropHelper(window).EnsureHandle();
                trayIcon.Visible = true;
                DiagnosticLog.Info("tray.ready");
                return application.Run();
            }
            finally
            {
                heartbeat.Stop();
                try
                {
                    if (observingPower) SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                    if (observingSession) SystemEvents.SessionSwitch -= OnSessionSwitch;
                }
                catch (Exception error) { DiagnosticLog.Error("system.events_cleanup_failed", error); }
            }
        }

        private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
        {
            if (args.Mode == PowerModes.Suspend || args.Mode == PowerModes.Resume)
                DiagnosticLog.Info("system.power", "mode=" + args.Mode);
        }

        private static void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
        {
            DiagnosticLog.Info("system.session", "reason=" + args.Reason);
        }

        private App(Window shell)
        {
            window = shell;
            WindowTheme.Attach(window);
            input = Find<TextBox>("InputText");
            output = Find<TextBox>("OutputText");
            from = Find<ComboBox>("FromLanguage");
            to = Find<ComboBox>("ToLanguage");
            translateButton = Find<Button>("TranslateButton");
            status = Find<TextBlock>("StatusText");
            var trayMenu = new Forms.ContextMenuStrip();
            trayMenu.Items.Add("打开轻译", null, (sender, args) => Reveal());
            trayMenu.Items.Add("设置", null, async (sender, args) =>
            {
                Reveal();
                await EditSettingsAsync();
            });
            trayMenu.Items.Add("退出轻译", null, (sender, args) =>
            {
                DiagnosticLog.Info("tray.exit");
                window.Close();
            });
            var icon = System.Drawing.Icon.ExtractAssociatedIcon(Forms.Application.ExecutablePath);
            using (Stream iconData = Assembly.GetExecutingAssembly().GetManifestResourceStream("QuickTranslate.ico"))
            {
                var frames = new IconBitmapDecoder(iconData, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames;
                window.Icon = frames.First(frame => frame.PixelWidth >= 48);
            }
            Find<Image>("BrandIcon").Source = window.Icon;
            trayIcon = new Forms.NotifyIcon
            {
                Text = "轻译",
                Icon = icon ?? System.Drawing.SystemIcons.Application,
                ContextMenuStrip = trayMenu
            };
            trayIcon.MouseClick += (sender, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left) Reveal();
            };
            window.Closed += (sender, args) =>
            {
                DiagnosticLog.Info("window.closed");
                trayIcon.Dispose();
                trayMenu.Dispose();
                if (icon != null) icon.Dispose();
            };

            ApplyLanguageMode();
            UpdateChannelStatus();
            Find<Button>("SettingsButton").Click += async (sender, args) => await EditSettingsAsync();
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 0,
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(0),
                ResizeBorderThickness = new Thickness(5)
            });

            Find<Grid>("TitleBar").MouseLeftButtonDown += (sender, args) =>
            {
                if (args.ClickCount == 2) ToggleMaximize();
                else window.DragMove();
            };
            Find<Button>("CloseButton").Click += (sender, args) => HideToTray("titlebar");
            window.Deactivated += (sender, args) => HideIfInactive();
            window.Activated += (sender, args) => UpdateAnimationLayer();
            Find<Button>("SwapButton").Click += (sender, args) => SwitchLanguages();
            Find<Button>("ClearButton").Click += (sender, args) =>
            {
                CancelWork();
                SetRecognitionImage(null);
                input.Clear();
                output.Clear();
                input.Focus();
                SetStatus("就绪");
            };
            translateButton.Click += async (sender, args) => await TranslateOrCancelAsync();
            Find<Button>("CopyButton").Click += (sender, args) => CopyResult();
            input.TextChanged += (sender, args) =>
            {
                Find<TextBlock>("CountText").Text = input.Text.Length + " 字符";
                if (settingInput) return;

                recognitionImage = null;
                bool replacedAllText = args.Changes.Sum(change => change.AddedLength) == input.Text.Length &&
                    args.Changes.Any(change => change.RemovedLength > 0);
                if (input.Text.Length == 0 || replacedAllText) ResetManualLanguages();
                InvalidateTranslation();
            };
            output.TextChanged += (sender, args) => UpdateControls();
            from.SelectionChanged += async (sender, args) =>
            {
                var source = (Language)from.SelectedItem;
                if (switching || source == null) return;
                manualSource = true;
                if (settings.ChineseEnglishOnly) SetLanguages(source, (Language)to.SelectedItem);
                if (recognitionImage == null) InvalidateTranslation();
                else await RecognizeAsync(recognitionImage, source);
            };
            to.SelectionChanged += (sender, args) =>
            {
                if (switching) return;
                manualTarget = true;
                // Keep OCR running so it can use the newly selected destination.
                if (recognizing) return;
                InvalidateTranslation();
            };
            window.SourceInitialized += (sender, args) => RegisterShortcuts();
            window.Loaded += (sender, args) => input.Focus();
            window.PreviewKeyDown += HandleKey;
            window.KeyDown += (sender, args) =>
            {
                if (!settings.HideOnEscape || args.Key != Key.Escape || args.IsRepeat ||
                    Keyboard.Modifiers != ModifierKeys.None) return;
                args.Handled = true;
                HideToTray("escape");
            };
            window.AllowDrop = true;
            window.PreviewDragOver += HandleDrag;
            window.PreviewDrop += HandleDrop;
            UpdateControls();
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        private void ToggleMaximize()
        {
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void RegisterShortcuts()
        {
            shortcuts = new GlobalShortcuts(settings.Clipboard, settings.Capture, capture =>
            {
                window.Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (capturing || closed || shortcuts.Paused) return;
                    if (capture) await CaptureAsync();
                    else await TranslateClipboardAsync();
                }));
            });
            DiagnosticLog.Info("shortcuts.registered", "success=" + shortcuts.IsInstalled);

            window.Closed += (sender, args) =>
            {
                closed = true;
                CancelWork();
                CancelStartupUpdate();
                shortcuts.Dispose();
            };
        }

        private async Task EditSettingsAsync()
        {
            Channel previousChannel = settings.SelectedChannel;
            bool previousLanguageMode = settings.ChineseEnglishOnly;
            SettingsWindow dialog;
            shortcuts.Paused = true;
            try
            {
                dialog = new SettingsWindow(window, settings, channelSettings, shortcuts.IsInstalled, OfferUpdate, CancelStartupUpdate);
                if (ShowModal(() => dialog.ShowDialog()) == true)
                {
                    shortcuts.Clipboard = settings.Clipboard;
                    shortcuts.Capture = settings.Capture;
                }
            }
            catch (Exception error)
            {
                if (!ChannelSettings.IsSettingsError(error)) throw;
                SetStatus("无法读取设置，请检查当前 Windows 用户的权限。", true);
                return;
            }
            finally
            {
                shortcuts.Paused = false;
            }

            if (dialog.CredentialsChanged) Translation.ClearCache();
            UpdateChannelStatus();
            if (settings.ChineseEnglishOnly != previousLanguageMode)
            {
                ApplyLanguageMode();
                if (recognitionImage != null) await RecognizeAsync(recognitionImage);
                else InvalidateTranslation();
                return;
            }
            if ((settings.SelectedChannel != previousChannel || dialog.ActiveCredentialsChanged) &&
                !recognizing && !detectingClipboard && !string.IsNullOrWhiteSpace(input.Text))
            {
                await TranslateAsync();
            }
        }

        private async Task CheckForUpdatesAtStartupAsync()
        {
            using (var check = new CancellationTokenSource())
            {
                startupUpdateCheck = check;
                try
                {
                    var release = await ReleaseUpdate.CheckAsync(check.Token);
                    if (!check.IsCancellationRequested) pendingStartupUpdate = release;
                }
                catch (Exception error)
                {
                    if (!UpdateWindow.IsUpdateError(error)) throw;
                    if (!check.IsCancellationRequested) DiagnosticLog.Error("update.check_failed", error);
                }
                finally { startupUpdateCheck = null; }
            }
            TryShowStartupUpdate();
        }

        private void CancelStartupUpdate()
        {
            pendingStartupUpdate = null;
            if (startupUpdateCheck != null) startupUpdateCheck.Cancel();
        }

        private void TryShowStartupUpdate()
        {
            if (pendingStartupUpdate == null || closed || capturing || modalDepth != 0) return;
            var release = pendingStartupUpdate;
            pendingStartupUpdate = null;
            OfferUpdate(window.IsVisible && window.WindowState != WindowState.Minimized ? window : null, release);
        }

        private void OfferUpdate(Window owner, ReleaseUpdate release)
        {
            bool wasPaused = shortcuts.Paused;
            shortcuts.Paused = true;
            try
            {
                var update = new UpdateWindow(owner, window, release, !window.IsVisible);
                if (ShowModal(update.ShowDialog) == true)
                {
                    DiagnosticLog.Info("update.shutdown", "version=" + release.Version);
                    Application.Current.Shutdown();
                }
            }
            finally { shortcuts.Paused = wasPaused; }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr windowHandle, int command);

        private void HideToTray(string reason)
        {
            trayIcon.Visible = true;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero && window.IsVisible)
            {
                // Give window animation hooks the live WPF surface before changing its visibility.
                const int swHide = 0;
                ShowWindow(handle, swHide);
            }
            window.Hide();
            DiagnosticLog.Info("window.hidden", "reason=" + reason + " tray=" + trayIcon.Visible);
        }

        private void UpdateAnimationLayer()
        {
            // Keep the window visible through focus loss until Windhawk presents its first frame.
            window.Topmost = modalDepth == 0 && settings.HideOnDeactivate && settings.AnimateOnDeactivate;
        }

        private void HideIfInactive()
        {
            if (!settings.HideOnDeactivate || capturing || modalDepth != 0) return;

            // Let WPF complete the focus transition before hiding the window.
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (settings.HideOnDeactivate && !capturing && modalDepth == 0 && !closed &&
                    window.IsVisible && !window.IsActive && window.WindowState != WindowState.Minimized)
                {
                    if (window.Topmost && settings.AnimateOnDeactivate)
                    {
                        HideToTray("focus-loss-animated");
                    }
                    else
                    {
                        trayIcon.Visible = true;
                        Desktop.HideWindowWithoutActivation(new WindowInteropHelper(window).Handle);
                        window.Hide();
                        DiagnosticLog.Info("window.hidden", "reason=focus-loss tray=" + trayIcon.Visible);
                    }
                }
            }));
        }

        private bool? ShowModal(Func<bool?> show)
        {
            modalDepth++;
            UpdateAnimationLayer();
            try
            {
                return show();
            }
            finally
            {
                modalDepth--;
                if (window.IsActive) UpdateAnimationLayer();
                HideIfInactive();
                TryShowStartupUpdate();
            }
        }

        private void Reveal()
        {
            bool wasHidden = !window.IsVisible;
            UpdateAnimationLayer();
            trayIcon.Visible = false;
            window.Show();
            if (window.WindowState == WindowState.Minimized)
            {
                SystemCommands.RestoreWindow(window);
            }
            window.Activate();
            if (wasHidden) DiagnosticLog.Info("window.shown");
        }

        private async Task TranslateClipboardAsync()
        {
            var work = BeginWork();
            detectingClipboard = true;
            Reveal();
            try
            {
                SetStatus("正在读取剪贴板…");
                var clipboard = await Desktop.ReadClipboardAsync(work.Token);
                if (work.IsCancellationRequested) return;
                if (clipboard.Image != null)
                {
                    await RecognizeAsync(clipboard.Image);
                    return;
                }
                if (clipboard.Text == null)
                {
                    SetStatus("剪贴板没有可用的文字或图片。");
                    input.Focus();
                    return;
                }
                SetRecognitionImage(null);
                SetInput(clipboard.Text);
                output.Clear();
                SetStatus("正在识别语言…");
                var detected = await DetectSourceAsync(clipboard.Text, work.Token);
                if (detected == null)
                {
                    ReportUndetectedLanguage();
                    return;
                }

                ResetManualLanguages();
                SetDetectedLanguages(detected);
                await TranslateAsync(false);
            }
            catch (OperationCanceledException)
            {
                // A newer action canceled the clipboard read.
            }
            catch (ExternalException)
            {
                if (!work.IsCancellationRequested) SetStatus("无法读取剪贴板，请再按一次剪贴板翻译快捷键。", true);
            }
            catch (Exception)
            {
                if (!work.IsCancellationRequested) SetStatus("无法确定原文语言。请选择语言后翻译。", true);
            }
            finally
            {
                FinishWork(work);
            }
        }

        private async void HandleKey(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.O)
            {
                e.Handled = true;
                await ChooseImageAsync();
                return;
            }
            if (e.Key == Key.Enter && !(e.OriginalSource is ComboBoxItem))
            {
                e.Handled = true;
                if (!e.IsRepeat) await TranslateOrCancelAsync();
                return;
            }
            if (e.Key == Key.V && input.IsKeyboardFocusWithin)
            {
                BitmapSource image;
                try
                {
                    if (Clipboard.ContainsText() || !Clipboard.ContainsImage()) return;
                    image = Clipboard.GetImage();
                }
                catch (ExternalException)
                {
                    SetStatus("剪贴板暂时被占用，请再试一次。", true);
                    return;
                }
                if (image == null) return;
                e.Handled = true;
                await RecognizeAsync(image);
            }
        }

        private async Task CaptureAsync()
        {
            if (capturing) return;
            capturing = true;
            bool wasVisible = window.IsVisible && window.WindowState != WindowState.Minimized;
            BitmapSource crop = null;
            try
            {
                if (wasVisible) window.Hide();
                await Task.Delay(140);
                if (!closed) crop = Desktop.Capture();
            }
            catch (Exception error)
            {
                if (closed) return;
                DiagnosticLog.Error("capture.failed", error);
                Reveal();
                SetStatus("无法截取屏幕，请尝试打开已保存的图片。", true);
            }
            finally
            {
                capturing = false;
                if (!closed && wasVisible && !window.IsVisible) Reveal();
                TryShowStartupUpdate();
            }
            if (crop == null || closed) return;
            Reveal();
            await RecognizeAsync(crop);
        }

        private async Task ChooseImageAsync()
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择要翻译的图片",
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|所有文件|*.*"
            };
            if (ShowModal(() => dialog.ShowDialog(window)) == true) await ImportImageAsync(dialog.FileName);
        }

        private void HandleDrag(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private async void HandleDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0) await ImportImageAsync(files[0]);
        }

        private async Task ImportImageAsync(string path)
        {
            var work = BeginWork();
            try
            {
                SetStatus("正在打开图片…");
                BitmapSource image = await Task.Run(() => ImageRecognition.OpenImage(path), work.Token);
                if (!work.IsCancellationRequested) await RecognizeAsync(image);
            }
            catch (Exception)
            {
                if (!work.IsCancellationRequested) SetStatus("无法打开图片，请检查格式或尝试 PNG、JPG。", true);
            }
            finally
            {
                FinishWork(work);
            }
        }

        private async Task RecognizeAsync(BitmapSource image, Language source = null)
        {
            var work = BeginWork();
            recognizing = true;
            if (source == null) ResetManualLanguages();
            SetRecognitionImage(image);
            SetInput("");
            output.Clear();
            SetStatus("正在识别图片…");
            try
            {
                if (!image.IsFrozen) image.Freeze();
                var token = work.Token;
                ImageRecognition.Result recognition = await Task.Run(
                    () => ImageRecognition.ReadAsync(image, source, token), token);
                if (work.IsCancellationRequested) return;
                string text = recognition.Text;
                if (string.IsNullOrWhiteSpace(text))
                {
                    SetStatus("未识别到文字，请确认原文语言或重新框选。", true);
                    return;
                }
                SetInput(text);
                if (recognition.Confidence.HasValue &&
                    recognition.Confidence.Value < ImageRecognition.MinimumAutomaticTranslationConfidence)
                {
                    SetStatus("识别置信度较低，已暂停自动翻译。请检查原文后再翻译。", true);
                    return;
                }
                if (source == null)
                {
                    var detected = await DetectSourceAsync(text, work.Token);
                    if (detected == null && settings.ChineseEnglishOnly)
                    {
                        ReportUndetectedLanguage();
                        return;
                    }
                    SetDetectedLanguages(detected ?? Language.English);
                }
                else
                {
                    SetDetectedLanguages(source);
                }
                await TranslateAsync(false);
            }
            catch (OperationCanceledException)
            {
                // A newer action canceled image recognition.
            }
            catch (InvalidOperationException error)
            {
                if (!work.IsCancellationRequested) SetStatus(error.Message, true);
            }
            catch (Exception)
            {
                if (!work.IsCancellationRequested) SetStatus("图片识别失败，请尝试更清晰的图片。", true);
            }
            finally
            {
                FinishWork(work);
            }
        }

        private async Task<Language> DetectSourceAsync(string text, CancellationToken token)
        {
            bool chineseEnglishOnly = settings.ChineseEnglishOnly;
            string code = await Task.Run(() => chineseEnglishOnly
                ? LanguageDetection.DetectChineseEnglish(text) : LanguageDetection.Detect(text), token);
            token.ThrowIfCancellationRequested();
            return Language.FromDetectedCode(code);
        }

        private void ApplyLanguageMode()
        {
            ResetManualLanguages();
            SetLanguages((Language)from.SelectedItem, (Language)to.SelectedItem);
        }

        private void ReportUndetectedLanguage()
        {
            SetStatus(settings.ChineseEnglishOnly
                ? "仅中英模式下未识别到可翻译的中文或英文。"
                : "无法确定原文语言。请选择语言后翻译。", true);
        }

        private void ResetManualLanguages()
        {
            manualSource = false;
            manualTarget = false;
        }

        private void SetDetectedLanguages(Language detected)
        {
            var source = languages.FirstOrDefault(language =>
                string.Equals(language.Code, detected.Code, StringComparison.OrdinalIgnoreCase));
            if (source == null)
            {
                source = detected;
                languages.Add(source);
            }

            var target = manualTarget ? (Language)to.SelectedItem :
                source.IsChinese ? Language.English : Language.SimplifiedChinese;
            SetLanguages(source, target);
        }

        private Task TranslateOrCancelAsync()
        {
            if (currentWork == null) return TranslateAsync();
            CancelWork();
            UpdateControls();
            SetStatus("已取消。");
            return Task.CompletedTask;
        }

        private async Task TranslateAsync(bool detectTextLanguage = true)
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            var work = BeginWork();
            string original = input.Text;
            bool skipBlankLines = settings.SkipBlankLines;
            var service = ActiveService;
            output.Clear();
            try
            {
                if (detectTextLanguage && !manualSource && (recognitionImage == null || settings.ChineseEnglishOnly))
                {
                    SetStatus("正在识别语言…");
                    var detected = await DetectSourceAsync(original, work.Token);
                    if (detected == null && settings.ChineseEnglishOnly)
                    {
                        ReportUndetectedLanguage();
                        return;
                    }
                    if (detected != null) SetDetectedLanguages(detected);
                }

                var source = (Language)from.SelectedItem;
                var target = (Language)to.SelectedItem;
                SetStatus(service.Name + " · 正在翻译…");
                string result = await Translation.TranslateAsync(original, source, target,
                    service, channelSettings.Get(service), skipBlankLines, work.Token);
                if (work.IsCancellationRequested) return;
                output.Text = result;
                SetStatus(source == target ? "原文和译文语言相同。" : "翻译完成 · " + service.Name);
            }
            catch (OperationCanceledException)
            {
                if (!work.IsCancellationRequested) SetStatus("翻译请求超时，请再试一次。", true);
            }
            catch (HttpRequestException)
            {
                if (!work.IsCancellationRequested) SetStatus("无法连接" + service.Name + "，请检查网络后重试。", true);
            }
            catch (InvalidOperationException error)
            {
                if (!work.IsCancellationRequested) SetStatus(error.Message, true);
            }
            catch (Exception)
            {
                if (!work.IsCancellationRequested) SetStatus("翻译服务返回异常，请稍后再试。", true);
            }
            finally
            {
                FinishWork(work);
            }
        }

        private void UpdateChannelStatus()
        {
            var service = ActiveService;
            bool configured = service.SecretLabel == null || channelSettings.Get(service) != null;
            Find<TextBlock>("ChannelStatus").Text = service.Name + (configured ? " · 在线翻译" : " · 待配置 API");
        }

        private void SwitchLanguages()
        {
            string translated = output.Text;
            manualSource = true;
            manualTarget = true;
            SetLanguages((Language)to.SelectedItem, (Language)from.SelectedItem);
            SetRecognitionImage(null);
            if (translated.Length > 0) SetInput(translated);
            InvalidateTranslation();
        }

        private void SetLanguages(Language source, Language target)
        {
            switching = true;
            if (settings.ChineseEnglishOnly)
            {
                if (source == null || !ChineseEnglishLanguages.Contains(source)) source = Language.English;
                var targets = source.IsChinese ? EnglishLanguage : ChineseLanguages;
                if (!targets.Contains(target)) target = targets[0];
                from.ItemsSource = ChineseEnglishLanguages;
                to.ItemsSource = targets;
            }
            else
            {
                from.ItemsSource = languages;
                to.ItemsSource = languages;
                if (source == null) source = Language.English;
                if (target == null) target = Language.SimplifiedChinese;
            }
            from.SelectedItem = source;
            to.SelectedItem = target;
            switching = false;
        }

        private void CopyResult()
        {
            if (output.Text.Length == 0) return;
            try
            {
                Clipboard.SetText(output.Text);
                SetStatus("已复制译文");
            }
            catch (ExternalException)
            {
                SetStatus("剪贴板暂时被占用，请再试一次。", true);
            }
        }

        private CancellationTokenSource BeginWork()
        {
            CancelWork();
            currentWork = new CancellationTokenSource();
            UpdateControls();
            return currentWork;
        }

        private void CancelWork()
        {
            var work = currentWork;
            currentWork = null;
            recognizing = false;
            detectingClipboard = false;
            if (work != null) work.Cancel();
        }

        private void FinishWork(CancellationTokenSource work)
        {
            if (currentWork == work)
            {
                currentWork = null;
                recognizing = false;
                detectingClipboard = false;
                UpdateControls();
            }
            work.Dispose();
        }

        private void InvalidateTranslation()
        {
            CancelWork();
            output.Clear();
            UpdateControls();
            SetStatus("就绪");
        }

        private void SetInput(string text)
        {
            settingInput = true;
            input.Text = text;
            settingInput = false;
            UpdateControls();
        }

        private void SetRecognitionImage(BitmapSource image)
        {
            recognitionImage = image;
            UpdateControls();
        }

        private void UpdateControls()
        {
            bool busy = currentWork != null;
            string action = busy ? "取消" : "翻译";
            if (!Equals(translateButton.Content, action))
            {
                translateButton.Content = action;
                translateButton.ToolTip = (busy ? "取消当前任务" : "翻译") + " (Ctrl+Enter)";
                AutomationProperties.SetName(translateButton, busy ? "取消当前任务" : "翻译");
            }
            translateButton.IsEnabled = busy || !string.IsNullOrWhiteSpace(input.Text);
            Find<Button>("ClearButton").IsEnabled = input.Text.Length > 0 || recognitionImage != null;
            Find<Button>("CopyButton").IsEnabled = !busy && output.Text.Length > 0;
        }

        private void SetStatus(string message, bool isError = false)
        {
            status.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Error" : "Muted");
            status.Text = message;
        }
    }
}
