using System;
using System.Windows.Input;
using Microsoft.Win32;

namespace QuickTranslate
{
    internal sealed class UserSettings
    {
        public const string TrayArgument = "--tray";
        private const string SettingsKey = @"Software\QuickTranslate";
        private const string ShortcutsValue = "Shortcuts";
        private const string CheckUpdatesOnStartupValue = "CheckUpdatesOnStartup";
        private const string HideOnDeactivateValue = "HideOnDeactivate";
        private const string AnimateOnDeactivateValue = "AnimateOnDeactivate";
        private const string HideOnEscapeValue = "HideOnEscape";
        private const string SkipBlankLinesValue = "SkipBlankLines";
        private const string ChineseEnglishOnlyValue = "ChineseEnglishOnly";
        private const string ChannelValue = "Channel";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "QuickTranslate";

        public Shortcut Clipboard { get; private set; }
        public Shortcut Capture { get; private set; }
        public bool CheckUpdatesOnStartup { get; private set; }
        public bool HideOnDeactivate { get; private set; }
        public bool AnimateOnDeactivate { get; private set; }
        public bool HideOnEscape { get; private set; }
        public bool SkipBlankLines { get; private set; }
        public bool ChineseEnglishOnly { get; private set; }
        public Channel SelectedChannel { get; private set; }

        public UserSettings()
        {
            Clipboard = Shortcut.DefaultClipboard;
            Capture = Shortcut.DefaultCapture;
            SkipBlankLines = true;
            SelectedChannel = Channel.MyMemory;
            try
            {
                using (var settings = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (settings == null) return;
                    CheckUpdatesOnStartup = object.Equals(settings.GetValue(CheckUpdatesOnStartupValue), 1);
                    HideOnDeactivate = object.Equals(settings.GetValue(HideOnDeactivateValue), 1);
                    AnimateOnDeactivate = object.Equals(settings.GetValue(AnimateOnDeactivateValue), 1);
                    HideOnEscape = object.Equals(settings.GetValue(HideOnEscapeValue), 1);
                    SkipBlankLines = !object.Equals(settings.GetValue(SkipBlankLinesValue), 0);
                    ChineseEnglishOnly = object.Equals(settings.GetValue(ChineseEnglishOnlyValue), 1);
                    Channel channel;
                    if (Enum.TryParse(settings.GetValue(ChannelValue) as string, out channel) &&
                        Enum.IsDefined(typeof(Channel), channel))
                    {
                        SelectedChannel = channel;
                    }
                    var stored = settings.GetValue(ShortcutsValue) as byte[];
                    if (stored == null || stored.Length != 4) return;
                    var clipboard = new Shortcut(stored[0], (ModifierKeys)stored[1]);
                    var capture = new Shortcut(stored[2], (ModifierKeys)stored[3]);
                    if (!clipboard.IsValid || !capture.IsValid || clipboard.Matches(capture)) return;
                    Clipboard = clipboard;
                    Capture = capture;
                }
            }
            catch (Exception error)
            {
                if (!ChannelSettings.IsSettingsError(error)) throw;
            }
        }

        public bool IsStartupEnabled()
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                return run != null && run.GetValue(RunValue) is string;
            }
        }

        public void Save(Shortcut clipboard, Shortcut capture, bool startup, bool checkUpdatesOnStartup,
            bool hideOnDeactivate, bool animateOnDeactivate, bool hideOnEscape, bool skipBlankLines,
            bool chineseEnglishOnly, Channel channel)
        {
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                var previous = settings.GetValue(ShortcutsValue) as byte[];
                var previousCheckUpdatesOnStartup = settings.GetValue(CheckUpdatesOnStartupValue) as int?;
                var previousHideOnDeactivate = settings.GetValue(HideOnDeactivateValue) as int?;
                var previousAnimateOnDeactivate = settings.GetValue(AnimateOnDeactivateValue) as int?;
                var previousHideOnEscape = settings.GetValue(HideOnEscapeValue) as int?;
                var previousSkipBlankLines = settings.GetValue(SkipBlankLinesValue) as int?;
                var previousChineseEnglishOnly = settings.GetValue(ChineseEnglishOnlyValue) as int?;
                var previousChannel = settings.GetValue(ChannelValue) as string;
                try
                {
                    settings.SetValue(ShortcutsValue, new[]
                    {
                        (byte)clipboard.Key, (byte)clipboard.Modifiers,
                        (byte)capture.Key, (byte)capture.Modifiers
                    }, RegistryValueKind.Binary);
                    settings.SetValue(CheckUpdatesOnStartupValue, checkUpdatesOnStartup ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(HideOnDeactivateValue, hideOnDeactivate ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(AnimateOnDeactivateValue, animateOnDeactivate ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(HideOnEscapeValue, hideOnEscape ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(SkipBlankLinesValue, skipBlankLines ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(ChineseEnglishOnlyValue, chineseEnglishOnly ? 1 : 0, RegistryValueKind.DWord);
                    settings.SetValue(ChannelValue, channel.ToString(), RegistryValueKind.String);
                    using (var run = startup ? Registry.CurrentUser.CreateSubKey(RunKey) :
                        Registry.CurrentUser.OpenSubKey(RunKey, true))
                    {
                        if (startup)
                        {
                            string executable = typeof(UserSettings).Assembly.Location;
                            run.SetValue(RunValue, "\"" + executable + "\" " + TrayArgument, RegistryValueKind.String);
                        }
                        else if (run != null)
                        {
                            run.DeleteValue(RunValue, false);
                        }
                    }
                }
                catch
                {
                    if (previous == null) settings.DeleteValue(ShortcutsValue, false);
                    else settings.SetValue(ShortcutsValue, previous, RegistryValueKind.Binary);
                    RestoreFlag(settings, CheckUpdatesOnStartupValue, previousCheckUpdatesOnStartup);
                    RestoreFlag(settings, HideOnDeactivateValue, previousHideOnDeactivate);
                    RestoreFlag(settings, AnimateOnDeactivateValue, previousAnimateOnDeactivate);
                    RestoreFlag(settings, HideOnEscapeValue, previousHideOnEscape);
                    RestoreFlag(settings, SkipBlankLinesValue, previousSkipBlankLines);
                    RestoreFlag(settings, ChineseEnglishOnlyValue, previousChineseEnglishOnly);
                    if (previousChannel == null) settings.DeleteValue(ChannelValue, false);
                    else settings.SetValue(ChannelValue, previousChannel, RegistryValueKind.String);
                    throw;
                }
            }
            Clipboard = clipboard;
            Capture = capture;
            CheckUpdatesOnStartup = checkUpdatesOnStartup;
            HideOnDeactivate = hideOnDeactivate;
            AnimateOnDeactivate = animateOnDeactivate;
            HideOnEscape = hideOnEscape;
            SkipBlankLines = skipBlankLines;
            ChineseEnglishOnly = chineseEnglishOnly;
            SelectedChannel = channel;
        }

        private static void RestoreFlag(RegistryKey settings, string name, int? previous)
        {
            if (previous.HasValue) settings.SetValue(name, previous.Value, RegistryValueKind.DWord);
            else settings.DeleteValue(name, false);
        }
    }
}
