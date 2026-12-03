using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuickTranslate
{
    internal sealed class Language
    {
        public string Code { get; private set; }
        public string Name { get; private set; }
        public string OcrTag { get; private set; }
        public bool IsChinese { get { return Code.StartsWith("zh-", StringComparison.OrdinalIgnoreCase); } }

        private Language(string name, string code, string ocrTag)
        {
            Name = name;
            Code = code;
            OcrTag = ocrTag;
        }

        public override string ToString()
        {
            return Name;
        }

        public static readonly Language English = new Language("英语", "en", "en-US");
        public static readonly Language SimplifiedChinese = new Language("简体中文", "zh-CN", "zh-Hans-CN");

        public static readonly Language[] All =
        {
            English,
            SimplifiedChinese,
            new Language("繁體中文", "zh-TW", "zh-Hant-TW"),
            new Language("日语", "ja", "ja-JP"),
            new Language("韩语", "ko", "ko-KR"),
            new Language("法语", "fr", "fr-FR"),
            new Language("德语", "de", "de-DE"),
            new Language("西班牙语", "es", "es-ES"),
            new Language("俄语", "ru", "ru-RU"),
            new Language("葡萄牙语", "pt-PT", "pt-PT"),
            new Language("意大利语", "it", "it-IT")
        };

        public static Language FromDetectedCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return null;
            if (code == "zh" || code == "zh-Hans") return SimplifiedChinese;
            if (code == "zh-Hant") code = "zh-TW";
            string primary = code.Split('-')[0];
            foreach (Language language in All)
            {
                if (string.Equals(language.Code, code, StringComparison.OrdinalIgnoreCase) ||
                    (!language.IsChinese && primary == language.Code.Split('-')[0])) return language;
            }
            try
            {
                var culture = CultureInfo.GetCultureInfo(code);
                return new Language(culture.DisplayName, code, culture.Name);
            }
            catch (CultureNotFoundException)
            {
                return new Language(code, code, code);
            }
        }
    }

    internal static class Translation
    {
        private const int ConcurrentRequests = 4;
        private const int MaxCachedResults = 64;
        private const int MaxCacheableLength = 8192;
        private static readonly Regex LineBreaks = new Regex(@"(\r\n|\r|\n)");
        private static readonly SemaphoreSlim Requests = new SemaphoreSlim(ConcurrentRequests);
        private static readonly SemaphoreSlim BaiduRequests = new SemaphoreSlim(1);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static long nextBaiduRequest;
        private static readonly Dictionary<string, string> Recent = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Queue<string> CacheOrder = new Queue<string>();
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            foreach (var service in TranslationService.All)
            {
                ServicePointManager.FindServicePoint(service.Endpoint).ConnectionLimit = ConcurrentRequests;
            }
            return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };
        }

        private sealed class Job
        {
            public readonly TranslationService Service;
            public readonly string SourceLanguage;
            public readonly string TargetLanguage;
            public readonly ChannelCredentials Credentials;

            public Job(TranslationService service, Language source, Language target, ChannelCredentials credentials)
            {
                Service = service;
                SourceLanguage = source.Code;
                TargetLanguage = target.Code;
                Credentials = credentials;
            }
        }

        public static async Task<string> TranslateAsync(
            string source, Language from, Language to, TranslationService service,
            ChannelCredentials credentials, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (from == to) return source;
            if (service.SecretLabel != null && credentials == null)
            {
                throw new InvalidOperationException("请点击「渠道设置」，填写" + service.Name + "的 API 凭据。");
            }
            var job = new Job(service, from, to, credentials);
            string cacheKey = source.Length <= MaxCacheableLength
                ? service.Channel + ":" + from.Code + "|" + to.Code + ":" + source : null;
            if (cacheKey != null)
            {
                lock (Recent)
                {
                    string cached;
                    if (Recent.TryGetValue(cacheKey, out cached)) return cached;
                }
            }

            string[] lines = LineBreaks.Split(source);
            using (var work = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var batches = new List<Task>();
                int index = 0;
                while (index < lines.Length)
                {
                    if (string.IsNullOrWhiteSpace(lines[index]))
                    {
                        index += 2;
                        continue;
                    }

                    int start = index;
                    int bytes = Encoding.UTF8.GetByteCount(lines[index].Trim());
                    index += 2;
                    if (bytes <= service.SegmentBytes)
                    {
                        while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
                        {
                            int next = 1 + Encoding.UTF8.GetByteCount(lines[index].Trim());
                            if (bytes + next > service.SegmentBytes) break;
                            bytes += next;
                            index += 2;
                        }
                    }
                    batches.Add(TranslateBatchAsync(lines, start, index, job, work));
                }
                await Task.WhenAll(batches).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            string result = string.Concat(lines);
            if (cacheKey != null)
            {
                lock (Recent)
                {
                    if (!Recent.ContainsKey(cacheKey))
                    {
                        if (Recent.Count == MaxCachedResults) Recent.Remove(CacheOrder.Dequeue());
                        Recent.Add(cacheKey, result);
                        CacheOrder.Enqueue(cacheKey);
                    }
                }
            }
            return result;
        }

        public static void ClearCache()
        {
            lock (Recent)
            {
                Recent.Clear();
                CacheOrder.Clear();
            }
        }

        private static async Task TranslateBatchAsync(string[] lines, int start, int end, Job job,
            CancellationTokenSource work)
        {
            try
            {
                var batch = new List<string>();
                for (int index = start; index < end; index += 2) batch.Add(lines[index].Trim());
                if (batch.Count > 1)
                {
                    string translated = await TranslateSegmentAsync(string.Join("\n", batch), job, work.Token)
                        .ConfigureAwait(false);
                    string[] response = LineBreaks.Split(translated);
                    bool matchingLines = response.Length == 2 * batch.Count - 1;
                    for (int index = 0; matchingLines && index < response.Length; index += 2)
                    {
                        matchingLines = !string.IsNullOrWhiteSpace(response[index]);
                    }
                    if (matchingLines)
                    {
                        for (int index = start; index < end; index += 2)
                        {
                            lines[index] = RestoreWhitespace(lines[index], response[index - start].Trim());
                        }
                        return;
                    }
                }

                var jobs = new List<Task<string>>(batch.Count);
                foreach (string line in batch) jobs.Add(TranslateLineAsync(line, job, work.Token));
                string[] results = await Task.WhenAll(jobs).ConfigureAwait(false);
                for (int index = start; index < end; index += 2)
                {
                    lines[index] = RestoreWhitespace(lines[index], results[(index - start) / 2]);
                }
            }
            catch
            {
                work.Cancel();
                throw;
            }
        }

        private static async Task<string> TranslateLineAsync(string line, Job job, CancellationToken token)
        {
            if (Encoding.UTF8.GetByteCount(line) <= job.Service.SegmentBytes)
            {
                return await TranslateSegmentAsync(line, job, token).ConfigureAwait(false);
            }
            var chunks = new List<string>(Segments(line, job.Service.SegmentBytes));
            var jobs = new List<Task<string>>(chunks.Count);
            foreach (string chunk in chunks)
            {
                jobs.Add(TranslateChunkAsync(chunk, job, token));
            }
            return string.Concat(await Task.WhenAll(jobs).ConfigureAwait(false));
        }

        private static async Task<string> TranslateChunkAsync(string chunk, Job job, CancellationToken token)
        {
            string text = chunk.TrimEnd();
            if (text.Length == 0) return chunk;
            string translated = await TranslateSegmentAsync(text, job, token).ConfigureAwait(false);
            return translated + chunk.Substring(text.Length);
        }

        private static string RestoreWhitespace(string original, string translated)
        {
            int start = original.Length - original.TrimStart().Length;
            int end = original.TrimEnd().Length;
            return original.Substring(0, start) + translated + original.Substring(end);
        }

        private static IEnumerable<string> Segments(string input, int segmentBytes)
        {
            int start = 0;
            while (start < input.Length)
            {
                int end = start;
                int bytes = 0;
                int wordBoundary = start;
                int sentenceBoundary = start;
                while (end < input.Length)
                {
                    string element = StringInfo.GetNextTextElement(input, end);
                    int size = Encoding.UTF8.GetByteCount(element);
                    if (size > segmentBytes)
                    {
                        element = input.Substring(end, char.IsSurrogatePair(input, end) ? 2 : 1);
                        size = Encoding.UTF8.GetByteCount(element);
                    }
                    if (bytes + size > segmentBytes) break;

                    end += element.Length;
                    bytes += size;
                    if (char.IsWhiteSpace(element[0])) wordBoundary = end;
                    if ("。！？!?；;".IndexOf(element[0]) >= 0 ||
                        (element[0] == '.' && (end == input.Length || char.IsWhiteSpace(input[end]))))
                    {
                        sentenceBoundary = end;
                    }
                }

                if (end < input.Length)
                {
                    int boundary = sentenceBoundary > start ? sentenceBoundary : wordBoundary;
                    if (boundary > start)
                    {
                        end = boundary;
                        while (end < input.Length && char.IsWhiteSpace(input[end])) end++;
                    }
                }
                yield return input.Substring(start, end - start);
                start = end;
            }
        }

        private static async Task<string> TranslateSegmentAsync(string text, Job job, CancellationToken token)
        {
            bool isBaidu = job.Service.Channel == Channel.Baidu;
            if (isBaidu) await BaiduRequests.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (isBaidu)
                {
                    // The standard tier permits one request per second.
                    long delay = nextBaiduRequest - Clock.ElapsedMilliseconds;
                    if (delay > 0) await Task.Delay((int)delay, token).ConfigureAwait(false);
                }
                await Requests.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (isBaidu) nextBaiduRequest = Clock.ElapsedMilliseconds + 1050;
                    return await RequestTranslationAsync(text, job, token).ConfigureAwait(false);
                }
                finally
                {
                    Requests.Release();
                }
            }
            finally
            {
                if (isBaidu) BaiduRequests.Release();
            }
        }

        private static async Task<string> RequestTranslationAsync(string text, Job job, CancellationToken token)
        {
            var service = job.Service;
            using (var request = service.CreateRequest(text, job.SourceLanguage, job.TargetLanguage, job.Credentials))
            using (HttpResponseMessage response = await Client.SendAsync(request, token).ConfigureAwait(false))
            {
                if ((int)response.StatusCode == 429)
                {
                    throw service.TranslateError("429");
                }
                if ((int)response.StatusCode >= 500)
                {
                    response.EnsureSuccessStatusCode();
                }
                if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                {
                    throw service.TranslateError(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                }
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return service.ReadResult(json, response.StatusCode);
            }
        }
    }
}
