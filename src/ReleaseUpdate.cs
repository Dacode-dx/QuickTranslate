using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuickTranslate
{
    internal sealed class ReleaseUpdate
    {
        private const string ReleasesPath = "/Dacode-dx/QuickTranslate/releases";
        private const string TagPath = ReleasesPath + "/tag/";
        private static readonly Uri Latest = new Uri("https://github.com" + ReleasesPath + "/latest");
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        private static readonly Version InstalledVersion = typeof(ReleaseUpdate).Assembly.GetName().Version;
        private const long MaxPackageBytes = 512L * 1024 * 1024;

        public static string CurrentVersion { get { return FormatVersion(InstalledVersion); } }

        public readonly Version Number;
        public string Version { get { return FormatVersion(Number); } }
        private readonly Uri packageAddress;
        public string PackageName { get; private set; }

        private ReleaseUpdate(Version version, PackageAsset package)
        {
            Number = version;
            packageAddress = package.Address;
            PackageName = package.Name;
        }

        public static async Task<ReleaseUpdate> CheckAsync(CancellationToken token)
        {
            DiagnosticLog.Info("update.check.start", "current=" + CurrentVersion);
            try
            {
                var release = await CheckReleaseAsync(token).ConfigureAwait(false);
                DiagnosticLog.Info("update.check.completed", release == null
                    ? "available=false"
                    : "available=true version=" + release.Version + " package=" + release.PackageName);
                return release;
            }
            catch (OperationCanceledException error)
            {
                if (token.IsCancellationRequested)
                    DiagnosticLog.Info("update.check.cancelled");
                else
                    DiagnosticLog.Error("update.check.failed", error);
                throw;
            }
            catch (Exception error)
            {
                DiagnosticLog.Error("update.check.failed", error);
                throw;
            }
        }

        private static async Task<ReleaseUpdate> CheckReleaseAsync(CancellationToken token)
        {
            using (var response = await Client.GetAsync(Latest, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false))
            {
                // GitHub's latest-release link redirects to the current stable release.
                if (response.StatusCode != HttpStatusCode.Redirect || response.Headers.Location == null)
                    throw new HttpRequestException("GitHub did not return a release redirect.");

                var page = new Uri(Latest, response.Headers.Location);
                if (!IsSecureAddress(page) || !string.Equals(page.Host, Latest.Host, StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("Unexpected GitHub release address.");

                if (string.Equals(page.AbsolutePath.TrimEnd('/'), ReleasesPath, StringComparison.OrdinalIgnoreCase))
                    return null;

                if (!page.AbsolutePath.StartsWith(TagPath, StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("Unexpected GitHub release path.");

                string tag = Uri.UnescapeDataString(page.AbsolutePath.Substring(TagPath.Length));
                var number = Regex.Match(tag, @"\A[vV]?([0-9]+(?:\.[0-9]+){1,3})\z");
                Version version;
                if (!number.Success || !System.Version.TryParse(number.Groups[1].Value, out version))
                    throw new HttpRequestException("The GitHub release tag is not a version number.");

                version = new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
                if (version <= InstalledVersion) return null;

                // Confirm that the release has a usable Windows x64 package before showing an update prompt.
                var package = await FindPackageAsync(tag, token).ConfigureAwait(false);
                return new ReleaseUpdate(version, package);
            }
        }

        public async Task DownloadAsync(string destination, IProgress<double?> progress, CancellationToken token)
        {
            var address = packageAddress;
            for (int redirects = 0; redirects <= 3; redirects++)
            {
                using (var response = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false))
                {
                    var location = response.Headers.Location;
                    if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400 && location != null)
                    {
                        address = new Uri(address, location);
                        if (!IsSecureAddress(address) || (address.Host != "release-assets.githubusercontent.com" &&
                            address.Host != "objects.githubusercontent.com" && address.Host != "github-releases.githubusercontent.com"))
                            throw new InvalidDataException("GitHub 返回了无法识别的下载地址。");
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    long? size = response.Content.Headers.ContentLength;
                    if (size > MaxPackageBytes) throw new InvalidDataException("更新包超过大小限制。");
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (token.Register(response.Dispose))
                    using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        long total = 0;
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                        {
                            total += count;
                            if (total > MaxPackageBytes) throw new InvalidDataException("更新包超过大小限制。");
                            await output.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                            if (size > 0) progress.Report(Math.Min(100, 100.0 * total / size.Value));
                        }
                        if (size.HasValue && size.Value != total) throw new InvalidDataException("更新包下载不完整。");
                    }
                    return;
                }
            }
            throw new HttpRequestException("GitHub download redirected too many times.");
        }

        private static async Task<PackageAsset> FindPackageAsync(string tag, CancellationToken token)
        {
            var assetsPage = new Uri(Latest, ReleasesPath + "/expanded_assets/" + tag);
            using (var response = await Client.GetAsync(assetsPage, token).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidDataException("此版本尚未上传 Windows x64 便携包。");
                response.EnsureSuccessStatusCode();
                string html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                string prefix = ReleasesPath + "/download/" + tag + "/";
                // GitHub can rename the non-ASCII portion of uploaded attachment names.
                var links = Regex.Matches(html, @"\bhref=""([^""]+)""").Cast<Match>()
                    .Select(match => WebUtility.HtmlDecode(match.Groups[1].Value))
                    .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Where(path => path.IndexOf('/', prefix.Length) == -1 &&
                        path.EndsWith("-Windows-x64.zip", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var canonical = links.FirstOrDefault(path => path.EndsWith("/QuickTranslate-Windows-x64.zip",
                    StringComparison.OrdinalIgnoreCase));
                if (canonical != null) return CreatePackageAsset(canonical);
                if (links.Length == 1) return CreatePackageAsset(links[0]);
                throw new InvalidDataException("此版本没有可识别的 Windows x64 便携包。");
            }
        }

        private static PackageAsset CreatePackageAsset(string path)
        {
            var address = new Uri(Latest, path);
            if (!IsSecureAddress(address) || !string.Equals(address.Host, Latest.Host, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GitHub 返回了无效的便携包地址。");
            return new PackageAsset(address, Uri.UnescapeDataString(address.Segments[address.Segments.Length - 1]));
        }

        private static bool IsSecureAddress(Uri address)
        {
            return address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0;
        }

        private static string FormatVersion(Version version)
        {
            return version.ToString(version.Revision > 0 ? 4 : 3);
        }

        private sealed class PackageAsset
        {
            public readonly Uri Address;
            public readonly string Name;

            public PackageAsset(Uri address, string name)
            {
                Address = address;
                Name = name;
            }
        }
    }
}
