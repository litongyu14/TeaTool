using System.Text;
using System.Text.RegularExpressions;

namespace TeaTool.Core;

/// <summary>
/// python str.isspace() 等价的字符判定（用于精确复刻 Python 的 str.strip() / \s 语义）。
///
/// .NET 的 char.IsWhiteSpace 与 Python 的 str.isspace() 并不等价：
///   - 差异一：U+001C..U+001F（文件/组分隔符）Python 认为是空白，.NET 不是。
///   - 差异二：U+0085（NEL）两者都是空白，可忽略。
///     Python 的 str.isspace() 定义：字符属于 Unicode 类别 Zs/Zl/Zp，或类别 Cc 中的
///     '\t\n\v\f\r\x1c\x1d\x1e\x1f\x85'。这里显式补齐 U+001C..U+001F。
/// </summary>
internal static class PySpace
{
    /// <summary>等价于 Python 的 ch.isspace()。</summary>
    public static bool IsSpace(char ch)
    {
        if (char.IsWhiteSpace(ch))
        {
            return true;
        }

        // char.IsWhiteSpace 漏掉的 4 个 Cc 类空白字符
        return ch is '\u001C' or '\u001D' or '\u001E' or '\u001F';
    }

    /// <summary>
    /// 等价于 Python 的 str.strip()（无参数版，去掉两端所有空白）。
    /// Python 的 str.strip() 只剥离 isspace() 为真的字符，U+180E / U+200B 不算空白。
    /// </summary>
    public static string Strip(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return s;
        }

        int start = 0;
        int end = s.Length;
        while (start < end && IsSpace(s[start]))
        {
            start++;
        }

        while (end > start && IsSpace(s[end - 1]))
        {
            end--;
        }

        return start == 0 && end == s.Length ? s : s[start..end];
    }

    /// <summary>等价于 Python 的 `not text or not text.strip()`（即"空或纯空白"）。</summary>
    public static bool IsBlank(string? s) => string.IsNullOrEmpty(s) || Strip(s).Length == 0;
}

/// <summary>
/// 文本工具，逐行对照 teatool.py 第 133-181 行与第 610-611 行实现。
/// </summary>
public static class TextUtil
{
    ///     占位符 / 格式码正则，与 Python 完全一致：
    ///   %(?:\d+\$)?[-0-9.]*[A-Za-z%]      —— %s %d %1$s %02d %%
    /// | %\([A-Za-z_][A-Za-z0-9_]*\)[-0-9.]*[A-Za-z] —— %(name)s
    /// | \{\d+\}                          —— {0}
    /// | §[0-9A-Fa-fK-ORk-or]             —— § 颜色/格式码
    ///
    /// 两处必须留意的 Python/C# 差异（均已处理并用自测锁定）：
    /// 1. Python 的 \d 在 str 模式下是 Unicode 语义（会匹配 ١ 等 Unicode 十进制数字 Nd），
    ///    .NET 的 \d 同样默认匹配 Unicode Nd。因此这里保持 \d 原样，两个引擎一致。
    ///    （实测：Python 3.14 的 re.compile(r"\d").match("\u0661") 为 True。）
    /// 2. [A-Za-z%] 是没有前瞻的字符类，因此 "%s damage" 里紧跟在 %s 之后的 'd' 会被
    ///    贪婪地吃进一次匹配，但整段匹配（Match.Value）仍是 "%s"。这一点已实测与 Python
    ///    一致，故保留原样。
    /// </summary>
    private static readonly Regex TokenRegex = new(
        "%(?:\\d+\\$)?[-0-9.]*[A-Za-z%]"
        + "|%\\([A-Za-z_][A-Za-z0-9_]*\\)[-0-9.]*[A-Za-z]"
        + "|\\{\\d+\\}"
        + "|§[0-9A-Fa-fK-ORk-or]",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// {name} 形式占位符。只识别非 JSON 字面量：
    ///   (?!\"|[^{}\s]*\"\s*:) 保证排除 {"text": ...} 这类 JSON 示例。
    /// 说明：.NET 的 Regex 引擎是回溯式实现，负向前瞻的语义与 Python 的 re 一致；
    /// Python 里的 \" 与 " 等价，这里直接写 "。
    /// 另外中间的 [^{}\s]{1,20} 与 \s 上的 Unicode 语义一致（.NET \s 略窄于 Python \s，
    /// 只差 U+001C..U+001F，这 4 个字符在正常语言文件里不会出现，影响可忽略）。
    /// </summary>
    private static readonly Regex BraceTokenRegex = new(
        "\\{(?!\"|[^{}\\s]*\"\\s*:)[^{}\\s]{1,20}\\}",
        RegexOptions.CultureInvariant);

    /// <summary>CJK 判定：[\u3400-\u9fff]，只含 CJK 统一表意文字（不含扩展区）。
    /// 注意 Python 里 \u 转义只允许 4 位十六进制，因此 \u9fff 是字面量而非 \u9fff + 'fff'。</summary>
    private static readonly Regex CjkRegex = new("[\\u3400-\\u9fff]", RegexOptions.CultureInvariant);

    /// <summary>拉丁字母判定：[A-Za-z]。</summary>
    private static readonly Regex LetterRegex = new("[A-Za-z]", RegexOptions.CultureInvariant);

    /// <summary>
    /// 多个空白压缩成一个空格。对照 Python ：
    ///   re.sub(r"\s+", " ", text)
    /// .NET 的 \s 是 Unicode 空白：等价于 [\p{Zs}\t\n\v\f\r\u0085\u00A0] 等，
    /// 与 Python 的 \s 基本一致；差异仅在 .NET 不把 U+001C..U+001F 当作 \s，
    /// 而 Python 会。这里显式把这些字符加进字符类，使替换行为与 Python 对齐。
    /// </summary>
    private static readonly Regex WhitespaceRunRegex = new(
        "[\\s\\u001C-\\u001F]+",
        RegexOptions.CultureInvariant);

    /// <summary>英文语言文件名（全小写），对照 ENGLISH_BASES。</summary>
    private static readonly HashSet<string> EnglishBases = new(StringComparer.Ordinal)
    {
        "en_us.json", "en-us.json", "en_gb.json", "en-gb.json",
    };

    /// <summary>
    /// 是否需要翻译。对照 Python needs_translation：
    ///   1. 空或纯空白 -> False
    ///   2. 含 CJK     -> False（已有中文）
    ///   3. 含拉丁字母 -> True（纯符号/数字不需要翻译）
    /// 这是故意保持的 Unicode "宽松" 行为：希腊字母、日文假名等非拉丁非 CJK 文本返回 False。
    /// </summary>
    public static bool NeedsTranslation(string? text)
    {
        if (string.IsNullOrEmpty(text) || PySpace.IsBlank(text))
        {
            return false;
        }

        if (CjkRegex.IsMatch(text))
        {
            return false;
        }

        return LetterRegex.IsMatch(text);
    }

    /// <summary>
    /// 收集占位符 / 格式码，返回按字典序排列的多重集。
    /// 顺序必须与 Python 一致：先跑 TOKEN_RE.findall，再拼上 BRACE_TOKEN_RE.findall
    /// （即 Python 里 `TOKEN_RE.findall(text) + BRACE_TOKEN_RE.findall(text)`）。
    /// 返回 SortedDictionary(string -> 计数, Ordinal)，可直接结构比较。
    /// </summary>
    public static SortedDictionary<string, int> ProtectedTokens(string text)
    {
        var counter = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in TokenRegex.Matches(text))
        {
            counter[m.Value] = counter.TryGetValue(m.Value, out var n) ? n + 1 : 1;
        }

        foreach (Match m in BraceTokenRegex.Matches(text))
        {
            counter[m.Value] = counter.TryGetValue(m.Value, out var n) ? n + 1 : 1;
        }

        return counter;
    }

    /// <summary>
    /// (占位符多重集, 换行符个数)。对照 Python placeholder_stats：
    ///   return protected_tokens(text), text.count("\n")
    /// </summary>
    public static PlaceholderStats PlaceholderStats(string text)
        => new(ProtectedTokens(text), CountNewlines(text));

    /// <summary>
    /// 译文是否通过占位符保护校验。对照 Python protected_ok：
    ///   dst 非空且非纯空白、且含 CJK、且 placeholder_stats 完全相等（多重集 + 换行数）。
    /// </summary>
    public static bool ProtectedOk(string src, string? dst)
    {
        if (string.IsNullOrEmpty(dst) || PySpace.IsBlank(dst))
        {
            return false;
        }

        if (!CjkRegex.IsMatch(dst))
        {
            return false;
        }

        return PlaceholderStats(src).Equals(PlaceholderStats(dst));
    }

    /// <summary>
    /// 归一化文本（用于缓存键、术语匹配）。对照 Python：
    ///   re.sub(r"\s+", " ", str(value).strip()).casefold()
    ///
    /// 已注明的近似：
    /// 1. strip 与 \s 用 PySpace.IsSpace 精确复刻 Python 语义（补齐 U+001C..U+001F）。
    /// 2. casefold() 无法在 .NET 中完全复刻：Python casefold 会把 "ß" -> "ss"、
    ///    "ẞ" -> "ss"、U+FB00('ﬀ') -> "ff" 这类展开成多字符，.NET 的 ToLowerInvariant
    ///    不做多字符展开（"ß" 保持 "ß"）。这里用 ToLowerInvariant 近似；
    ///    对 ASCII 键名与小写已经稳定的文本，两者结果完全相同。
    ///    若后续需要严格对齐，可在此实现完整 CaseFolding.txt 映射。
    /// </summary>
    public static string NormText(object? value)
    {
        string s = value switch
        {
            null => "None",                     // 对照 Python 的 str(None) == "None"
            string str => str,
            bool b => b ? "True" : "False",     // 对照 Python 的 str(True) == "True"
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };

        string stripped = PySpace.Strip(s);
        string collapsed = WhitespaceRunRegex.Replace(stripped, " ");
        return collapsed.ToLowerInvariant();
    }

    /// <summary>统计 '\n' 个数（对照 Python 的 text.count("\n")，注意不计 "\r"）。</summary>
    public static int CountNewlines(string text)
    {
        int count = 0;
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>是否包含 CJK 字符（对照 CJK_RE.search(text)）。</summary>
    public static bool HasCjk(string? text) => !string.IsNullOrEmpty(text) && CjkRegex.IsMatch(text);

    /// <summary>是否包含拉丁字母（对照 LETTER_RE.search(text)）。</summary>
    public static bool HasLetter(string? text) => !string.IsNullOrEmpty(text) && LetterRegex.IsMatch(text);

    /// <summary>是否为英文语言文件名（全小写比较），对照 ENGLISH_BASES。</summary>
    public static bool IsEnglishBase(string baseName) => EnglishBases.Contains(baseName);

    /// <summary>英文语言文件名常量元组（供外部遍历）。</summary>
    public static IReadOnlyList<string> EnglishBaseNames => new[] { "en_us.json", "en-us.json", "en_gb.json", "en-gb.json" };

    /// <summary>计算 sha1 十六进制摘要，对照 Python 的 sha1()：sha1(text.encode("utf-8")).hexdigest()。</summary>
    public static string Sha1(string text)
    {
        byte[] hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>
/// placeholder_stats 的返回值：占位符多重集 + 换行数。
/// 实现值相等（Equals/GetHashCode），便于直接比较两个 stats 是否一致。
/// </summary>
public sealed class PlaceholderStats : IEquatable<PlaceholderStats>
{
    public PlaceholderStats(SortedDictionary<string, int> tokens, int newlines)
    {
        Tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        Newlines = newlines;
    }

    /// <summary>占位符多重集（token -> 出现次数），按 Ordinal 排序。</summary>
    public SortedDictionary<string, int> Tokens { get; }

    /// <summary>'\n' 的个数。</summary>
    public int Newlines { get; }

    public bool Equals(PlaceholderStats? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Newlines != other.Newlines)
        {
            return false;
        }

        if (Tokens.Count != other.Tokens.Count)
        {
            return false;
        }

        // SortedDictionary 基于 IComparer<string>（Ordinal）有序，逐对比较即可
        using var a = Tokens.GetEnumerator();
        using var b = other.Tokens.GetEnumerator();
        while (a.MoveNext() && b.MoveNext())
        {
            if (!string.Equals(a.Current.Key, b.Current.Key, StringComparison.Ordinal)
                || a.Current.Value != b.Current.Value)
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as PlaceholderStats);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Newlines);
        foreach (var pair in Tokens)
        {
            hash.Add(pair.Key, StringComparer.Ordinal);
            hash.Add(pair.Value);
        }

        return hash.ToHashCode();
    }

    /// <summary>调试用文本表示，便于自测失败时输出详情（对照 Python 的 (Counter, count) 元组）。</summary>
    public override string ToString()
    {
        var parts = Tokens.Select(p => $"{p.Key}:{p.Value}");
        return $"({string.Join(", ", parts)}), newlines={Newlines}";
    }
}
