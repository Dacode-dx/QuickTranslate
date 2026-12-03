using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace QuickTranslate
{
    internal sealed class SettingsWindow : Window
    {
        private readonly CheckBox startup;
        private readonly CheckBox hideOnDeactivate;
        private readonly TextBox clipboardField;
        private readonly TextBox captureField;
        private readonly TextBlock feedback;
        private Shortcut clipboard;
        private Shortcut capture;

        public SettingsWindow(Window owner, UserSettings settings)
        {
            Owner = owner;
            Title = "轻译设置";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.Height;
            Width = 430;
            FontFamily = owner.FontFamily;
            FontSize = 14;
            Background = owner.Background;
            Foreground = owner.Foreground;

            clipboard = settings.Clipboard;
            capture = settings.Capture;
            var layout = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
            Content = layout;
            startup = new CheckBox { Content = "开机自启动", IsChecked = settings.IsStartupEnabled() };
            layout.Children.Add(startup);
            var muted = (Brush)owner.FindResource("Muted");
            layout.Children.Add(new TextBlock
            {
                Text = "登录 Windows 后自动进入系统托盘。", Foreground = muted, Margin = new Thickness(20, 5, 0, 20)
            });
            hideOnDeactivate = new CheckBox
            {
                Content = "失去焦点时自动隐藏主窗口",
                IsChecked = settings.HideOnDeactivate
            };
            layout.Children.Add(hideOnDeactivate);
            layout.Children.Add(new TextBlock
            {
                Text = "切换到其他应用时收起到系统托盘。", Foreground = muted, Margin = new Thickness(20, 5, 0, 9)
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
                Foreground = muted, Margin = new Thickness(40, 5, 0, 20)
            });
            var hideOnEscape = new CheckBox
            {
                Content = "按 Esc 隐藏主窗口",
                IsChecked = settings.HideOnEscape,
                Margin = new Thickness(0, 0, 0, 20)
            };
            layout.Children.Add(hideOnEscape);
            clipboardField = AddShortcutField(layout, "剪贴板翻译", clipboard);
            captureField = AddShortcutField(layout, "截图翻译", capture);
            clipboardField.PreviewKeyDown += (sender, args) => ReadShortcut(args, clipboardField, ref clipboard);
            captureField.PreviewKeyDown += (sender, args) => ReadShortcut(args, captureField, ref capture);
            layout.Children.Add(new TextBlock
            {
                Text = "选中输入框后按快捷键。支持 F1–F12，或用 Ctrl / Alt / Shift 搭配字母和数字。",
                TextWrapping = TextWrapping.Wrap, Foreground = muted, Margin = new Thickness(0, 4, 0, 0)
            });
            feedback = new TextBlock
            {
                Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
            };
            layout.Children.Add(feedback);

            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 13, 0, 0) };
            layout.Children.Add(row);
            var reset = AddButton(row, owner, "恢复默认快捷键", "Action", Dock.Left);
            reset.Click += (sender, args) =>
            {
                clipboard = Shortcut.DefaultClipboard;
                capture = Shortcut.DefaultCapture;
                clipboardField.Text = clipboard.ToString();
                captureField.Text = capture.ToString();
                feedback.Text = "";
            };
            var save = AddButton(row, owner, "保存", "Primary", Dock.Right);
            save.IsDefault = true;
            var cancel = AddButton(row, owner, "取消", "Action", Dock.Right);
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.IsCancel = true;
            save.Click += (sender, args) =>
            {
                if (clipboard.Matches(capture))
                {
                    feedback.Text = "两项翻译功能需要使用不同的快捷键。";
                    return;
                }
                try
                {
                    settings.Save(clipboard, capture, startup.IsChecked == true,
                        hideOnDeactivate.IsChecked == true, animateOnDeactivate.IsChecked == true,
                        hideOnEscape.IsChecked == true);
                    DialogResult = true;
                }
                catch (Exception error)
                {
                    if (!ChannelSettings.IsSettingsError(error)) throw;
                    feedback.Text = "无法保存设置，请检查当前 Windows 用户的权限。";
                }
            };
        }

        private void ReadShortcut(KeyEventArgs args, TextBox field, ref Shortcut shortcut)
        {
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            if (key == Key.Tab || key == Key.Escape || key == Key.Enter) return;
            args.Handled = true;
            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift) return;
            var pressed = new Shortcut(KeyInterop.VirtualKeyFromKey(key), Keyboard.Modifiers);
            if (!pressed.IsValid)
            {
                feedback.Text = "请选择功能键，或按住 Ctrl、Alt、Shift 后再按字母或数字。";
                return;
            }
            shortcut = pressed;
            field.Text = shortcut.ToString();
            feedback.Text = "";
        }

        private static TextBox AddShortcutField(Panel layout, string label, Shortcut shortcut)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var caption = new TextBlock { Text = label, Width = 132, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(caption, Dock.Left);
            row.Children.Add(caption);
            var field = new TextBox
            {
                Text = shortcut.ToString(), IsReadOnly = true, Height = 32,
                Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center
            };
            InputMethod.SetIsInputMethodEnabled(field, false);
            AutomationProperties.SetName(field, label + "快捷键");
            row.Children.Add(field);
            layout.Children.Add(row);
            return field;
        }

        private static Button AddButton(DockPanel row, Window owner, string label, string style, Dock dock)
        {
            var button = new Button { Content = label, Style = (Style)owner.FindResource(style), Height = 34 };
            DockPanel.SetDock(button, dock);
            row.Children.Add(button);
            return button;
        }
    }
}
