using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace QuickTranslate
{
    internal sealed class UpdateWindow : Window
    {
        public UpdateWindow(Window owner, Window theme, ReleaseUpdate release, bool startInTray)
        {
            Owner = owner;
            Title = "轻译更新";
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            ShowInTaskbar = owner == null;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Height;
            Width = 390;
            FontFamily = theme.FontFamily;
            FontSize = 13;
            Foreground = theme.Foreground;
            Background = theme.Background;
            Icon = theme.Icon;

            var layout = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            Content = layout;
            layout.Children.Add(new TextBlock
            {
                Text = "发现新版本 " + release.Version, FontSize = 18, FontWeight = FontWeights.SemiBold
            });
            layout.Children.Add(new TextBlock
            {
                Text = "当前版本 " + ReleaseUpdate.CurrentVersion + "。确认后将下载并安装新版，完成后轻译会自动重启。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12)
            });
            var progress = new ProgressBar { Height = 6, Maximum = 100, Visibility = Visibility.Collapsed };
            layout.Children.Add(progress);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0) };
            layout.Children.Add(status);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Margin = new Thickness(0, 10, 0, 0);
            layout.Children.Add(actions);
            var later = new Button
            {
                Content = "暂不更新", Style = (Style)theme.FindResource("Action"),
                IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0)
            };
            actions.Children.Add(later);
            var download = new Button { Content = "立即更新", Style = (Style)theme.FindResource("Primary"), Height = 36 };
            actions.Children.Add(download);
            CancellationTokenSource work = null;
            Closing += (sender, args) =>
            {
                if (work == null) return;
                args.Cancel = true;
                work.Cancel();
            };
            download.Click += async (sender, args) =>
            {
                if (work != null) return;
                var cancellation = new CancellationTokenSource();
                work = cancellation;
                download.IsEnabled = false;
                later.Content = "取消下载";
                status.Foreground = (System.Windows.Media.Brush)theme.FindResource("Muted");
                status.Text = "正在下载更新…";
                progress.Visibility = Visibility.Visible;
                progress.IsIndeterminate = true;
                var report = new Progress<double?>(percent =>
                {
                    if (work != cancellation) return;
                    progress.IsIndeterminate = !percent.HasValue;
                    if (percent.HasValue) progress.Value = percent.Value;
                    status.Text = percent.HasValue ? "正在下载更新  " + Math.Floor(percent.Value) + "%" : "正在校验更新包…";
                });
                bool prepared = false;
                try
                {
                    await UpdateInstaller.PrepareAsync(release, startInTray, report, cancellation.Token);
                    prepared = true;
                }
                catch (Exception error)
                {
                    if (!IsUpdateError(error) && !cancellation.IsCancellationRequested) throw;
                    status.Foreground = (System.Windows.Media.Brush)theme.FindResource("Error");
                    status.Text = GetErrorMessage(error);
                }
                finally
                {
                    work = null;
                    download.IsEnabled = true;
                    later.Content = "暂不更新";
                    progress.Visibility = Visibility.Collapsed;
                }

                bool canceled = cancellation.IsCancellationRequested;
                cancellation.Dispose();
                if (prepared) DialogResult = true;
                else if (canceled) DialogResult = false;
            };
        }

        public static bool IsUpdateError(Exception error)
        {
            return error is HttpRequestException || error is IOException || error is UnauthorizedAccessException ||
                error is OperationCanceledException || error is System.ComponentModel.Win32Exception ||
                error is BadImageFormatException || error is InvalidDataException;
        }

        private static string GetErrorMessage(Exception error)
        {
            if (error is UnauthorizedAccessException) return "无法写入轻译安装目录。";
            if (error is OperationCanceledException) return "下载超时，请重试。";
            if (error is HttpRequestException) return "下载失败，请检查能否访问 GitHub。";
            if (error is InvalidDataException) return error.Message;
            return "无法准备更新包，请检查文件和磁盘空间。";
        }
    }
}
