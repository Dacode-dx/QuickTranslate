using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Keys = System.Windows.Forms.Keys;

namespace QuickTranslate
{
    internal struct Shortcut
    {
        public static readonly Shortcut DefaultClipboard = new Shortcut((int)Keys.F5, ModifierKeys.None);
        public static readonly Shortcut DefaultCapture = new Shortcut((int)Keys.A, ModifierKeys.Alt);

        public readonly int Key;
        public readonly ModifierKeys Modifiers;

        public Shortcut(int key, ModifierKeys modifiers)
        {
            Key = key;
            Modifiers = modifiers;
        }

        public bool IsValid
        {
            get
            {
                const ModifierKeys supported = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
                if ((Modifiers & ~supported) != 0) return false;
                if (Key == (int)Keys.F4 && Modifiers == ModifierKeys.Alt) return false;
                if (Key >= (int)Keys.F1 && Key <= (int)Keys.F12) return true;
                return Modifiers != ModifierKeys.None &&
                    ((Key >= 'A' && Key <= 'Z') || (Key >= '0' && Key <= '9'));
            }
        }

        public bool Matches(Shortcut other)
        {
            return Key == other.Key && Modifiers == other.Modifiers;
        }

        public override string ToString()
        {
            return ModifierPrefix(Modifiers) + (Key >= (int)Keys.F1 ? ((Keys)Key).ToString() : ((char)Key).ToString());
        }

        public static string ModifierPrefix(ModifierKeys modifiers)
        {
            string prefix = "";
            if ((modifiers & ModifierKeys.Control) != 0) prefix += "Ctrl+";
            if ((modifiers & ModifierKeys.Alt) != 0) prefix += "Alt+";
            if ((modifiers & ModifierKeys.Shift) != 0) prefix += "Shift+";
            if ((modifiers & ModifierKeys.Windows) != 0) prefix += "Win+";
            return prefix;
        }
    }

    internal sealed class GlobalShortcuts : IDisposable
    {
        private const int KeyboardLowLevel = 13;
        private const int KeyboardAction = 0;
        private const int Injected = 0x10;
        private const int AltDown = 0x20;
        private const int KeyUp = 0x80;

        private readonly Action<bool> onShortcut;
        private readonly KeyboardHook callback;
        private readonly Dictionary<int, bool> keysDown = new Dictionary<int, bool>();
        private IntPtr hook;

        public bool Paused { get; set; }
        public Shortcut Clipboard { get; set; }
        public Shortcut Capture { get; set; }
        public bool IsInstalled { get { return hook != IntPtr.Zero; } }

        public GlobalShortcuts(Shortcut clipboard, Shortcut capture, Action<bool> onShortcut)
        {
            Clipboard = clipboard;
            Capture = capture;
            this.onShortcut = onShortcut;
            callback = OnKeyboardInput;
            hook = SetWindowsHookEx(KeyboardLowLevel, callback, GetModuleHandle(null), 0);
        }

        public void Dispose()
        {
            if (!IsInstalled) return;
            UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        private IntPtr OnKeyboardInput(int code, IntPtr message, IntPtr data)
        {
            if (code == KeyboardAction)
            {
                int flags = Marshal.ReadInt32(data, 2 * sizeof(int));
                // File dialogs may inject keystrokes to refresh their own file list.
                if ((flags & Injected) == 0 && HandleKey(Marshal.ReadInt32(data), flags))
                    return new IntPtr(1);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private bool HandleKey(int key, int flags)
        {
            bool consumed;
            if (keysDown.TryGetValue(key, out consumed))
            {
                if ((flags & KeyUp) != 0) keysDown.Remove(key);
                return consumed;
            }
            if ((flags & KeyUp) != 0 || (key != Clipboard.Key && key != Capture.Key)) return false;

            var modifiers = ModifierKeys.None;
            if ((flags & AltDown) != 0) modifiers |= ModifierKeys.Alt;
            if (IsDown(Keys.ControlKey)) modifiers |= ModifierKeys.Control;
            if (IsDown(Keys.ShiftKey)) modifiers |= ModifierKeys.Shift;
            if (IsDown(Keys.LWin) || IsDown(Keys.RWin)) modifiers |= ModifierKeys.Windows;
            var pressed = new Shortcut(key, modifiers);
            bool isCapture = pressed.Matches(Capture);
            consumed = !Paused && (isCapture || pressed.Matches(Clipboard));
            keysDown.Add(key, consumed);
            if (consumed) onShortcut(isCapture);
            return consumed;
        }

        private static bool IsDown(Keys key)
        {
            return GetAsyncKeyState((int)key) < 0;
        }

        private delegate IntPtr KeyboardHook(int code, IntPtr message, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SetWindowsHookEx(int id, KeyboardHook callback, IntPtr module, uint thread);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
    }
}
