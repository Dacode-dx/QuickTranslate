using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace QuickTranslate
{
    internal sealed class ChannelSettings
    {
        private const string RegistryPath = @"Software\QuickTranslate";
        private readonly Dictionary<Channel, ChannelCredentials> credentials = new Dictionary<Channel, ChannelCredentials>();


        public ChannelSettings()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    if (key == null) return;

                    foreach (var service in TranslationService.All)
                    {
                        if (service.SecretLabel == null) continue;
                        var encrypted = key.GetValue(CredentialName(service)) as byte[];
                        if (encrypted == null) continue;
                        try
                        {
                            byte[] clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                            string[] fields = Encoding.UTF8.GetString(clear).Split(new[] { '\0' }, 2);
                            if (fields.Length == 2 && fields[1].Length > 0)
                            {
                                credentials[service.Channel] = new ChannelCredentials(fields[0], fields[1]);
                            }
                        }
                        catch (CryptographicException)
                        {
                            // A copied or damaged credential can be entered again.
                        }
                    }
                }
            }
            catch (Exception error)
            {
                if (!IsSettingsError(error)) throw;
            }
        }

        public ChannelCredentials Get(TranslationService service)
        {
            ChannelCredentials result;
            return credentials.TryGetValue(service.Channel, out result) ? result : null;
        }


        public void Save(TranslationService service, ChannelCredentials entry)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
            {
                if (entry == null)
                {
                    key.DeleteValue(CredentialName(service), false);
                }
                else
                {
                    byte[] clear = Encoding.UTF8.GetBytes(entry.Id + "\0" + entry.Secret);
                    byte[] encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                    key.SetValue(CredentialName(service), encrypted, RegistryValueKind.Binary);
                }
            }
            if (entry == null) credentials.Remove(service.Channel);
            else credentials[service.Channel] = entry;
        }

        public static bool IsSettingsError(Exception error)
        {
            return error is IOException || error is SecurityException || error is UnauthorizedAccessException ||
                error is CryptographicException;
        }

        private static string CredentialName(TranslationService service)
        {
            return "Credentials." + service.Channel;
        }
    }

    internal sealed class ChannelSettingsWindow : Window
    {
        public ChannelSettingsWindow(Window owner, TranslationService service, ChannelSettings settings)
        {
            Owner = owner;
            Title = service.Name + "渠道设置";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Width = 400;
            SizeToContent = SizeToContent.Height;
            FontFamily = owner.FontFamily;
            FontSize = 14;
            var theme = owner.Owner ?? owner;
            WindowTheme.Attach(this, theme);
            var formFieldStyle = (Style)theme.FindResource("FormField");

            var layout = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };
            Content = layout;
            bool appIdOptional = service.Channel == Channel.NiuTrans;
            var instructions = new TextBlock
            {
                Text = appIdOptional
                    ? "只填 API Key 即可使用单密钥接口。使用 V2 接口时，请填写同一应用的 AppID 和 API Key。"
                    : "填写" + service.Name + "官方申请的凭据。凭据仅保存在当前 Windows 用户下。",
                TextWrapping = TextWrapping.Wrap
            };
            instructions.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            layout.Children.Add(instructions);

            var saved = settings.Get(service);
            var id = new TextBox { Height = 32, VerticalContentAlignment = VerticalAlignment.Center, Style = formFieldStyle };
            if (service.IdLabel != null)
            {
                AddField(layout, service.IdLabel, id);
                if (saved != null) id.Text = saved.Id;
            }
            var secret = new PasswordBox { Height = 32, VerticalContentAlignment = VerticalAlignment.Center, Style = formFieldStyle };
            AddField(layout, service.SecretLabel, secret);
            if (saved != null) secret.Password = saved.Secret;

            var feedback = new TextBlock
            {
                Margin = new Thickness(0, 9, 0, 0), TextWrapping = TextWrapping.Wrap
            };
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            layout.Children.Add(feedback);
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 13, 0, 0)
            };
            layout.Children.Add(actions);
            var cancel = new Button
            {
                Content = "取消", Style = (Style)theme.FindResource("Action"), Width = 68, Height = 33,
                IsCancel = true, Margin = new Thickness(0, 0, 8, 0)
            };
            var save = new Button
            {
                Content = "保存", Style = (Style)theme.FindResource("Primary"), Width = 68, Height = 33, IsDefault = true
            };
            actions.Children.Add(cancel);
            actions.Children.Add(save);

            save.Click += (sender, args) =>
            {
                string key = id.Text.Trim();
                string password = secret.Password.Trim();
                bool missingField = (key.Length > 0 && password.Length == 0) ||
                    (!appIdOptional && service.IdLabel != null && key.Length == 0 && password.Length > 0);
                if (missingField ||
                    key.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0 ||
                    password.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                {
                    feedback.Text = "请填写完整的凭据。清空所有输入框可删除凭据。";
                    return;
                }
                try
                {
                    settings.Save(service, password.Length == 0 ? null : new ChannelCredentials(key, password));
                    DialogResult = true;
                }
                catch (Exception error)
                {
                    if (!ChannelSettings.IsSettingsError(error)) throw;
                    feedback.Text = "无法保存渠道设置，请检查当前 Windows 用户的权限。";
                }
            };
            Loaded += (sender, args) =>
            {
                if (service.IdLabel == null) secret.Focus();
                else id.Focus();
            };
        }

        private static void AddField(Panel layout, string label, Control control)
        {
            layout.Children.Add(new Label
            {
                Target = control, Content = label, Margin = new Thickness(0, 13, 0, 5), Padding = new Thickness(0)
            });
            System.Windows.Automation.AutomationProperties.SetName(control, label);
            layout.Children.Add(control);
        }
    }
}
