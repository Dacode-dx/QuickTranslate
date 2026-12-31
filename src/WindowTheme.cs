using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace QuickTranslate
{
    internal static class WindowTheme
    {
        private static readonly HashSet<Window> AttachedWindows = new HashSet<Window>();

        public static void Attach(Window window, Window theme = null)
        {
            if (window == null) throw new ArgumentNullException("window");

            Window root = theme ?? window;
            if (window != root && !window.Resources.MergedDictionaries.Any(dictionary =>
                object.ReferenceEquals(dictionary, root.Resources)))
                window.Resources.MergedDictionaries.Add(root.Resources);

            window.SetResourceReference(Window.BackgroundProperty, "Canvas");
            window.SetResourceReference(Window.ForegroundProperty, "Ink");
            if (!AttachedWindows.Add(root)) return;

            Action update = () => Apply(root.Resources, SystemParameters.HighContrast);
            update();
            PropertyChangedEventHandler eventHandler = (sender, args) =>
            {
                if (!string.IsNullOrEmpty(args.PropertyName) && args.PropertyName != "HighContrast") return;
                if (!root.Dispatcher.HasShutdownStarted && !root.Dispatcher.HasShutdownFinished)
                    root.Dispatcher.BeginInvoke(update);
            };

            SystemParameters.StaticPropertyChanged += eventHandler;
            root.Closed += (sender, args) =>
            {
                SystemParameters.StaticPropertyChanged -= eventHandler;
                AttachedWindows.Remove(root);
            };
        }

        private static void Apply(ResourceDictionary resources, bool highContrast)
        {
            if (highContrast)
            {
                Set(resources, "Canvas", SystemColors.WindowColor);
                Set(resources, "Surface", SystemColors.WindowColor);
                Set(resources, "ResultSurface", SystemColors.WindowColor);
                Set(resources, "Ink", SystemColors.WindowTextColor);
                Set(resources, "Muted", SystemColors.WindowTextColor);
                Set(resources, "Stroke", SystemColors.WindowTextColor);
                Set(resources, "Divider", SystemColors.WindowTextColor);
                Set(resources, "Accent", SystemColors.HighlightColor);
                Set(resources, "AccentTint", SystemColors.HighlightColor);
                Set(resources, "Focus", SystemColors.HighlightColor);
                Set(resources, "Selection", SystemColors.HighlightColor);
                Set(resources, "SelectedSurface", SystemColors.HighlightColor);
                Set(resources, "HighlightSurface", SystemColors.HighlightColor);
                Set(resources, "SelectionText", SystemColors.HighlightTextColor);
                Set(resources, "HighlightInk", SystemColors.HighlightTextColor);
                Set(resources, "PrimaryInk", SystemColors.HighlightTextColor);
                Set(resources, "Error", SystemColors.WindowTextColor);
                Set(resources, "DisabledSurface", SystemColors.WindowColor);
                Set(resources, "DisabledInk", SystemColors.GrayTextColor);
                Set(resources, "DisabledStroke", SystemColors.GrayTextColor);
                return;
            }

            Set(resources, "Canvas", Color.FromRgb(245, 244, 238));
            Set(resources, "Surface", Color.FromRgb(255, 254, 250));
            Set(resources, "ResultSurface", Color.FromRgb(240, 244, 237));
            Set(resources, "Ink", Color.FromRgb(32, 43, 37));
            Set(resources, "Muted", Color.FromRgb(82, 98, 88));
            Set(resources, "Stroke", Color.FromRgb(129, 146, 133));
            Set(resources, "Divider", Color.FromRgb(221, 227, 217));
            Set(resources, "Accent", Color.FromRgb(37, 87, 67));
            Set(resources, "AccentTint", Color.FromRgb(227, 236, 226));
            Set(resources, "Focus", Color.FromRgb(59, 115, 93));
            Set(resources, "Selection", Color.FromRgb(167, 203, 183));
            Set(resources, "SelectedSurface", Color.FromRgb(240, 244, 237));
            Set(resources, "HighlightSurface", Color.FromRgb(227, 236, 226));
            Set(resources, "SelectionText", Colors.Black);
            Set(resources, "HighlightInk", Color.FromRgb(32, 43, 37));
            Set(resources, "PrimaryInk", Colors.White);
            Set(resources, "Error", Color.FromRgb(166, 47, 59));
            Set(resources, "DisabledSurface", Color.FromRgb(232, 233, 228));
            Set(resources, "DisabledInk", Color.FromRgb(92, 101, 94));
            Set(resources, "DisabledStroke", Color.FromRgb(201, 209, 198));
        }

        private static void Set(ResourceDictionary resources, string key, Color color)
        {
            resources[key] = new SolidColorBrush(color);
        }
    }
}
