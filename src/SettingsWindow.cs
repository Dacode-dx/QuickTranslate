using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace QuickTranslate
{
    internal sealed class SettingsWindow : Window
    {
        private readonly CheckBox startup;
        private readonly CheckBox hideOnDeactivate;
        private readonly ShortcutEditor clipboardEditor;
        private readonly ShortcutEditor captureEditor;
        private readonly TextBlock feedback;
        private readonly Button save;
        private readonly bool shortcutsAvailable;
        private ShortcutEditor recording;

        public bool CredentialsChanged { get; private set; }
        public bool ActiveCredentialsChanged { get; private set; }

        public SettingsWindow(Window owner, UserSettings settings, ChannelSettings channelSettings, bool shortcutsAvailable,
            Action<Window, ReleaseUpdate> offerUpdate, Action cancelStartupUpdate)
        {
            Owner = owner;
            Title = "轻译设置";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.Height;
            MaxHeight = SystemParameters.WorkArea.Height;
            Width = 430;
            FontFamily = owner.FontFamily;
            FontSize = 13;
            Background = owner.Background;
            Foreground = owner.Foreground;
            this.shortcutsAvailable = shortcutsAvailable;

            var layout = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
            Content = new ScrollViewer { Content = layout, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            var channelRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
            layout.Children.Add(channelRow);
            var channelLabel = new TextBlock { Text = "翻译渠道", Width = 110, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(channelLabel, Dock.Left);
            channelRow.Children.Add(channelLabel);
            var configure = AddButton(channelRow, owner, "渠道设置", "Action", Dock.Right);
            configure.Height = 30;
            configure.Margin = new Thickness(8, 0, 0, 0);
            var channelChoice = new ComboBox
            {
                ItemsSource = TranslationService.All, DisplayMemberPath = "Name",
                SelectedItem = TranslationService.All.First(service => service.Channel == settings.SelectedChannel),
                Height = 30, Style = (Style)owner.FindResource("Choice")
            };
            AutomationProperties.SetName(channelChoice, "翻译渠道");
            channelRow.Children.Add(channelChoice);
            Action updateChannelButton = () =>
            {
                var service = (TranslationService)channelChoice.SelectedItem;
                configure.IsEnabled = service.SecretLabel != null;
                configure.ToolTip = channelSettings.Get(service) == null
                    ? "填写" + service.Name + "的 API 凭据" : "修改" + service.Name + "的 API 凭据";
            };
            channelChoice.SelectionChanged += (sender, args) => updateChannelButton();
            updateChannelButton();
            configure.Click += (sender, args) =>
            {
                var service = (TranslationService)channelChoice.SelectedItem;
                if (new ChannelSettingsWindow(this, service, channelSettings).ShowDialog() != true) return;
                CredentialsChanged = true;
                ActiveCredentialsChanged |= service.Channel == settings.SelectedChannel;
                updateChannelButton();
            };
            startup = new CheckBox { Content = "开机自启动", IsChecked = settings.IsStartupEnabled() };
            layout.Children.Add(startup);
            var muted = (Brush)owner.FindResource("Muted");
            layout.Children.Add(new TextBlock
            {
                Text = "登录 Windows 后自动进入系统托盘。", Foreground = muted, Margin = new Thickness(20, 4, 0, 11)
            });
            var updateRow = new DockPanel();
            layout.Children.Add(updateRow);
            var checkNow = AddButton(updateRow, owner, "检查更新", "Action", Dock.Right);
            checkNow.Height = 30;
            var checkOnStartup = new CheckBox
            {
                Content = "启动时检查更新", IsChecked = settings.CheckUpdatesOnStartup,
                VerticalAlignment = VerticalAlignment.Center
            };
            updateRow.Children.Add(checkOnStartup);
            string version = "当前版本 " + ReleaseUpdate.CurrentVersion;
            var updateStatus = new TextBlock
            {
                Text = version, Foreground = muted, Margin = new Thickness(20, 4, 0, 11), TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetLiveSetting(updateStatus, AutomationLiveSetting.Polite);
            layout.Children.Add(updateStatus);
            var logRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            layout.Children.Add(logRow);
            var logLabel = new TextBlock
            {
                Text = "诊断日志", Width = 110, VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(logLabel, Dock.Left);
            logRow.Children.Add(logLabel);
            var openLogs = AddButton(logRow, owner, "打开日志文件夹", "Action", Dock.Right);
            openLogs.Height = 30;
            openLogs.Click += (sender, args) =>
            {
                try
                {
                    string localData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                    if (string.IsNullOrEmpty(localData))
                        localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrEmpty(localData) || !Path.IsPathRooted(localData))
                    {
                        updateStatus.Foreground = (Brush)owner.FindResource("Error");
                        updateStatus.Text = "无法确定日志文件夹位置。";
                        return;
                    }
                    string logDirectory = Path.Combine(localData, "QuickTranslate", "logs");
                    Directory.CreateDirectory(logDirectory);
                    using (Process.Start(new ProcessStartInfo
                    {
                        FileName = logDirectory,
                        UseShellExecute = true,
                        Verb = "open"
                    })) { }
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is UnauthorizedAccessException) &&
                        !(error is InvalidOperationException) && !(error is System.ComponentModel.Win32Exception) &&
                        !(error is ArgumentException) && !(error is NotSupportedException) &&
                        !(error is System.Security.SecurityException))
                        throw;
                    updateStatus.Foreground = (Brush)owner.FindResource("Error");
                    updateStatus.Text = "无法打开日志文件夹，请检查当前 Windows 用户的权限。";
                }
            };
            var updateLifetime = new CancellationTokenSource();
            Closed += (sender, args) => { updateLifetime.Cancel(); updateLifetime.Dispose(); };
            checkNow.Click += async (sender, args) =>
            {
                var token = updateLifetime.Token;
                cancelStartupUpdate();
                checkNow.IsEnabled = false;
                updateStatus.Foreground = muted;
                updateStatus.Text = "正在检查更新…";
                try
                {
                    var release = await ReleaseUpdate.CheckAsync(token);
                    if (token.IsCancellationRequested) return;
                    updateStatus.Text = release == null ? version + "，没有可用更新" : "发现新版本 " + release.Version;
                    if (release != null) offerUpdate(this, release);
                }
                catch (Exception error)
                {
                    if (!UpdateWindow.IsUpdateError(error)) throw;
                    if (token.IsCancellationRequested) return;
                    updateStatus.Foreground = (Brush)owner.FindResource("Error");
                    updateStatus.Text = error is InvalidDataException
                        ? error.Message
                        : "检查更新失败，请稍后重试或检查 GitHub 连接。";
                }
                finally { if (!token.IsCancellationRequested) checkNow.IsEnabled = true; }
            };
            hideOnDeactivate = new CheckBox
            {
                Content = "失去焦点时自动隐藏主窗口",
                IsChecked = settings.HideOnDeactivate
            };
            layout.Children.Add(hideOnDeactivate);
            layout.Children.Add(new TextBlock
            {
                Text = "切换到其他应用时收起到系统托盘。", Foreground = muted, Margin = new Thickness(20, 4, 0, 6)
            });
            var animateOnDeactivate = new CheckBox
            {
                Content = "失焦时播放 Windhawk 关闭动画",
                IsChecked = settings.AnimateOnDeactivate,
                IsEnabled = hideOnDeactivate.IsChecked == true,
                Margin = new Thickness(20, 0, 0, 0)
            };
            hideOnDeactivate.Checked += (sender, args) => animateOnDeactivate.IsEnabled = true;
            hideOnDeactivate.Unchecked += (sender, args) => animateOnDeactivate.IsEnabled = false;
            layout.Children.Add(animateOnDeactivate);
            layout.Children.Add(new TextBlock
            {
                Text = "开启后，主窗口会保持在普通窗口上方。",
                Foreground = muted, Margin = new Thickness(40, 4, 0, 11)
            });
            var hideOnEscape = new CheckBox
            {
                Content = "按 Esc 隐藏主窗口",
                IsChecked = settings.HideOnEscape,
                Margin = new Thickness(0, 0, 0, 11)
            };
            layout.Children.Add(hideOnEscape);
            var skipBlankLines = new CheckBox
            {
                Content = "翻译时跳过空行",
                IsChecked = settings.SkipBlankLines
            };
            layout.Children.Add(skipBlankLines);
            layout.Children.Add(new TextBlock
            {
                Text = "合并空行两侧的文字请求，译文保留原有空行。",
                Foreground = muted, Margin = new Thickness(20, 4, 0, 11)
            });
            var chineseEnglishOnly = new CheckBox
            {
                Content = "仅中英翻译与识字",
                IsChecked = settings.ChineseEnglishOnly,
                Margin = new Thickness(0, 0, 11, 11)
            };
            layout.Children.Add(chineseEnglishOnly);
            layout.Children.Add(new TextBlock
            {
                Text = "快捷键", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 8)
            });
            clipboardEditor = AddShortcutEditor(layout, "剪贴板翻译", settings.Clipboard);
            captureEditor = AddShortcutEditor(layout, "截图翻译", settings.Capture);
            feedback = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, MinHeight = 36, Margin = new Thickness(0, 2, 0, 0)
            };
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            layout.Children.Add(feedback);

            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) };
            layout.Children.Add(row);
            var reset = AddButton(row, owner, "恢复默认快捷键", "Action", Dock.Left);
            reset.Click += (sender, args) =>
            {
                StopRecording();
                clipboardEditor.SetShortcut(Shortcut.DefaultClipboard);
                captureEditor.SetShortcut(Shortcut.DefaultCapture);
                UpdateShortcutFeedback();
            };
            save = AddButton(row, owner, "保存", "Primary", Dock.Right);
            save.IsDefault = true;
            UpdateShortcutFeedback();
            Deactivated += (sender, args) => StopRecording();
            var cancel = AddButton(row, owner, "取消", "Action", Dock.Right);
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.IsCancel = true;
            save.Click += (sender, args) =>
            {
                var clipboard = clipboardEditor.Shortcut;
                var capture = captureEditor.Shortcut;
                if (clipboard.Matches(capture))
                {
                    UpdateShortcutFeedback();
                    return;
                }
                try
                {
                    settings.Save(clipboard, capture, startup.IsChecked == true, checkOnStartup.IsChecked == true,
                        hideOnDeactivate.IsChecked == true, animateOnDeactivate.IsChecked == true,
                        hideOnEscape.IsChecked == true, skipBlankLines.IsChecked == true,
                        chineseEnglishOnly.IsChecked == true,
                        ((TranslationService)channelChoice.SelectedItem).Channel);
                    DialogResult = true;
                }
                catch (Exception error)
                {
                    if (!ChannelSettings.IsSettingsError(error)) throw;
                    SetFeedback("无法保存设置，请检查当前 Windows 用户的权限。", "Error");
                }
            };
        }

        private ShortcutEditor AddShortcutEditor(Panel layout, string label, Shortcut shortcut)
        {
            var editor = new ShortcutEditor(Owner, label, shortcut);
            layout.Children.Add(editor);
            editor.Edit.Click += (sender, args) =>
            {
                bool wasRecording = recording == editor;
                StopRecording();
                if (wasRecording) return;
                editor.Edit.Focus();
                recording = editor;
                editor.ShowRecording(Keyboard.Modifiers);
                UpdateShortcutFeedback();
            };
            editor.Edit.LostKeyboardFocus += (sender, args) =>
            {
                if (recording == editor) StopRecording();
            };
            editor.Edit.PreviewKeyDown += (sender, args) => ReadShortcut(editor, args);
            editor.Edit.PreviewKeyUp += (sender, args) =>
            {
                if (recording == editor && IsModifier(GetKey(args))) editor.ShowRecording(Keyboard.Modifiers);
            };
            return editor;
        }

        private void ReadShortcut(ShortcutEditor editor, KeyEventArgs args)
        {
            if (recording != editor) return;
            var key = GetKey(args);
            if (key == Key.Tab) return;
            args.Handled = true;
            if (args.IsRepeat) return;
            if (key == Key.Escape)
            {
                StopRecording();
                return;
            }
            if (IsModifier(key))
            {
                editor.ShowRecording(Keyboard.Modifiers);
                UpdateShortcutFeedback();
                return;
            }
            var pressed = new Shortcut(KeyInterop.VirtualKeyFromKey(key), Keyboard.Modifiers);
            if (!pressed.IsValid)
            {
                SetFeedback("请按 F1–F12，或用 Ctrl / Alt / Shift 搭配字母、数字。", "Error");
                return;
            }
            StopRecording(pressed);
        }

        private void StopRecording(Shortcut? shortcut = null)
        {
            if (recording == null) return;
            recording.SetShortcut(shortcut ?? recording.Shortcut);
            recording = null;
            UpdateShortcutFeedback();
        }

        private void UpdateShortcutFeedback()
        {
            save.IsEnabled = recording == null;
            if (recording != null)
            {
                SetFeedback("正在录入，按下新的快捷键。按 Esc 取消。", "Accent");
            }
            else if (clipboardEditor.Shortcut.Matches(captureEditor.Shortcut))
            {
                SetFeedback("两项翻译功能用了相同的快捷键，请更改其中一项。", "Error");
            }
            else if (!shortcutsAvailable)
            {
                SetFeedback("全局快捷键当前不可用。", "Error");
            }
            else
            {
                SetFeedback("支持 F1–F12，或用 Ctrl / Alt / Shift 搭配字母、数字。", "Muted");
            }
        }

        private void SetFeedback(string message, string brush)
        {
            feedback.Text = message;
            feedback.Foreground = (Brush)Owner.FindResource(brush);
            var peer = UIElementAutomationPeer.FromElement(feedback);
            if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private static Key GetKey(KeyEventArgs args)
        {
            if (args.Key == Key.System) return args.SystemKey;
            if (args.Key == Key.ImeProcessed) return args.ImeProcessedKey;
            return args.Key;
        }

        private static bool IsModifier(Key key)
        {
            return key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin;
        }

        private static Button AddButton(DockPanel row, Window owner, string label, string style, Dock dock)
        {
            var button = new Button { Content = label, Style = (Style)owner.FindResource(style), Height = 34 };
            DockPanel.SetDock(button, dock);
            row.Children.Add(button);
            return button;
        }

        private sealed class ShortcutEditor : DockPanel
        {
            private readonly string label;
            private readonly TextBlock value;
            private readonly Border keyDisplay;
            private readonly Brush surface;
            private readonly Brush stroke;
            private readonly Brush ink;
            private readonly Brush accentTint;
            private readonly Brush accent;

            public Button Edit { get; private set; }
            public Shortcut Shortcut { get; private set; }

            public ShortcutEditor(Window owner, string label, Shortcut shortcut)
            {
                this.label = label;
                surface = (Brush)owner.FindResource("Surface");
                stroke = (Brush)owner.FindResource("Stroke");
                ink = (Brush)owner.FindResource("Ink");
                accentTint = (Brush)owner.FindResource("AccentTint");
                accent = (Brush)owner.FindResource("Accent");

                Margin = new Thickness(0, 0, 0, 7);
                var caption = new TextBlock { Text = label, Width = 110, VerticalAlignment = VerticalAlignment.Center };
                SetDock(caption, Dock.Left);
                Children.Add(caption);
                Edit = AddButton(this, owner, "更改", "Action", Dock.Right);
                Edit.Width = 80;
                Edit.Height = 32;
                Edit.Margin = new Thickness(8, 0, 0, 0);
                InputMethod.SetIsInputMethodEnabled(Edit, false);
                value = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                keyDisplay = new Border
                {
                    Height = 32, CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0), Child = value
                };
                Children.Add(keyDisplay);
                SetShortcut(shortcut);
            }

            public void SetShortcut(Shortcut shortcut)
            {
                Shortcut = shortcut;
                value.Text = shortcut.ToString().Replace("+", " + ");
                value.Foreground = ink;
                keyDisplay.Background = surface;
                keyDisplay.BorderBrush = stroke;
                Edit.Content = "更改";
                AutomationProperties.SetName(Edit, "更改" + label + "快捷键，当前 " + value.Text);
            }

            public void ShowRecording(ModifierKeys modifiers)
            {
                var prefix = Shortcut.ModifierPrefix(modifiers);
                value.Text = prefix.Length == 0 ? "请按快捷键…" : prefix.Replace("+", " + ") + "…";
                value.Foreground = accent;
                keyDisplay.Background = accentTint;
                keyDisplay.BorderBrush = accent;
                Edit.Content = "取消录入";
                AutomationProperties.SetName(Edit, "取消录入" + label + "快捷键");
            }
        }
    }
}
