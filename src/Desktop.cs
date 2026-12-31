using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace QuickTranslate
{
    internal static class Desktop
    {
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr BeginDeferWindowPos(int count);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr DeferWindowPos(IntPtr transaction, IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EndDeferWindowPos(IntPtr transaction);

        public static void HideWindowWithoutActivation(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            // Hide the HWND without going through window animations that hook ShowWindow.
            const uint keepPositionAndSize = 0x0001 | 0x0002;
            const uint keepZOrder = 0x0004 | 0x0200;
            const uint noActivate = 0x0010;
            const uint hideWindow = 0x0080;
            const uint hideInPlace = keepPositionAndSize | keepZOrder | noActivate | hideWindow;
            IntPtr transaction = BeginDeferWindowPos(1);
            if (transaction == IntPtr.Zero) return;
            transaction = DeferWindowPos(transaction, window, IntPtr.Zero, 0, 0, 0, 0, hideInPlace);
            if (transaction != IntPtr.Zero) EndDeferWindowPos(transaction);
        }

        internal sealed class ClipboardContent
        {
            public readonly string Text;
            public readonly BitmapSource Image;

            public ClipboardContent(string text, BitmapSource image)
            {
                Text = text;
                Image = image;
            }
        }

        public static async Task<ClipboardContent> ReadClipboardAsync(CancellationToken token)
        {
            const int maxAttempts = 6;
            for (int attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return ReadClipboardContent(Clipboard.GetDataObject());
                }
                catch (ExternalException)
                {
                    if (attempt == maxAttempts) throw;
                }
                await Task.Delay(30, token);
            }
        }

        private static ClipboardContent ReadClipboardContent(IDataObject data)
        {
            if (data == null) return new ClipboardContent(null, null);
            var text = data.GetData(DataFormats.UnicodeText) as string;
            if (!string.IsNullOrWhiteSpace(text)) return new ClipboardContent(text, null);

            var image = data.GetData(DataFormats.Bitmap) as BitmapSource;
            if (image != null && !image.IsFrozen) image.Freeze();
            return new ClipboardContent(null, image);
        }

        public static BitmapSource Capture()
        {
            Rectangle desktop = Forms.SystemInformation.VirtualScreen;
            using (var screenshot = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppRgb))
            {
                using (var graphics = Graphics.FromImage(screenshot))
                {
                    graphics.CopyFromScreen(desktop.Location, Point.Empty, desktop.Size);
                }
                using (var overlay = new CaptureOverlay(screenshot, desktop))
                {
                    if (overlay.ShowDialog() != Forms.DialogResult.OK) return null;
                    using (var crop = screenshot.Clone(overlay.Selection, screenshot.PixelFormat))
                    using (var stream = new MemoryStream())
                    {
                        crop.Save(stream, ImageFormat.Png);
                        stream.Position = 0;
                        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        frame.Freeze();
                        return frame;
                    }
                }
            }
        }
    }

    internal sealed class CaptureOverlay : Forms.Form
    {
        private readonly Bitmap screenshot;
        private readonly Rectangle desktop;
        private readonly Rectangle hint;
        private Point origin;
        private bool dragging;

        public Rectangle Selection { get; private set; }

        public CaptureOverlay(Bitmap screenshot, Rectangle desktop)
        {
            this.screenshot = screenshot;
            this.desktop = desktop;
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            AutoScaleMode = Forms.AutoScaleMode.None;
            Bounds = desktop;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Cursor = Forms.Cursors.Cross;

            Rectangle screen = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            hint = new Rectangle(screen.Left - desktop.Left + (screen.Width - 344) / 2,
                screen.Top - desktop.Top + 24, 344, 46);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Bounds = desktop;
            Activate();
        }

        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(screenshot, 0, 0);
            using (var dim = new SolidBrush(Color.FromArgb(145, 12, 18, 28)))
            {
                e.Graphics.FillRectangle(dim, ClientRectangle);
            }

            if (Selection.Width > 0 && Selection.Height > 0)
            {
                e.Graphics.DrawImage(screenshot, Selection, Selection, GraphicsUnit.Pixel);
                using (var pen = new Pen(Color.FromArgb(113, 144, 255), 2))
                {
                    pen.Alignment = PenAlignment.Inset;
                    e.Graphics.DrawRectangle(pen, Selection);
                }
                return;
            }

            using (var panel = new SolidBrush(Color.FromArgb(24, 32, 51)))
            using (var font = new Font("Microsoft YaHei UI", 11))
            {
                e.Graphics.FillRectangle(panel, hint);
                Forms.TextRenderer.DrawText(e.Graphics, "拖动鼠标框选翻译区域 · Esc 取消", font, hint,
                    Color.White, Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter);
            }
        }

        protected override void OnMouseDown(Forms.MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == Forms.MouseButtons.Right) DialogResult = Forms.DialogResult.Cancel;
            if (e.Button != Forms.MouseButtons.Left) return;
            origin = Limit(e.Location);
            dragging = true;
            Capture = true;
        }

        protected override void OnMouseMove(Forms.MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) UpdateSelection(e.Location);
        }

        protected override void OnMouseUp(Forms.MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != Forms.MouseButtons.Left || !dragging) return;
            dragging = false;
            Capture = false;
            UpdateSelection(e.Location);
            if (Selection.Width >= 5 && Selection.Height >= 5)
            {
                DialogResult = Forms.DialogResult.OK;
                return;
            }
            Selection = Rectangle.Empty;
            Invalidate();
        }

        protected override void OnKeyDown(Forms.KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Forms.Keys.Escape) DialogResult = Forms.DialogResult.Cancel;
        }

        private void UpdateSelection(Point position)
        {
            Point point = Limit(position);
            Selection = Rectangle.FromLTRB(Math.Min(origin.X, point.X), Math.Min(origin.Y, point.Y),
                Math.Max(origin.X, point.X), Math.Max(origin.Y, point.Y));
            Invalidate();
        }

        private Point Limit(Point point)
        {
            return new Point(Math.Max(0, Math.Min(screenshot.Width, point.X)),
                Math.Max(0, Math.Min(screenshot.Height, point.Y)));
        }
    }
}
