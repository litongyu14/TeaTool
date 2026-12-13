// Providers.cs —— 翻译引擎（8 个服务商 + 签名算法）
//
// 严格对照 teatool.py：
//   * 第 55-105 行   PROVIDERS 静态表
//   * 第 739-933 行  QuotaError / ApiError / _get_json / 各引擎实现
//   * 第 2733-2746 行 provider_payload()
//
// 所有摘要 / HMAC 一律按 UTF-8 字节计算，保证与 Python hashlib / hmac 逐字节一致。

using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TeaTool.Core;

/// <summary>服务商元数据（对应 Python PROVIDERS 的一个值）。</summary>
public sealed record ProviderInfo(
    string Name,               // 服务商显示名
    string Base,               // 接口基址（官方免费额度类服务为空串）
    IReadOnlyList<string> Models,
    string Env,                // 读取 Key 的环境变量名
    bool Free,                 // 是否免费接口
    string CustomApi,          // 官方接口标识：baidu / youdao / tencent
    string KeyHint);

/// <summary>供前端（WPF）动态生成服务商下拉框的载荷，字段与 Python provider_payload() 一致。</summary>
public sealed class ProviderPayload
{
    public string Name = "";
    public string Base = "";
    public List<string> Models = new();
    public bool Free;
    public string CustomApi = "";
    public string KeyHint = "";
    public string Env = "";
}

/// <summary>免费额度耗尽 / 引擎不可继续使用（对应 Python QuotaError）。</summary>
public sealed class QuotaException : Exception
{
    public QuotaException(string message) : base(message) { }
}

/// <summary>接口返回错误（对应 Python ApiError）。</summary>
public sealed class ApiException : Exception
{
    public ApiException(string message) : base(message) { }
    public ApiException(string message, Exception? inner) : base(message, inner) { }
}

/// <summary>静态 HTTP 客户端，全进程共用，避免连接耗尽。</summary>
public static class Http_
{
    /// <summary>Python 版 USER_AGENT。</summary>
    public const string UserAgent = "teatool/2.3";

    private static readonly Lazy<HttpClient> LazyClient = new(() =>
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler);
        // 不设全局超时：每条请求各自用 CancellationToken 控制（对应 Python urlopen(timeout=...)）
        client.Timeout = Timeout.InfiniteTimeSpan;
        try { client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent); }
        catch (FormatException) { /* 忽略：个别 UA 不允许附加时不影响其余请求头 */ }
        return client;
    });

    public static HttpClient Client => LazyClient.Value;

    /// <summary>
    /// 类似 urllib.request.urlopen：超时抛 <see cref="TimeoutException"/>，
    /// 非 2xx 抛 <see cref="ApiException"/>（携带 HTTP 状态码）。
    /// </summary>
    public static async Task<byte[]> SendBytesAsync(
        HttpRequestMessage request, double timeout, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > 0)
        {
            linked.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, timeout * 1000.0)));
        }
        HttpResponseMessage resp;
        try
        {
            resp = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                              .ConfigureAwait(false);
            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var body = "";
                    try
                    {
                        var raw = await resp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                        body = Encoding.UTF8.GetString(raw);
                    }
                    catch { /* 读取错误体失败不影响抛错 */ }
                    if (body.Length > 300) body = body.Substring(0, 300);
                    throw new ApiException(
                        $"HTTP {(int)resp.StatusCode} {(resp.ReasonPhrase ?? "")}".TrimEnd() +
                        (body.Length > 0 ? "：" + body.Trim() : ""));
                }
                return await resp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 超时（调用方取消不算超时）
            throw new TimeoutException("请求超时");
        }
    }

    /// <summary>对应 Python _get_json()：取回 UTF-8 JSON 并解析。data 为 null 表示 GET。</summary>
    public static async Task<JsonNode?> GetJsonAsync(
        string url,
        byte[]? data = null,
        IDictionary<string, string>? headers = null,
        double timeout = 20,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(data is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (data is not null)
        {
            req.Content = new ByteArrayContent(data);
        }
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                // Content-Type 属于内容头，其余属于请求头；两处都尝试，与 urllib 的宽松行为一致
                if (!req.Headers.TryAddWithoutValidation(kv.Key, kv.Value))
                {
                    req.Content ??= new ByteArrayContent(Array.Empty<byte>());
                    req.Content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
        }
        var bytes = await SendBytesAsync(req, timeout, ct).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(bytes);
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException exc)
        {
            throw new ApiException("响应不是合法 JSON", exc);
        }
    }
}

/// <summary>翻译引擎集合：字段与 Python 同名函数一一对应。</summary>
public static class Providers
{
    /// <summary>默认请求超时（秒），与 Python 各函数默认参数一致。</summary>
    public const double DefaultTimeout = 20;

    // ---------------------------------------------------------------- 服务商表

    // 顺序必须与 Python PROVIDERS 插入顺序一致（前端按此顺序渲染）
    private static readonly List<ProviderInfo> _providers = new()
    {
        new ProviderInfo(
            "DeepSeek",
            "https://api.deepseek.com",
            new[] { "deepseek-chat", "deepseek-reasoner" },
            "DEEPSEEK_API_KEY", false, "", ""),
        new ProviderInfo(
            "通义千问",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            new[] { "qwen-plus", "qwen-max", "qwen-turbo", "qwen-long" },
            "DASHSCOPE_API_KEY", false, "", ""),
        new ProviderInfo(
            "Kimi",
            "https://api.moonshot.cn/v1",
            new[] { "kimi-k2-turbo-preview", "kimi-k2-0905-preview",
                    "moonshot-v1-128k", "moonshot-v1-32k", "moonshot-v1-8k" },
            "MOONSHOT_API_KEY", false, "", ""),
        new ProviderInfo(
            "腾讯元宝",
            "https://tokenhub.tencentmaas.com/v1",
            new[] { "hy4-flash", "hy4", "hy3" },
            "HUNYUAN_API_KEY", false, "", ""),
        new ProviderInfo(
            "免费接口",
            "",
            new[] { "自动（全部引擎）", "MyMemory", "Google", "Lingva",
                    "SimplyTranslate", "自定义接口" },
            "", true, "", ""),
        new ProviderInfo(
            "百度翻译",
            "",
            new[] { "通用文本翻译" },
            "BAIDU_TRANSLATE_KEY", false, "baidu",
            "Key 格式：APPID:密钥（百度翻译开放平台免费额度）"),
        new ProviderInfo(
            "有道翻译",
            "",
            new[] { "general" },
            "YOUDAO_KEY", false, "youdao",
            "Key 格式：应用ID:应用密钥（有道智云免费额度）"),
        new ProviderInfo(
            "腾讯云翻译",
            "",
            new[] { "TextTranslate" },
            "TENCENT_TMT_KEY", false, "tencent",
            "Key 格式：SecretId:SecretKey（腾讯云机器翻译免费额度）"),
    };

    /// <summary>全部服务商（保持声明顺序）。</summary>
    public static IReadOnlyList<ProviderInfo> All => _providers;

    /// <summary>按名称取服务商；不存在返回 null。</summary>
    public static ProviderInfo? Get(string? name)
    {
        if (name is null) return null;
        foreach (var p in _providers)
        {
            if (p.Name == name) return p;
        }
        return null;
    }

    /// <summary>对应 Python provider_payload()：输出给前端的服务商元数据。</summary>
    public static List<ProviderPayload> ProviderPayload()
    {
        var items = new List<ProviderPayload>(_providers.Count);
        foreach (var p in _providers)
        {
            items.Add(new ProviderPayload
            {
                Name = p.Name,
                Base = p.Base,
                Models = new List<string>(p.Models),
                Free = p.Free,
                CustomApi = p.CustomApi,
                KeyHint = p.KeyHint,
                Env = p.Env,
            });
        }
        return items;
    }

    /// <summary>对应 Python provider_payload()，直接产出 JSON 数组字符串（保留键序）。</summary>
    public static string ProviderPayloadJson(bool indented = false)
    {
        var arr = new JsonArray();
        foreach (var item in ProviderPayload())
        {
            var models = new JsonArray();
            foreach (var m in item.Models) models.Add(m);
            var obj = new JsonObject
            {
                ["name"] = item.Name,
                ["base"] = item.Base,
                ["models"] = models,
                ["free"] = item.Free,
                ["customApi"] = item.CustomApi,
                ["keyHint"] = item.KeyHint,
                ["env"] = item.Env,
            };
            arr.Add(obj);
        }
        var opts = new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            // .NET 8 下必须显式指定解析器，否则 ToJsonString(options) 会抛
            // "must specify a TypeInfoResolver setting"
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        return arr.ToJsonString(opts);
    }

    // ---------------------------------------------------------------- 免费引擎

    /// <summary>MyMemory 免费翻译接口（无需 Key，匿名每日额度有限）。返回 (译文, 状态码)。</summary>
    public static async Task<(string Translated, int Status)> MyMemoryTranslateAsync(
        string text, double timeout = DefaultTimeout, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("q", text),
            new("langpair", "en|zh-CN"),
        };
        var email = (Environment.GetEnvironmentVariable("MYMEMORY_EMAIL") ?? "").Trim();
        if (email.Length > 0)
        {
            query.Add(new("de", email));
        }
        var url = "https://api.mymemory.translated.net/get?" + PyUrlEncode(query);
        var data = await Http_.GetJsonAsync(url, null, new Dictionary<string, string>
        {
            ["Accept"] = "application/json",
            ["User-Agent"] = Http_.UserAgent,
        }, timeout, ct).ConfigureAwait(false);

        var translated = PyStr(ObjGet(data, "responseData") is JsonObject rd ? ObjGet(rd, "translatedText") : null)
                             .Trim();
        int status;
        var rawStatus = ObjGet(data, "responseStatus");
        try
        {
            status = ToInt32Or(rawStatus, 200);
        }
        catch
        {
            status = 200;
        }
        return (translated, status);
    }

    /// <summary>Google 免费 gtx 接口（无需 Key；部分地区不可访问）。</summary>
    public static async Task<string> GoogleTranslateAsync(
        string text, double timeout = 8, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("client", "gtx"),
            new("sl", "en"),
            new("tl", "zh-CN"),
            new("dt", "t"),
            new("q", text),
        };
        var data = await Http_.GetJsonAsync(
            "https://translate.googleapis.com/translate_a/single?" + PyUrlEncode(query),
            null, new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" },
            timeout, ct).ConfigureAwait(false);

        var parts = new StringBuilder();
        if (data is JsonArray outer && outer.Count > 0)
        {
            foreach (var seg in outer)
            {
                if (seg is JsonArray segArr && segArr.Count > 0 && IsPyTruthy(segArr[0]))
                {
                    parts.Append(PyStr(segArr[0]));
                }
            }
        }
        var trans = parts.ToString().Trim();
        if (trans.Length == 0)
        {
            throw new ApiException("Google 返回为空");
        }
        return trans;
    }

    /// <summary>Lingva 实例（依次尝试两个公共节点）。</summary>
    public static readonly IReadOnlyList<string> LingvaHosts = new[] { "lingva.ml", "lingva.garudalinux.org" };

    /// <summary>Lingva 免费翻译；两个节点都失败时抛异常。</summary>
    public static async Task<string> LingvaTranslateAsync(
        string text, double timeout = 8, CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var host in LingvaHosts)
        {
            try
            {
                // Python 用 urllib.parse.quote(text)：仅保留 / 不转义，空格编码为 %20
                var url = string.Format(
                    CultureInfo.InvariantCulture, "https://{0}/api/v1/en/zh/{1}",
                    host, PyQuote(text, safe: "/"));
                var data = await Http_.GetJsonAsync(url, null,
                    new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" },
                    timeout, ct).ConfigureAwait(false);
                var trans = PyStr(ObjGet(data, "translation")).Trim();
                if (trans.Length > 0)
                {
                    return trans;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exc)
            {
                last = exc;
            }
        }
        throw new ApiException("Lingva 不可用：" + PyExceptionStr(last));
    }

    /// <summary>SimplyTranslate 免费接口。</summary>
    public static async Task<string> SimplyTranslateAsync(
        string text, double timeout = 10, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("engine", "google"),
            new("from", "en"),
            new("to", "zh-CN"),
            new("text", text),
        };
        var data = await Http_.GetJsonAsync(
            "https://simplytranslate.org/api/translate/?" + PyUrlEncode(query),
            null,
            new Dictionary<string, string>
            {
                ["User-Agent"] = "Mozilla/5.0",
                ["Accept"] = "application/json",
            },
            timeout, ct).ConfigureAwait(false);
        // Python: data.get("translated-text") or data.get("translated_text") or ""
        var first = ObjGet(data, "translated-text");
        var trans = PyStr(IsPyTruthy(first) ? first : ObjGet(data, "translated_text")).Trim();
        if (trans.Length == 0)
        {
            throw new ApiException("SimplyTranslate 返回为空");
        }
        return trans;
    }

    /// <summary>自定义接口：URL 模板（含 {text} 占位）+ 点分字段路径。</summary>
    public static async Task<string> CustomTranslateAsync(
        string text, string urlTemplate, string field = "translation",
        double timeout = 15, CancellationToken ct = default)
    {
        // Python: urllib.parse.quote(text, safe="") —— 完全转义，空格为 %20
        var url = urlTemplate.Replace("{text}", PyQuote(text, safe: ""), StringComparison.Ordinal);
        var data = await Http_.GetJsonAsync(url, null, new Dictionary<string, string>
        {
            ["User-Agent"] = "Mozilla/5.0",
            ["Accept"] = "application/json",
        }, timeout, ct).ConfigureAwait(false);

        JsonNode? value = data;
        var path = string.IsNullOrEmpty(field) ? "translation" : field;
        foreach (var part in path.Split('.'))
        {
            if (part.Length == 0)
            {
                continue;
            }
            if (value is JsonArray arr)
            {
                if (!int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var idx))
                {
                    throw new ApiException("响应字段路径不正确：" + field);
                }
                if (idx < 0) idx += arr.Count;       // 与 Python 列表负下标一致
                if (idx < 0 || idx >= arr.Count)
                {
                    throw new ApiException("响应字段路径不正确：" + field);
                }
                value = arr[idx];
            }
            else if (value is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(part, out value))
                {
                    throw new ApiException("响应字段路径不正确：" + field);
                }
            }
            else
            {
                throw new ApiException("响应字段路径不正确：" + field);
            }
        }
        return PyStr(value).Trim();
    }

    /// <summary>正则：^(.*?)\s*\[([^\]]*)\]\s*$ —— 与 Python re.match 等价（. 不匹配换行）。</summary>
    private static readonly Regex SourceSuffixRe =
        new(@"^(?<head>.*?)\s*\[(?<inner>[^\]]*)\]\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>MyMemory 无匹配时会在译文后追加 [原文]，这里去掉。</summary>
    public static string StripSourceSuffix(string src, string? dst)
    {
        dst ??= "";
        // Python: re.match(r"^(.*?)\s*\[([^\]]*)\]\s*$", dst or "")
        // CPython 的 . 默认不匹配 \n，因此含换行的译文不会被匹配；这里逐个匹配起始位置前
        // 先检查换行，保证与 Python 行为一致（. 使用 Singleline 以便整个尾部能匹配）。
        if (dst.IndexOf('\n') >= 0)
        {
            // 第一组 (.*?) 不含换行：只有当换行出现在 [ 之后（属于 []]* 之外）时才可能匹配
            var nl = dst.IndexOf('\n');
            var open = dst.IndexOf('[');
            if (open < 0 || open > nl)
            {
                return dst;
            }
        }
        var m = SourceSuffixRe.Match(dst);
        if (m.Success && m.Index == 0)
        {
            var inner = NormText(m.Groups["inner"].Value);
            if (inner.Length > 0 && NormText(src).Contains(inner, StringComparison.Ordinal))
            {
                return m.Groups["head"].Value.Trim();
            }
        }
        return dst;
    }

    /// <summary>对应 Python norm_text()：空白折叠为单个空格 + 首尾去空白 + casefold。</summary>
    public static string NormText(string? value)
    {
        var collapsed = WhitespaceRe.Replace((value ?? "").Trim(), " ");
        // 简化 casefold：先小写，再处理常见的 casefold 扩展（ß→ss、ſ→s、ﬁ 连字等）
        var lower = collapsed.ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
        {
            switch (ch)
            {
                case 'ß': sb.Append("ss"); break;
                case 'ſ': sb.Append('s'); break;
                case 'ﬀ': sb.Append("ff"); break;
                case 'ﬁ': sb.Append("fi"); break;
                case 'ﬂ': sb.Append("fl"); break;
                case 'ﬃ': sb.Append("ffi"); break;
                case 'ﬄ': sb.Append("ffl"); break;
                case 'ﬅ': sb.Append("st"); break;
                case 'ﬆ': sb.Append("st"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    private static readonly Regex WhitespaceRe =
        new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>MyMemory 引擎：清理 [原文] 后缀，并在额度用尽时抛 <see cref="QuotaException"/>。</summary>
    public static async Task<string> MyMemoryEngineAsync(
        string text, double timeout = DefaultTimeout, CancellationToken ct = default)
    {
        var (trans, status) = await MyMemoryTranslateAsync(text, timeout, ct).ConfigureAwait(false);
        if (trans.Length > 0)
        {
            trans = StripSourceSuffix(text, trans);
        }
        if (status >= 400 || trans.ToUpperInvariant().Contains("MYMEMORY WARNING", StringComparison.Ordinal))
        {
            throw new QuotaException("MyMemory 每日免费额度已用尽");
        }
        return trans;
    }

    /// <summary>对应 Python _free_engines()：按模型名选出要尝试的免费引擎。</summary>
    public static List<(string Name, Func<string, CancellationToken, Task<string>> Func)> FreeEngines(
        string? model, string? customUrl, string? customField)
    {
        var engines = new List<(string Name, Func<string, CancellationToken, Task<string>> Func)>
        {
            ("MyMemory", (t, c) => MyMemoryEngineAsync(t, DefaultTimeout, c)),
            ("Google", (t, c) => GoogleTranslateAsync(t, 8, c)),
            ("Lingva", (t, c) => LingvaTranslateAsync(t, 8, c)),
            ("SimplyTranslate", (t, c) => SimplyTranslateAsync(t, 10, c)),
        };
        (string Name, Func<string, CancellationToken, Task<string>> Func)? customEngine = null;
        var url = customUrl ?? "";
        if (url.Length > 0 && url.Contains("{text}", StringComparison.Ordinal))
        {
            var field = string.IsNullOrEmpty(customField) ? "translation" : customField;
            customEngine = ("自定义接口", (t, c) => CustomTranslateAsync(t, url, field, 15, c));
        }
        var m = model ?? "";
        if (m.StartsWith("自定义", StringComparison.Ordinal))
        {
            return customEngine is { } ce ? new List<(string, Func<string, CancellationToken, Task<string>>)> { (ce.Name, ce.Func) } : new();
        }
        if (m.StartsWith("自动", StringComparison.Ordinal))
        {
            if (customEngine is { } ce2) engines.Add((ce2.Name, ce2.Func));
            return engines;
        }
        var picked = engines.Where(e => e.Name == m).ToList();
        if (customEngine is { } ce3 && ce3.Name == m)
        {
            picked.Add((ce3.Name, ce3.Func));
        }
        return picked.Count > 0 ? picked : engines;
    }

    // ---------------------------------------------------------------- 官方接口

    /// <summary>对应 Python split_credentials()：依次尝试 ":" "：" "," 三种分隔符。</summary>
    public static (string First, string Second)? SplitCredentials(string? key)
    {
        if (key is null) return null;
        foreach (var sep in new[] { ":", "：", "," })
        {
            var at = key.IndexOf(sep, StringComparison.Ordinal);
            if (at >= 0)
            {
                var first = key.Substring(0, at);
                var second = key.Substring(at + sep.Length);
                if (first.Trim().Length > 0 && second.Trim().Length > 0)
                {
                    return (first.Trim(), second.Trim());
                }
            }
        }
        return null;
    }

    /// <summary>百度翻译 salt：random.randint(32768, 65536)，两者都包含。</summary>
    public static string NextBaiduSalt(out int value)
    {
        value = Random.Shared.Next(32768, 65536 + 1);   // Next 上界不含，故 +1
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>百度翻译签名：md5(appid + text + salt + secret) 小写十六进制。</summary>
    public static string BaiduSign(string appid, string text, string salt, string secret)
    {
        return Md5Hex(appid + text + salt + secret);
    }

    /// <summary>百度翻译（通用文本翻译）。</summary>
    public static async Task<string> BaiduTranslateAsync(
        string text, string appid, string secret,
        double timeout = DefaultTimeout, CancellationToken ct = default,
        string? saltOverride = null)
    {
        var salt = saltOverride ?? NextBaiduSalt(out _);
        var sign = BaiduSign(appid, text, salt, secret);
        var body = PyUrlEncodeBytes(new List<KeyValuePair<string, string>>
        {
            new("q", text),
            new("from", "en"),
            new("to", "zh"),
            new("appid", appid),
            new("salt", salt),
            new("sign", sign),
        });
        var data = await Http_.GetJsonAsync(
            "https://fanyi-api.baidu.com/api/trans/vip/translate", body,
            new Dictionary<string, string>
            {
                ["User-Agent"] = Http_.UserAgent,
                ["Content-Type"] = "application/x-www-form-urlencoded",
            },
            timeout, ct).ConfigureAwait(false);

        var errCode = ObjGet(data, "error_code");
        if (IsPyTruthy(errCode))
        {
            throw new ApiException($"百度翻译错误 {PyStr(errCode)}：{PyStr(ObjGet(data, "error_msg"))}");
        }
        var sb = new StringBuilder();
        if (ObjGet(data, "trans_result") is JsonArray results)
        {
            foreach (var item in results)
            {
                var dst = ObjGet(item, "dst");
                sb.Append(IsPyTruthy(dst) ? PyStr(dst) : "");
            }
        }
        return sb.ToString();
    }

    /// <summary>有道 sign_input：长度 &lt;= 20 用原文，否则前 10 字符 + 长度 + 后 10 字符（按字符计，不是字节）。</summary>
    public static string YoudaoSignInput(string text)
    {
        // Python len(str) 按 Unicode 码点计数；C# string.Length 按 UTF-16 单元。
        // 为保证一致，按码点切分。
        var (cnt, cps) = StrRunes(text);
        if (cnt <= 20)
        {
            return text;
        }
        var head = string.Concat(cps.Take(10).Select(r => r.ToString()));
        var tail = string.Concat(cps.Skip(cnt - 10).Select(r => r.ToString()));
        return head + cnt.ToString(CultureInfo.InvariantCulture) + tail;
    }

    /// <summary>有道 v3 签名：sha256(appKey + sign_input + salt + curtime + appSecret) 小写十六进制。</summary>
    public static string YoudaoSign(string appKey, string text, string salt, string curtime, string appSecret)
    {
        return Sha256Hex(appKey + YoudaoSignInput(text) + salt + curtime + appSecret);
    }

    /// <summary>有道翻译（v3 签名）。</summary>
    public static async Task<string> YoudaoTranslateAsync(
        string text, string appKey, string appSecret,
        double timeout = DefaultTimeout, CancellationToken ct = default,
        string? saltOverride = null, string? curTimeOverride = null)
    {
        var salt = saltOverride ?? Guid.NewGuid().ToString("D").ToLowerInvariant();
        var curtime = curTimeOverride ??
                      ((long)Math.Floor((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0)))
                      .ToString(CultureInfo.InvariantCulture);
        var sign = YoudaoSign(appKey, text, salt, curtime, appSecret);
        var body = PyUrlEncodeBytes(new List<KeyValuePair<string, string>>
        {
            new("q", text),
            new("from", "en"),
            new("to", "zh-CHS"),
            new("appKey", appKey),
            new("salt", salt),
            new("sign", sign),
            new("signType", "v3"),
            new("curtime", curtime),
        });
        var data = await Http_.GetJsonAsync(
            "https://openapi.youdao.com/api", body,
            new Dictionary<string, string>
            {
                ["User-Agent"] = Http_.UserAgent,
                ["Content-Type"] = "application/x-www-form-urlencoded",
            },
            timeout, ct).ConfigureAwait(false);

        var errCode = ObjGet(data, "errorCode");
        var errText = errCode is null ? "0" : PyStr(errCode);
        if (errText != "0")
        {
            throw new ApiException("有道翻译错误 " + errText);
        }
        var sb = new StringBuilder();
        if (ObjGet(data, "translation") is JsonArray arr)
        {
            foreach (var item in arr)
            {
                sb.Append(IsPyTruthy(item) ? PyStr(item) : "");
            }
        }
        return sb.ToString();
    }

    /// <summary>腾讯云请求的中间量（便于自测与 Python 逐字符比对）。</summary>
    public sealed class TencentSign
    {
        public string Payload = "";
        public long Timestamp;
        public string Date = "";
        public string ContentType = "";
        public string CanonicalHeaders = "";
        public string SignedHeaders = "";
        public string HashedPayload = "";
        public string CanonicalRequest = "";
        public string Scope = "";
        public string StringToSign = "";
        public string Signature = "";
        public string Authorization = "";
    }

    /// <summary>腾讯云服务常量。</summary>
    public const string TencentHost = "tmt.tencentcloudapi.com";
    public const string TencentService = "tmt";
    public const string TencentAction = "TextTranslate";
    public const string TencentVersion = "2018-03-21";
    public const string TencentDefaultRegion = "ap-guangzhou";

    private static readonly JsonSerializerOptions PyJsonDumpOptions = new()
    {
        // 复刻 Python json.dumps 默认格式：分隔符 ", " 与 ": "，非 ASCII 不转义
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>
    /// 复刻 Python json.dumps({...}) 的默认行为：键序按插入顺序，分隔符为 ", " 与 ": "，
    /// 非 ASCII 字符转义为 \\uXXXX（ensure_ascii=True 是 Python 默认值；
    /// teatool.py 的 tencent_translate() 没有传 ensure_ascii=False，因此必须转义）。
    /// </summary>
    public static string PyJsonDumps(JsonObject obj)
    {
        // System.Text.Json 的紧凑格式是 "," 与 ":"，这里把分隔符替换成 Python 的 ", " 与 ": "。
        // 为避免误伤字符串内容，手工序列化对象（仅处理本类需要的 字符串/整数 值）。
        var sb = new StringBuilder();
        sb.Append('{');
        var first = true;
        foreach (var kv in obj)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append('"').Append(EscapeJsonString(kv.Key, ensureAscii: true)).Append("\": ");
            var node = kv.Value;
            switch (node)
            {
                case null:
                    sb.Append("null");
                    break;
                case JsonValue v:
                    if (v.TryGetValue<string>(out var s))
                    {
                        // ensure_ascii=True：非 ASCII 与控制字符转义为 \\uXXXX（小写十六进制）
                        sb.Append('"').Append(EscapeJsonString(s, ensureAscii: true)).Append('"');
                    }
                    else
                    {
                        sb.Append(v.ToJsonString(PyJsonDumpOptions));
                    }
                    break;
                default:
                    sb.Append(node.ToJsonString(PyJsonDumpOptions));
                    break;
            }
        }
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// 腾讯云 TC3-HMAC-SHA256 签名（纯函数，便于逐字节比对）。
    /// timestamp 为 Unix 秒；date 取 UTC 日期。
    /// </summary>
    public static TencentSign TencentBuildSign(
        string text, string secretId, string secretKey, long timestamp, string region = TencentDefaultRegion)
    {
        var payloadObj = new JsonObject
        {
            ["SourceText"] = text,
            ["Source"] = "en",
            ["Target"] = "zh",
            ["ProjectId"] = 0,
        };
        var payload = PyJsonDumps(payloadObj);
        var date = DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime
                       .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string contentType = "application/json; charset=utf-8";
        var canonicalHeaders = "content-type:" + contentType + "\nhost:" + TencentHost + "\n";
        const string signedHeaders = "content-type;host";
        var hashedPayload = Sha256Hex(payload);
        // Python: "POST\n/\n\n%s\n%s\n%s" % (canonical_headers, signed_headers, hashed_payload)
        // canonical_headers 本身以 \n 结尾，因此 / 之后共有两个连续换行
        var canonicalRequest = "POST\n/\n\n" + canonicalHeaders + "\n" + signedHeaders + "\n" + hashedPayload;
        var scope = date + "/" + TencentService + "/tc3_request";
        var stringToSign = "TC3-HMAC-SHA256\n" + timestamp.ToString(CultureInfo.InvariantCulture) + "\n" +
                           scope + "\n" + Sha256Hex(canonicalRequest);

        var kDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        var kService = HmacSha256(kDate, TencentService);
        var kSigning = HmacSha256(kService, "tc3_request");
        var signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();
        var authorization = $"TC3-HMAC-SHA256 Credential={secretId}/{scope}, " +
                            $"SignedHeaders={signedHeaders}, Signature={signature}";

        return new TencentSign
        {
            Payload = payload,
            Timestamp = timestamp,
            Date = date,
            ContentType = contentType,
            CanonicalHeaders = canonicalHeaders,
            SignedHeaders = signedHeaders,
            HashedPayload = hashedPayload,
            CanonicalRequest = canonicalRequest,
            Scope = scope,
            StringToSign = stringToSign,
            Signature = signature,
            Authorization = authorization,
        };
    }

    /// <summary>腾讯云机器翻译 TextTranslate。</summary>
    public static async Task<string> TencentTranslateAsync(
        string text, string secretId, string secretKey,
        string region = TencentDefaultRegion,
        double timeout = DefaultTimeout, CancellationToken ct = default,
        long? timestampOverride = null)
    {
        if (string.IsNullOrEmpty(region)) region = TencentDefaultRegion;
        var timestamp = timestampOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var s = TencentBuildSign(text, secretId, secretKey, timestamp, region);

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = s.Authorization,
            ["Content-Type"] = s.ContentType,
            ["X-TC-Action"] = TencentAction,
            ["X-TC-Version"] = TencentVersion,
            ["X-TC-Timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture),
            ["X-TC-Region"] = region,
            ["User-Agent"] = Http_.UserAgent,
        };
        var data = await Http_.GetJsonAsync(
            "https://" + TencentHost + "/", Encoding.UTF8.GetBytes(s.Payload), headers,
            timeout, ct).ConfigureAwait(false);

        var response = ObjGet(data, "Response");
        var err = ObjGet(response, "Error");
        if (IsPyTruthy(err))
        {
            throw new ApiException("腾讯云翻译错误：" + PyStr(ObjGet(err, "Message")));
        }
        return PyStr(ObjGet(response, "TargetText")).Trim();
    }

    /// <summary>官方接口分发（对应 Python _official_translate 里的 func 选择）。</summary>
    public static async Task<string> OfficialTranslateAsync(
        string text, string kind, string first, string second,
        string region = TencentDefaultRegion, double timeout = DefaultTimeout,
        CancellationToken ct = default)
    {
        return kind switch
        {
            "baidu" => await BaiduTranslateAsync(text, first, second, timeout, ct).ConfigureAwait(false),
            "youdao" => await YoudaoTranslateAsync(text, first, second, timeout, ct).ConfigureAwait(false),
            _ => await TencentTranslateAsync(text, first, second, region, timeout, ct).ConfigureAwait(false),
        };
    }

    // ---------------------------------------------------------------- 工具函数

    /// <summary>Python str.strip()（默认空白，含 \x1c-\x1f 等）。</summary>
    public static string PyStrip(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int start = 0, end = s.Length;
        while (start < end && IsPyWhitespace(s[start])) start++;
        while (end > start && IsPyWhitespace(s[end - 1])) end--;
        return s.Substring(start, end - start);
    }

    private static bool IsPyWhitespace(char c)
    {
        return char.IsWhiteSpace(c) || (c >= '\x1c' && c <= '\x1f');
    }

    /// <summary>str(value)：None → "None"，True → "True"，数字按 Python 习惯输出。</summary>
    public static string PyStr(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "None";
            case JsonValue v:
                if (v.TryGetValue<string>(out var s)) return s;
                if (v.TryGetValue<bool>(out var b)) return b ? "True" : "False";
                var raw = v.ToJsonString();
                return raw;
            default:
                return node.ToJsonString();
        }
    }

    /// <summary>Python 真值判断（None/False/""/0/[]/{} 为假）。</summary>
    public static bool IsPyTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonArray arr:
                return arr.Count > 0;
            case JsonObject obj:
                return obj.Count > 0;
            case JsonValue v:
                if (v.TryGetValue<string>(out var s)) return s.Length > 0;
                if (v.TryGetValue<bool>(out var b)) return b;
                var raw = v.ToJsonString();
                return raw != "0" && raw != "0.0" && raw != "-0.0" && raw != "0.00";
            default:
                return true;
        }
    }

    /// <summary>取字典字段（非字典返回 null），对应 Python dict.get(key)。</summary>
    private static JsonNode? ObjGet(JsonNode? node, string key)
    {
        if (node is JsonObject obj && obj.TryGetPropertyValue(key, out var val)) return val;
        return null;
    }

    private static int ToInt32Or(JsonNode? node, int fallback)
    {
        if (node is null) return fallback;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            var raw = v.ToJsonString();
            if (int.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                return (int)Math.Truncate((double)d);
            }
        }
        return fallback;
    }

    private static string PyExceptionStr(Exception? exc)
    {
        if (exc is null) return "None";
        if (exc is ApiException or QuotaException) return exc.Message;
        // Python 的 RuntimeError/URLError 等 str() 就是消息；超时器输出“请求超时”
        return string.IsNullOrEmpty(exc.Message) ? exc.GetType().Name : exc.Message;
    }

    /// <summary>Python len() 与按码点切片：返回码点数量与码点序列。</summary>
    private static (int Count, List<Rune> Runes) StrRunes(string s)
    {
        var list = new List<Rune>(s.Length);
        foreach (var r in s.EnumerateRunes()) list.Add(r);
        return (list.Count, list);
    }

    /// <summary>小写十六进制 MD5（UTF-8）。</summary>
    public static string Md5Hex(string text)
    {
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>小写十六进制 SHA-256（UTF-8）。</summary>
    public static string Sha256Hex(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>HMAC-SHA256（密钥与消息均按 UTF-8）。</summary>
    public static byte[] HmacSha256(byte[] key, string msg)
    {
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(msg));
    }

    /// <summary>
    /// 复刻 Python urllib.parse.quote(string, safe=safe)：按 UTF-8 字节百分号编码，
    /// 永不转义的 "字母数字及 _.~-"，其余（含空格 → %20）一律 %XX 大写。
    /// </summary>
    public static string PyQuote(string text, string safe = "/")
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)b;
            var keep = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                       c == '_' || c == '.' || c == '~' || c == '-' ||
                       safe.IndexOf(c) >= 0;
            if (keep)
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    /// <summary>复刻 Python urllib.parse.urlencode（默认 quote_plus：空格 → '+'）。</summary>
    public static string PyUrlEncode(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        return string.Join("&", pairs.Select(kv =>
            PyQuote(kv.Key, "") + "=" + PyQuotePlus(kv.Value, "")));
    }

    /// <summary>复刻 Python urllib.parse.urlencode，返回 UTF-8 字节（POST 表单体）。</summary>
    public static byte[] PyUrlEncodeBytes(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        return Encoding.UTF8.GetBytes(PyUrlEncode(pairs));
    }

    /// <summary>quote_plus：在 quote 基础上把空格替换为 '+'。</summary>
    private static string PyQuotePlus(string text, string safe)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)b;
            var keep = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                       c == '_' || c == '.' || c == '~' || c == '-' ||
                       safe.IndexOf(c) >= 0;
            if (keep)
            {
                sb.Append(c);
            }
            else if (c == ' ')
            {
                sb.Append('+');
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    /// <summary>JSON 字符串转义；ensureAscii=false 时保留中文（对应 json.dumps(..., ensure_ascii=False)）。</summary>
    private static string EscapeJsonString(string s, bool ensureAscii)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20 || (ensureAscii && ch > 0x7f))
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        return sb.ToString();
    }
}
