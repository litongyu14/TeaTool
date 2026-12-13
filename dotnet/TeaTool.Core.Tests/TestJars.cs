// TestJars.cs —— 测试用 jar 的构造与读取
//
// 逐字节对照 tests/test_core.py 的 make_jar / EN_PAYLOAD / ZH_OFFICIAL / read_output。
//
// ---------------------------------------------------------------------------
// 【关键：Python 源码里的 "\\n" 到底是什么】
// ---------------------------------------------------------------------------
// tests/test_core.py 第 96 行（普通字符串，非 raw 字符串）：
//     "tool.tip": "Deals %s damage\\nand heals %d HP",
// Python 词法分析时，普通字符串里的 "\\" 是一个【字面反斜杠】转义，
// 所以该字符串的真实值是：Deals %s damage\nand heals %d HP
// 其中 \n 是【两个字符：反斜杠 + 字母 n】，不是换行符（0x0A）。
//
// 随后 json.dumps 把它序列化成 JSON：
//     "Deals %s damage\\nand heals %d HP"
// （JSON 里 \\ 表示一个反斜杠，因此写进 jar 的字节是 ...damage\nand...）
// 读回时 json.loads 又还原成"反斜杠 + n"两个字符。
//
// C# 对应写法有三种，本文件统一用第 2 种（最不容易看错）：
//   1) 普通字符串转义： "Deals %s damage\\\\nand heals %d HP"   （\\\\ -> 一个反斜杠）
//   2) 原始字符串字面量（C# 11+，推荐）： """Deals %s damage\nand heals %d HP"""
//   3) verbatim 字符串：  @"Deals %s damage\nand heals %d HP"    （\n 就是反斜杠 + n）
//
// 为避免"看起来像换行"的误会，本文件全部使用原始字符串字面量（C# raw string literal）。
// 测试用例 [helpers] 里另有两条专门断言：tool.tip 的占位符统计与新行数，
// 一旦误写成真正的换行，这两条会立刻失败。
// ---------------------------------------------------------------------------

using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>测试用 jar 的构造（make_jar）与输出读取（read_output）。</summary>
public static class TestJars
{
    // ------------------------------------------------------------------ 常量
    // 对照 tests/test_core.py 第 93-100 行的 EN_PAYLOAD / ZH_OFFICIAL。

    /// <summary>
    /// 测试用英文语言文件内容（对照 Python EN_PAYLOAD，键顺序必须完全一致）：
    ///   item.minecraft.apple / block.keep / tool.tip / already.zh / number.value
    /// 注意 tool.tip 的值里是【字面反斜杠 + n】，见文件头说明。
    /// </summary>
    public const string ToolTip = """Deals %s damage\nand heals %d HP""";

    /// <summary>译文里 tool.tip 的中文（同样含字面反斜杠 + n，对照 Python 的 "造成 %s 伤害\\n回复 %d 生命"）。</summary>
    public const string ToolTipZh = """造成 %s 伤害\n回复 %d 生命""";

    /// <summary>嵌套 jar 内的英文文本（对照 Python 的 {"nest.key": "Nested text %d"}）。</summary>
    public const string NestText = "Nested text %d";

    /// <summary>嵌套 jar 内的中文译文（对照 Python 的 "嵌套文本 %d"）。</summary>
    public const string NestTextZh = "嵌套文本 %d";

    /// <summary>构造 EN_PAYLOAD（每次返回新对象，避免测试之间互相污染）。</summary>
    public static JsonObject NewEnPayload() => new()
    {
        ["item.minecraft.apple"] = "Apple",
        ["block.keep"] = "Kept block",
        ["tool.tip"] = ToolTip,
        ["already.zh"] = "中文",
        ["number.value"] = 42,
    };

    /// <summary>EN_PAYLOAD 的键顺序（对照 Python 的 list(EN_PAYLOAD)）。</summary>
    public static readonly string[] EnPayloadKeys =
    {
        "item.minecraft.apple", "block.keep", "tool.tip", "already.zh", "number.value",
    };

    /// <summary>构造 ZH_OFFICIAL（jar 内已有的官方 zh_cn）。</summary>
    public static JsonObject NewZhOfficial() => new()
    {
        ["block.keep"] = "保留方块",
        ["extra.old"] = "旧键",
    };

    // ------------------------------------------------------------------ make_jar

    /// <summary>
    /// 生成测试用 jar，与 tests/test_core.py 的 make_jar 完全一致：
    ///   META-INF/MANIFEST.MF            = "Manifest-Version: 1.0\r\n"
    ///   assets/demo/textures/x.png      = b"\x89PNG"（STORED，直接写字节）
    ///   META-INF/jarjar/nested.jar      = 内含 assets/nest/lang/en_us.json = {"nest.key": "Nested text %d"}
    ///   assets/demo/lang/en_us.json     = EN_PAYLOAD
    ///   assets/demo/lang/zh_cn.json     = ZH_OFFICIAL
    /// 全部条目使用 DEFLATE 压缩（与 Python 的 zipfile.ZIP_DEFLATED 一致）。
    ///
    /// 【JSON 序列化格式】Python 用 json.dumps(obj) 默认参数，即：
    ///   - 紧凑格式：分隔符 ", " 与 ": "（注意冒号后有一个空格）；
    ///   - ensure_ascii=True：所有非 ASCII 字符转义成 \uXXXX（大写十六进制）；
    ///   - 内部字符串的 "\\" 会再转义成 "\\\\"。
    /// 这里用 <see cref="PyJsonDumpCompactAscii"/> 精确复刻，保证生成的 jar 与 Python 版逐字节一致，
    /// 这样"依赖文件内容"的用例（键序、数字 42）才有对照意义。
    /// </summary>
    public static void MakeJar(string path)
    {
        byte[] innerJar;
        using (var innerBuffer = new MemoryStream())
        {
            using (var zin = new ZipArchive(innerBuffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Python: json.dumps({"nest.key": "Nested text %d"})
                var nest = new JsonObject { ["nest.key"] = NestText };
                WriteEntry(zin, "assets/nest/lang/en_us.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(nest)));
            }

            innerJar = innerBuffer.ToArray();
        }

        using var buffer = new MemoryStream();
        using (var zf = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zf, "META-INF/MANIFEST.MF", Encoding.UTF8.GetBytes("Manifest-Version: 1.0\r\n"));
            WriteEntry(zf, "assets/demo/textures/x.png", new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            WriteEntry(zf, "META-INF/jarjar/nested.jar", innerJar);
            WriteEntry(zf, "assets/demo/lang/en_us.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(NewEnPayload())));
            WriteEntry(zf, "assets/demo/lang/zh_cn.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(NewZhOfficial())));
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>
    /// 生成"[signature]"用例的带签名 jar（对照 tests/test_core.py 第 306-318 行）：
    ///   META-INF/MANIFEST.MF = "Manifest-Version: 1.0\r\nName: DEMO.SF\r\nSignature-Version: 1.0\r\n"
    ///   META-INF/DEMO.SF     = "Signature-Version: 1.0\r\n"    ← 真签名（MANIFEST 登记为短名）
    ///   META-INF/DEMO.RSA    = b"\x30\x82"                      ← 真签名
    ///   assets/demo/DEMO.EC  = b"\x00"                          ← 名字像签名的普通条目，必须保留
    ///   assets/demo/lang/en_us.json = {"item.minecraft.apple": "Apple"}
    /// </summary>
    public static void MakeSignedJar(string path)
    {
        using var buffer = new MemoryStream();
        using (var zf = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zf, "META-INF/MANIFEST.MF",
                Encoding.UTF8.GetBytes("Manifest-Version: 1.0\r\nName: DEMO.SF\r\nSignature-Version: 1.0\r\n"));
            WriteEntry(zf, "META-INF/DEMO.SF", Encoding.UTF8.GetBytes("Signature-Version: 1.0\r\n"));
            WriteEntry(zf, "META-INF/DEMO.RSA", new byte[] { 0x30, 0x82 });
            WriteEntry(zf, "assets/demo/DEMO.EC", new byte[] { 0x00 });
            var en = new JsonObject { ["item.minecraft.apple"] = "Apple" };
            WriteEntry(zf, "assets/demo/lang/en_us.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(en)));
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>
    /// 生成"[zh update]"用例的 jar（对照 tests/test_core.py 第 335-338 行）：
    ///   assets/a/lang/en_us.json = {"k": "Hello"}
    ///   assets/a/lang/zh_cn.json = {"k": "你好"}
    /// </summary>
    public static void MakeMultiJar(string path)
    {
        using var buffer = new MemoryStream();
        using (var zf = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var en = new JsonObject { ["k"] = "Hello" };
            var zh = new JsonObject { ["k"] = "你好" };
            WriteEntry(zf, "assets/a/lang/en_us.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(en)));
            WriteEntry(zf, "assets/a/lang/zh_cn.json", Encoding.UTF8.GetBytes(PyJsonDumpCompactAscii(zh)));
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>写入一个 DEFLATE 条目（对应 Python 的 writestr，无目录条目）。</summary>
    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    // ------------------------------------------------------------------ read_output

    /// <summary>
    /// 读取输出 jar 的全部条目（对照 Python 的 read_output：{n: z.read(n) for n in z.namelist()}）。
    /// 若存在重名条目，后者覆盖前者（与 Python dict 推导式行为一致）。
    /// </summary>
    public static Dictionary<string, byte[]> ReadOutput(string path) => ReadZip(File.ReadAllBytes(path));

    /// <summary>读取 zip 字节为 {条目名: 内容}。</summary>
    public static Dictionary<string, byte[]> ReadZip(byte[] data)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var stream = new MemoryStream(data, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
            {
                continue;
            }

            using var es = entry.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            result[entry.FullName] = ms.ToArray();
        }

        return result;
    }

    /// <summary>按顺序读取 zip 的全部条目名（对照 Python 的 z.namelist()，【保留目录条目与重名】）。</summary>
    public static List<string> ReadNames(string path)
    {
        var result = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            result.Add(entry.FullName);
        }

        return result;
    }

    /// <summary>把 zip 条目内容按 UTF-8（容忍 BOM）解析成 JSON，对照 Python 的 json.loads(...decode("utf-8"))。</summary>
    public static JsonNode? ParseUtf8(byte[] data) => JsonUtil.Parse(data);

    // ------------------------------------------------------------------ json.dumps 复刻

    /// <summary>
    /// 复刻 Python 的 <c>json.dumps(obj)</c>（默认参数）：
    ///   - 紧凑分隔符：元素之间 ", "、键值之间 ": "（注意都带一个空格，这是 Python 默认行为）；
    ///   - ensure_ascii=True：非 ASCII 字符转义成 \uXXXX（小写十六进制，Java 风格 \udXXX 代理对）；
    ///   - 字符串内 "\\" 转义成 "\\\\"，'"' 转义成 "\\\""，
    ///     \b \f \n \r \t 用短转义，其余 &lt;0x20 用 \u00XX；
    ///   - 数字用 JSON 原文（本测试里的数字只有 42 这类整数，与 Python 输出一致）。
    /// 逐字节对齐 make_jar 生成的 jar 内容，是"与 Python 完全一致"要求的实现基础。
    /// </summary>
    public static string PyJsonDumpCompactAscii(JsonNode? node)
    {
        var sb = new StringBuilder();
        WritePyJson(sb, node);
        return sb.ToString();
    }

    private static void WritePyJson(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;

            case JsonObject obj:
            {
                sb.Append('{');
                bool first = true;
                foreach (var pair in obj)
                {
                    if (!first)
                    {
                        sb.Append(", ");
                    }

                    first = false;
                    WritePyJsonString(sb, pair.Key);
                    sb.Append(": ");
                    WritePyJson(sb, pair.Value);
                }

                sb.Append('}');
                return;
            }

            case JsonArray array:
            {
                sb.Append('[');
                for (int i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    WritePyJson(sb, array[i]);
                }

                sb.Append(']');
                return;
            }

            case JsonValue value:
            {
                if (value.TryGetValue<string>(out var text))
                {
                    WritePyJsonString(sb, text);
                    return;
                }

                if (value.TryGetValue<bool>(out var flag))
                {
                    sb.Append(flag ? "true" : "false");
                    return;
                }

                // 数字：直接输出原文（Python 对本测试里的整数输出一致）
                sb.Append(value.ToJsonString());
                return;
            }

            default:
                throw new InvalidOperationException("未知的 JSON 节点类型：" + node.GetType().Name);
        }
    }

    /// <summary>复刻 Python json.dumps 默认参数下的字符串转义（ensure_ascii=True）。</summary>
    private static void WritePyJsonString(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (char ch in text)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20 || ch > 0x7E)
                    {
                        // ensure_ascii=True：非 ASCII 统一 \\uXXXX（小写十六进制）
                        sb.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
    }
}
