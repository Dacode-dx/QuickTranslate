using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace QuickTranslate
{
    internal enum Channel { MyMemory, Baidu, NiuTrans, Aliyun }

    internal sealed class ChannelCredentials
    {
        public readonly string Id;
        public readonly string Secret;

        public ChannelCredentials(string id, string secret)
        {
            Id = id;
            Secret = secret;
        }
    }

    internal sealed class TranslationService
    {
        public static readonly TranslationService[] All =
        {
            new TranslationService(Channel.MyMemory, "MyMemory", "https://api.mymemory.translated.net/get", 500, null, null),
            new TranslationService(Channel.Baidu, "百度翻译", "https://api.fanyi.baidu.com/api/trans/vip/translate", 5000, "APP ID", "密钥"),
            new TranslationService(Channel.NiuTrans, "小牛翻译", "https://api.niutrans.com/v2/text/translate", 5000, "AppID（可选）", "API Key"),
            new TranslationService(Channel.Aliyun, "阿里云翻译", "https://mt.cn-hangzhou.aliyuncs.com/", 5000, "AccessKey ID", "AccessKey Secret")
        };

        public readonly Channel Channel;
        public string Name { get; private set; }
        public readonly Uri Endpoint;
        public readonly int SegmentBytes;
        public readonly string IdLabel;
        public readonly string SecretLabel;

        private TranslationService(Channel channel, string name, string endpoint, int segmentBytes, string idLabel, string secretLabel)
        {
            Channel = channel;
            Name = name;
            Endpoint = new Uri(endpoint);
            SegmentBytes = segmentBytes;
            IdLabel = idLabel;
            SecretLabel = secretLabel;
        }

        public override string ToString()
        {
            return Name;
        }

        public HttpRequestMessage CreateRequest(string text, string source, string target, ChannelCredentials credentials)
        {
            switch (Channel)
            {
                case Channel.MyMemory:
                    return new HttpRequestMessage(HttpMethod.Get, Endpoint.AbsoluteUri + "?q=" + Uri.EscapeDataString(text) +
                        "&langpair=" + Uri.EscapeDataString(source + "|" + target));
                case Channel.Baidu:
                    return CreateBaiduRequest(text, source, target, credentials);
                case Channel.NiuTrans:
                    return CreateNiuTransRequest(text, source, target, credentials);
                case Channel.Aliyun:
                    return CreateAliyunRequest(text, source, target, credentials);
                default:
                    throw new InvalidOperationException("所选翻译渠道不可用。");
            }
        }

        private HttpRequestMessage CreateBaiduRequest(string text, string source, string target, ChannelCredentials credentials)
        {
            string salt = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0).ToString(CultureInfo.InvariantCulture);
            var fields = new Dictionary<string, string>
            {
                { "q", text }, { "from", BaiduLanguageCode(source) }, { "to", BaiduLanguageCode(target) },
                { "appid", credentials.Id }, { "salt", salt }
            };
            using (var md5 = MD5.Create())
            {
                fields.Add("sign", Hash(md5, credentials.Id + text + salt + credentials.Secret));
            }
            return new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new FormUrlEncodedContent(fields) };
        }

        private HttpRequestMessage CreateNiuTransRequest(string text, string source, string target, ChannelCredentials credentials)
        {
            string from = NiuTransLanguageCode(source);
            string to = NiuTransLanguageCode(target);
            if (string.IsNullOrEmpty(credentials.Id))
            {
                return new HttpRequestMessage(HttpMethod.Post, new Uri(Endpoint, "/NiuTransServer/translation"))
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        { "from", from }, { "to", to }, { "src_text", text }, { "apikey", credentials.Secret }
                    })
                };
            }

            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                { "apikey", credentials.Secret },
                { "appId", credentials.Id },
                { "from", from },
                { "srcText", text },
                { "timestamp", timestamp.ToString(CultureInfo.InvariantCulture) },
                { "to", to }
            };
            string canonical = string.Join("&", fields.Select(field => field.Key + "=" + field.Value));
            string authStr;
            using (var md5 = MD5.Create())
            {
                authStr = Hash(md5, canonical);
            }
            var body = new
            {
                appId = credentials.Id,
                from,
                to,
                srcText = text,
                timestamp,
                authStr
            };
            return new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json")
            };
        }

        private HttpRequestMessage CreateAliyunRequest(string text, string source, string target, ChannelCredentials credentials)
        {
            var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "FormatType", "text" },
                { "Scene", "general" },
                { "SourceLanguage", AliyunLanguageCode(source) },
                { "SourceText", text },
                { "TargetLanguage", AliyunLanguageCode(target) }
            });
            var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = body };
            request.Headers.Accept.ParseAdd("application/json");
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                { "content-type", body.Headers.ContentType.ToString() },
                { "host", Endpoint.Host },
                { "x-acs-action", "TranslateGeneral" },
                { "x-acs-date", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) },
                { "x-acs-signature-nonce", Guid.NewGuid().ToString("N") },
                { "x-acs-version", "2018-10-12" }
            };
            const string algorithm = "ACS3-HMAC-SHA256";
            string signature;
            string signedHeaders;
            using (var sha256 = SHA256.Create())
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(credentials.Secret)))
            {
                // FormUrlEncodedContent buffers the exact bytes that will be sent.
                string bodyHash = Hex(sha256.ComputeHash(body.ReadAsByteArrayAsync().GetAwaiter().GetResult()));
                headers.Add("x-acs-content-sha256", bodyHash);
                signedHeaders = string.Join(";", headers.Keys);
                string canonicalHeaders = string.Concat(headers.Select(header => header.Key + ":" + header.Value + "\n"));
                string canonicalRequest = "POST\n/\n\n" + canonicalHeaders + "\n" + signedHeaders + "\n" + bodyHash;
                signature = Hash(hmac, algorithm + "\n" + Hash(sha256, canonicalRequest));
            }
            request.Headers.Host = Endpoint.Host;
            foreach (var header in headers.Where(header => header.Key.StartsWith("x-acs-", StringComparison.Ordinal)))
            {
                request.Headers.Add(header.Key, header.Value);
            }
            request.Headers.TryAddWithoutValidation("Authorization", algorithm + " Credential=" + credentials.Id +
                ",SignedHeaders=" + signedHeaders + ",Signature=" + signature);
            return request;
        }

        public string ReadResult(string json, HttpStatusCode status)
        {
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            string translation;
            if (Channel == Channel.Baidu)
            {
                string error = StringValue(data, "error_code");
                if (!string.IsNullOrEmpty(error) && error != "52000") throw TranslateError(error);
                var items = Value(data, "trans_result") as IList;
                translation = items == null ? null : string.Join("\n", items.Cast<object>().Select(
                    item => StringValue(item as Dictionary<string, object>, "dst")));
            }
            else if (Channel == Channel.NiuTrans)
            {
                string error = StringValue(data, "errorCode");
                if (string.IsNullOrEmpty(error)) error = StringValue(data, "error_code");
                if (!string.IsNullOrEmpty(error) && error != "0") throw TranslateError(error);
                translation = StringValue(data, "tgtText");
                if (string.IsNullOrEmpty(translation)) translation = StringValue(data, "tgt_text");
            }
            else if (Channel == Channel.Aliyun)
            {
                data = Value(data, "TranslateGeneralResponse") as Dictionary<string, object> ?? data;
                string code = StringValue(data, "Code");
                if (!string.IsNullOrEmpty(code) && code != "200") throw TranslateError(code);
                translation = StringValue(Value(data, "Data") as Dictionary<string, object>, "Translated");
            }
            else
            {
                if (true.Equals(Value(data, "quotaFinished"))) throw TranslateError("429");
                string error = StringValue(data, "responseStatus");
                if (error != "200") throw TranslateError(error);
                translation = WebUtility.HtmlDecode(StringValue(Value(data, "responseData")
                    as Dictionary<string, object>, "translatedText"));
            }
            if ((int)status >= 400) throw TranslateError(((int)status).ToString(CultureInfo.InvariantCulture));
            if (string.IsNullOrWhiteSpace(translation)) throw new InvalidOperationException(Name + "没有返回译文。");
            return translation;
        }

        public InvalidOperationException TranslateError(string code)
        {
            code = code ?? "";
            string message;
            if (code == "429" || (Channel == Channel.Baidu && (code == "54003" || code == "54004")) ||
                (Channel == Channel.NiuTrans && code == "10001") ||
                (Channel == Channel.Aliyun && code.StartsWith("Throttling", StringComparison.Ordinal)))
            {
                message = "的请求频率或额度已达上限。";
            }
            else if (Channel == Channel.NiuTrans && code == "13001")
            {
                message = "请求被拒绝，请检查 API Key、文本 API 开通状态和剩余额度。";
            }
            else if (Channel == Channel.NiuTrans && code == "20001")
            {
                message = "鉴权失败，请核对 AppID 和 API Key。使用单密钥接口时请留空 AppID。";
            }
            else if (Channel == Channel.Aliyun && (code == "10010" || code == "10013"))
            {
                message = "的机器翻译服务尚未开通或账户欠费。";
            }
            else if (code == "401" || code == "403" ||
                (Channel == Channel.Baidu && (code == "52003" || code == "54001" || code == "58000")) ||
                (Channel == Channel.Aliyun && (code.StartsWith("InvalidAccessKey", StringComparison.Ordinal) ||
                    code.StartsWith("Signature", StringComparison.Ordinal) || code.StartsWith("Forbidden", StringComparison.Ordinal) ||
                    code == "10009")))
            {
                message = "鉴权失败，请检查渠道设置和服务权限。";
            }
            else
            {
                message = string.IsNullOrEmpty(code) ? "暂时无法处理这段文字。" : "返回错误（" + code + "）。";
            }
            return new InvalidOperationException(Name + message);
        }

        private static string BaiduLanguageCode(string code)
        {
            if (code == "zh-CN") return "zh";
            if (code == "zh-TW") return "cht";
            string primary = code.Split('-')[0];
            string mapped;
            return BaiduCodes.TryGetValue(primary, out mapped) ? mapped : primary;
        }

        private static string NiuTransLanguageCode(string code)
        {
            if (code == "zh-TW") return "cht";
            string primary = code.Split('-')[0];
            if (primary == "tl") return "fil";
            if (primary == "ka") return "jy";
            return primary;
        }

        private static string AliyunLanguageCode(string code)
        {
            return code == "zh-TW" ? "zh-tw" : code.Split('-')[0];
        }

        private static readonly Dictionary<string, string> BaiduCodes = new Dictionary<string, string>
        {
            { "ar", "ara" }, { "bg", "bul" }, { "da", "dan" }, { "et", "est" }, { "fi", "fin" },
            { "fr", "fra" }, { "he", "heb" }, { "ja", "jp" }, { "ko", "kor" }, { "nl", "nl" },
            { "no", "nor" }, { "pt", "pt" }, { "ro", "rom" }, { "sl", "slo" }, { "es", "spa" },
            { "sv", "swe" }, { "vi", "vie" }
        };

        private static string Hash(HashAlgorithm algorithm, string input)
        {
            return Hex(algorithm.ComputeHash(Encoding.UTF8.GetBytes(input)));
        }

        private static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        private static object Value(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        private static string StringValue(Dictionary<string, object> data, string key)
        {
            return Convert.ToString(Value(data, key), CultureInfo.InvariantCulture);
        }

    }
}
