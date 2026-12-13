using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TeaTool.Core;

/// <summary>
/// JSON 读写工具。全部基于 System.Text.Json 的 <see cref="JsonNode"/>。
///
/// 关键约定：
/// 1. 必须保持 JSON 键顺序。JsonObject 内部是以插入顺序遍历的，因此只要按解析/插入顺序
///    操作就不会打乱键序（对照 Python 的 dict 保序语义，json.loads 亦保持源文件键序）。
/// 2. 输出 UTF-8 且不转义中文（对照 Python 的 json.dumps(..., ensure_ascii=False)）。
/// 3. 读取文件时容忍 UTF-8 BOM（对照 Python 的 encoding="utf-8-sig"）。
/// </summary>
public static class JsonUtil
{
    /// <summary>
    /// 序列化选项：缩进输出、不转义非 ASCII 字符。
    /// 编码器使用 <see cref="PyJsonEncoder"/>，精确复刻 Python json 的转义规则。
    /// </summary>
    /// <remarks>
    /// 缩进固定为 2 空格（对照 Python 的 indent=2）。.NET 8 的 JsonSerializerOptions
    /// 没有公开的 IndentSize 属性（缩进宽度由私有的 IndentCharacter/IndentSize 控制，
    /// 默认就是两个空格），因此这里不做显式设置，改为在自测中验证实际输出的缩进宽度。
    ///
    /// 【换行符】注意：System.Text.Json 缩进输出时用的是 <see cref="Environment.NewLine"/>，
    /// 在 Windows 上会产生 "\r\n"，而 Python 的 json.dumps(indent=2) 固定用 "\n"。
    /// 因此本类所有对外输出都经过 <see cref="NormalizeNewLines"/> 统一成 "\n"，
    /// 详见 <see cref="Dump"/> 的说明。
    /// </remarks>
    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        WriteIndented = true,

        // 不用 JavaScriptEncoder.UnsafeRelaxedJsonEscaping：它会把 U+007F 与 emoji（代理对）
        // 转义成 \uXXXX，而 Python 只在 U+0000-U+001F 与 " \ 上转义。PyJsonEncoder 与之逐字节对齐。
        Encoder = PyJsonEncoder.Instance,
    };

    /// <summary>紧凑输出的选项（单行，不转义中文）。</summary>
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = PyJsonEncoder.Instance,
    };

    /// <summary>解析用的选项：请求属性和注释不被允许（与 Python json 一致，多余语法直接报错）。</summary>
    private static readonly JsonNodeOptions NodeOptions = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    /// <summary>
    /// 解析 UTF-8 字节为 JsonNode，自动剥离 UTF-8 BOM。
    /// </summary>
    public static JsonNode? Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReadOnlyMemory<byte> mem = data;
        if (HasBom(data))
        {
            mem = mem[3..];
        }

        // JsonNode.Parse 会按源文件中的出现顺序填充 JsonObject，从而保持键序。
        if (mem.Length == 0)
        {
            throw new JsonException("JSON 内容为空。");
        }

        return JsonNode.Parse(mem.Span, NodeOptions, DocumentOptions);
    }

    /// <summary>解析字符串为 JsonNode。<paramref name="text"/> 若以 BOM 开头也会被剥离。</summary>
    public static JsonNode? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        if (text.Length == 0)
        {
            throw new JsonException("JSON 内容为空。");
        }

        return JsonNode.Parse(text, NodeOptions, DocumentOptions);
    }

    /// <summary>
    /// 序列化为 UTF-8 字节。indent=true 时缩进 2 空格（对照 Python indent=2），
    /// 否则输出紧凑单行。中文不转义（等价 ensure_ascii=False）。
    ///
    /// 【换行符】输出中的换行固定为 "\n"（LF），与平台无关，与 Python json.dumps 一致：
    ///   json.dumps({"a": {"b": "中文"}}, ensure_ascii=False, indent=2)
    ///   == '{\n  "a": {\n    "b": "中文"\n  }\n}'
    /// System.Text.Json 的 WriteIndented 在 Windows 上会输出 "\r\n"，因此这里统一做一次
    /// 换行归一化（.NET 8 的 Utf8JsonWriter 尚无公开的 NewLine 选项，那是 .NET 9 才有的）。
    /// 尾部不追加换行符，与 Python json.dumps 一致。
    ///
    /// 【逐字节一致】配合 <see cref="PyJsonEncoder"/>，本方法对任意 JSON 结构的输出（除下述数字差异外）
    /// 与 Python 的 json.dumps(indent=2, ensure_ascii=False).encode("utf-8") 逐字节相同。
    /// </summary>
    public static byte[] Dump(JsonNode? node, bool indent = true)
    {
        var options = indent ? IndentedOptions : CompactOptions;
        string text = node is null ? "null" : node.ToJsonString(options);
        text = NormalizeNewLines(text);
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetBytes(text);
    }

    /// <summary>序列化为字符串（便捷重载，语义同 <see cref="Dump"/>，换行同样固定为 "\n"）。</summary>
    public static string DumpString(JsonNode? node, bool indent = true)
    {
        var options = indent ? IndentedOptions : CompactOptions;
        string text = node is null ? "null" : node.ToJsonString(options);
        return NormalizeNewLines(text);
    }

    /// <summary>
    /// 【写出到 jar 内语言文件专用】序列化为 UTF-8 字节。
    ///
    /// 本方法直接对应 Python 的 _dump_json_bytes：
    ///     json.dumps(data, ensure_ascii=False, indent=2).encode("utf-8", "strict")
    ///
    /// 保证与 Python 版产物【逐字节一致】的关键点：
    /// 1. 缩进 2 空格；
    /// 2. 换行符固定为 "\n"（LF），绝不出现 "\r\n"；
    /// 3. 中文不转义（ensure_ascii=False）；
    /// 4. 结尾不追加换行；
    /// 5. 键顺序保持（JsonObject 插入序）；
    /// 6. 输出 UTF-8 无 BOM。
    ///
    /// 【数字的已知差异（刻意保持，非 bug）】
    /// JsonNode 会保留源文件里的数字原文，而 Python 的 json 会把数字经 float 归一化，
    /// 例如 1.0 -> 1.0、1.500 -> 1.5、1e10 -> 10000000000.0。
    /// 也就是说对于这类"带小数点/指数"的罕见数字，本方法与 Python 版的输出字节可能不同；
    /// 而语言文件里的数字绝大多数是整数（1 / 42 / 0），此时两侧完全一致。
    /// 这里选择"保持原文"是因为它更保真（不会因为浮点往返丢精度或改变写法）；
    /// 若将来要求与 Python 逐字节严格对齐，可在此处对 JsonValue 数字做归一化。
    /// </summary>
    public static byte[] DumpJsonBytesForJar(JsonNode? node) => Dump(node, indent: true);

    /// <summary>
    /// 把 CRLF / 孤立 CR 统一替换成 LF，使输出与平台无关。
    /// 只处理换行符本身；字符串值内部的 "\r" 早已被 System.Text.Json 转义成 "\\r" 两个字符，
    /// 不会被误伤。这里用 StringBuilder 逐字符扫描，避免多次字符串分配。
    /// </summary>
    private static string NormalizeNewLines(string text)
    {
        // 快速路径：没有 CR 就直接返回，绝大多数情况（含紧凑输出）不走重建
        if (text.IndexOf('\r') < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                // 吞掉紧随其后的 \n，统一替换为单个 \n
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                sb.Append('\n');
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 深拷贝。JsonNode.DeepClone() 在新版 API 中可用；这里用"先检查能否直接克隆、
    /// 否则走 JSON 往返"的实现，保证对任意节点都返回与新文档无关的节点。
    /// </summary>
    public static JsonNode? DeepClone(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        // ToJsonString + Parse 往返：既保证键序，又保证数字原文精度不丢失
        // （JsonNode 内部保留数字的原始文本，往返不会退化成 double）。
        return JsonNode.Parse(node.ToJsonString(CompactOptions), NodeOptions, DocumentOptions);
    }

    /// <summary>读取 JSON 文件（容忍 UTF-8 BOM，对照 Python 的 utf-8-sig）。</summary>
    public static JsonNode? ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Parse(File.ReadAllBytes(path));
    }

    /// <summary>
    /// 写出 JSON 文件（UTF-8 无 BOM，缩进 2，换行固定 "\n"）。
    /// 对照 Python 的 _dump_json_bytes：json.dumps(indent=2, ensure_ascii=False).encode("utf-8")。
    /// 若只是要拿到字节（例如写进 jar 条目），请直接用 <see cref="DumpJsonBytesForJar"/>。
    /// </summary>
    public static void WriteFile(string path, JsonNode? node, bool indent = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        byte[] bytes = Dump(node, indent);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, bytes);
    }

    /// <summary>是否为 UTF-8 BOM（EF BB BF）。</summary>
    public static bool HasBom(ReadOnlySpan<byte> data)
        => data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;

    /// <summary>
    /// 创建保持键序的空对象。
    /// </summary>
    public static JsonObject NewObject() => new();

    /// <summary>
    /// 判断节点是否为 JSON null（既包括 null 引用，也包括显式的 JSON null 字面量）。
    /// Python 侧 isinstance(v, str) 这类判断在 C# 里需要对 JsonValue 再取类型，见 <see cref="AsString"/>。
    /// </summary>
    public static bool IsJsonNull(JsonNode? node) => node is null;

    /// <summary>
    /// 若节点是 JSON 字符串则返回其文本，否则返回 null。
    /// 对照 Python 的 isinstance(obj, str)（注意：JSON 数字/布尔不是字符串）。
    /// </summary>
    public static string? AsString(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            // 只有 JSON 字符串才允许按字符串读出；数字/布尔会返回 null（与 Python isinstance(str) 对齐）。
            if (value.TryGetValue<string>(out var s))
            {
                return s;
            }
        }

        return null;
    }
}

/// <summary>
/// 精确复刻 Python <c>json</c> 模块的字符串转义规则的自定义编码器。
///
/// Python 的 json.dumps(ensure_ascii=False) 对字符串只转义以下字符
/// （见 CPython json/encoder.py 的 ESCAPE = re.compile(r'[\x00-\x1f\\"\b\f\n\r\t]')）：
///   - <c>"</c> -> <c>\"</c>、<c>\</c> -> <c>\\</c>
///   - U+0008 -> <c>\b</c>、U+000C -> <c>\f</c>、U+000A -> <c>\n</c>、U+000D -> <c>\r</c>、U+0009 -> <c>\t</c>
///   - 其余 U+0000-U+001F -> <c>\u00XX</c>（小写十六进制）
///   - 其余所有字符（含中文、U+007F、emoji 等）原样以 UTF-8 输出
///
/// .NET 内置的 JavaScriptEncoder.UnsafeRelaxedJsonEscaping 会把 U+007F 与代理对（emoji）
/// 转义成 \uXXXX，与 Python 不一致，因此这里自己实现一份。
/// 注：编码器只参与【字符串内容的转义】，结构键名同样走此编码器，符合 Python 行为。
/// </summary>
public sealed class PyJsonEncoder : JavaScriptEncoder
{
    /// <summary>全局单例（编码器无状态，可安全共享）。</summary>
    public static readonly PyJsonEncoder Instance = new();

    private PyJsonEncoder()
    {
    }

    /// <summary>\uXXXX 形式最多 6 个字符（\\u00XX）。</summary>
    public override int MaxOutputCharactersPerInputCharacter => 6;

    /// <summary>返回第一个需要转义的字符下标；无则返回 -1。</summary>
    public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
    {
        for (int i = 0; i < textLength; i++)
        {
            if (NeedsEscape(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>把单个 Unicode 标量写入输出缓冲。</summary>
    public override unsafe bool TryEncodeUnicodeScalar(
        int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten)
    {
        string? escaped = EscapeOf(unicodeScalar);
        if (escaped is null)
        {
            // 不需要转义，原样输出（要求缓冲至少能放 1 个 char）
            if (bufferLength < 1)
            {
                numberOfCharactersWritten = 0;
                return false;
            }

            buffer[0] = (char)unicodeScalar;
            numberOfCharactersWritten = 1;
            return true;
        }

        if (escaped.Length > bufferLength)
        {
            numberOfCharactersWritten = 0;
            return false;
        }

        for (int i = 0; i < escaped.Length; i++)
        {
            buffer[i] = escaped[i];
        }

        numberOfCharactersWritten = escaped.Length;
        return true;
    }

    /// <summary>该标量是否会被转义。</summary>
    public override bool WillEncode(int unicodeScalar)
        => unicodeScalar >= 0 && unicodeScalar < 0x10000 && NeedsEscape((char)unicodeScalar);

    /// <summary>是否需要转义（与 Python 的 ESCAPE 正字符类一致）。</summary>
    private static bool NeedsEscape(char ch) => ch is '"' or '\\' || ch < 0x20;

    /// <summary>返回转义后的文本；不需要转义时返回 null。</summary>
    private static string? EscapeOf(int unicodeScalar)
    {
        if (unicodeScalar < 0 || unicodeScalar >= 0x10000)
        {
            return null;
        }

        return (char)unicodeScalar switch
        {
            '"' => "\\\"",
            '\\' => "\\\\",
            '\u0008' => "\\b",
            '\u000C' => "\\f",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            < '\u0020' => "\\u" + unicodeScalar.ToString("x4", System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
    }
}
