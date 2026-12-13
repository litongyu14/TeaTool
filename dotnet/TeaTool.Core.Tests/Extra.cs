// Extra.cs —— 测试辅助函数集中处
//
// 放"移植 Python 用例所必需的辅助"：
//   1. JSON 比较 / 取值 / 键序（对照 Python 的 ==、dict.get、list(dict)）；
//   2. make_batches 的 Python 等价实现（Core 的 Translator 尚未产出该 API 时的对照基线）；
//   3. 分组条数与 Python 版条数的对照打印（防止"漏移植"而不自知）；
//   4. 针对"核心尚未实现"的用例的显式 SKIP 处理（绝不伪造通过）。

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>测试辅助集合。</summary>
public static class Extra
{
    // ================================================================== JSON 比较

    /// <summary>
    /// 判断两个 JSON 节点是否"值相等"（对照 Python 的 ==）：
    ///   - 对象：键序与键集合相同，逐个值递归相等；
    ///   - 数组：长度相同，逐个元素递归相等；
    ///   - 字符串 / 布尔：直接比较；
    ///   - 数字：按数值比较（42 与 42.0 在 Python 里相等）；
    ///   - null：两侧都是 null。
    /// Python 的 dict == 本身不关心键序；本仓库用到 == 的断言都同时隐含键序（另有用例单独检查），
    /// 这里按键序比较是更严格的判断——键序不同时 Python 的 list(...) 断言也会失败。
    /// </summary>
    public static bool JsonEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a is JsonObject objA && b is JsonObject objB)
        {
            var keysA = objA.Select(p => p.Key).ToList();
            var keysB = objB.Select(p => p.Key).ToList();
            if (!PyListEquals(keysA, keysB))
            {
                return false;
            }

            return keysA.All(k => JsonEquals(objA[k], objB[k]));
        }

        if (a is JsonArray arrA && b is JsonArray arrB)
        {
            if (arrA.Count != arrB.Count)
            {
                return false;
            }

            for (int i = 0; i < arrA.Count; i++)
            {
                if (!JsonEquals(arrA[i], arrB[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (a is JsonObject || b is JsonObject || a is JsonArray || b is JsonArray)
        {
            return false;
        }

        // 叶子：字符串 / 布尔 / 数字 / null
        bool aStr = TryString(a, out var sa), bStr = TryString(b, out var sb);
        if (aStr || bStr)
        {
            return aStr && bStr && string.Equals(sa, sb, StringComparison.Ordinal);
        }

        bool aBool = TryBool(a, out var ba), bBool = TryBool(b, out var bb);
        if (aBool || bBool)
        {
            return aBool && bBool && ba == bb;
        }

        bool aNum = TryDecimal(a, out var na), bNum = TryDecimal(b, out var nb);
        if (aNum || bNum)
        {
            return aNum && bNum && na == nb;
        }

        // 其余（理论上不可达）按 JSON 原文比较
        return a.ToJsonString() == b.ToJsonString();
    }

    /// <summary>全部按 JSON 原文比较（数字也是原文）。</summary>
    public static bool JsonEqualsByText(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a is JsonObject objA && b is JsonObject objB)
        {
            var keysA = objA.Select(p => p.Key).ToList();
            var keysB = objB.Select(p => p.Key).ToList();
            if (!PyListEquals(keysA, keysB))
            {
                return false;
            }

            return keysA.All(k => JsonEqualsByText(objA[k], objB[k]));
        }

        if (a is JsonArray arrA && b is JsonArray arrB)
        {
            if (arrA.Count != arrB.Count)
            {
                return false;
            }

            for (int i = 0; i < arrA.Count; i++)
            {
                if (!JsonEqualsByText(arrA[i], arrB[i]))
                {
                    return false;
                }
            }

            return true;
        }

        return a.ToJsonString() == b.ToJsonString();
    }

    /// <summary>取对象的键顺序（对照 Python 的 list(dict)）。非对象返回空列表。</summary>
    public static List<string> JsonKeys(JsonNode? node)
        => node is JsonObject obj ? obj.Select(p => p.Key).ToList() : new List<string>();

    /// <summary>取对象中某个键的字符串值（对照 Python 的 dict.get(key) 且期望是 str）；否则 null。</summary>
    public static string? JsonGetString(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out var value))
        {
            return null;
        }

        return JsonUtil.AsString(value);
    }

    /// <summary>
    /// 取对象中某个键的数值（对照 Python 的 value == 42）。
    /// JsonNode 的数字是 JsonValue，直接用 == 比较不符合 Python 语义，必须取出数值再比。
    /// </summary>
    public static decimal? JsonGetNumber(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out var value))
        {
            return null;
        }

        return TryDecimal(value, out var number) ? number : null;
    }

    /// <summary>判断对象是否包含某个键（对照 Python 的 key in dict）。</summary>
    public static bool JsonHas(JsonNode? node, string key) => node is JsonObject obj && obj.ContainsKey(key);

    /// <summary>按 Python list 语义比较两个字符串序列（长度 + 逐元素）。</summary>
    public static bool PyListEquals(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryString(JsonNode? node, out string value)
    {
        value = "";
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }

        return false;
    }

    private static bool TryBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is JsonValue jv && jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }

        return false;
    }

    private static bool TryDecimal(JsonNode? node, out decimal value)
    {
        value = 0;
        if (node is not JsonValue jv)
        {
            return false;
        }

        // JSON 数字节点保留原文，统一用 decimal 解析（语言文件里的数字规模远在 decimal 能力范围内）
        string text = jv.ToJsonString();
        return decimal.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    // ================================================================== 展示

    /// <summary>按键序输出 JSON 紧凑文本（便于与 Python 的 repr(dict) 对照）。</summary>
    public static string ShowJson(JsonNode? node) => JsonUtil.DumpString(node, indent: false);

    /// <summary>"(实际 ...)" 形式的详情。</summary>
    public static string ShowActual(object? value) => "(实际 " + TestFramework.Show(value) + ")";

    /// <summary>占位符统计详情（对照 Python 的 str((placeholder_stats(src), placeholder_stats(good)))）。</summary>
    public static string ShowPlaceholder((string Src, string Dst) pair)
        => "(" + TextUtil.PlaceholderStats(pair.Src) + " / " + TextUtil.PlaceholderStats(pair.Dst) + ")";

    // ================================================================== make_batches

    /// <summary>
    /// todo 项的 Python 结构：(entry, path, text, hash)。path 元素为 string（键）或 int（下标）。
    /// </summary>
    public readonly record struct Job(string Entry, object[] Path, string Text, string Hash);

    /// <summary>
    /// Python 版 make_batches（teatool.py 第 614-625 行）的等价实现：
    /// <code>
    /// current, chars = [], 0
    /// for item in todo:
    ///     size = len(item[2])
    ///     if current and (len(current) &gt;= max_items or chars + size &gt; max_chars):
    ///         yield current; current, chars = [], 0
    ///     current.append(item); chars += size
    /// if current: yield current
    /// </code>
    ///
    /// 【为什么写在这里】：Core 的 Translator 仍在编写中，make_batches 一旦落地成为公开 API，
    /// 本方法应改为直接调用 Core（见 Probe.MakeBatchesMethod），以避免两套实现漂移。
    /// 当前仅用于验证 Python 用例语义（2 条 + max_items=1 时分成 2 批）。
    /// </summary>
    public static List<List<Job>> MakeBatches(IEnumerable<Job> todo, int maxItems, int maxChars = 8000)
    {
        var batches = new List<List<Job>>();
        var current = new List<Job>();
        int chars = 0;
        foreach (var item in todo)
        {
            int size = item.Text.Length;
            if (current.Count > 0 && (current.Count >= maxItems || chars + size > maxChars))
            {
                batches.Add(current);
                current = new List<Job>();
                chars = 0;
            }

            current.Add(item);
            chars += size;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    /// <summary>批次数（对照 Python 的 len(list(make_batches(...)))）。</summary>
    public static int CountBatches(IEnumerable<Job> todo, int maxItems) => MakeBatches(todo, maxItems).Count;

    // ================================================================== SKIP / 计数

    /// <summary>记录一条被跳过的用例（不计入 ok / FAIL）。</summary>
    public static void SkipItem(string name, string reason)
    {
        TestFramework.RecordSkip(name, reason);
        Console.WriteLine($"  --   跳过用例：{name}");
        Console.WriteLine($"       原因：{reason}");
    }

    /// <summary>记录整组被跳过的用例（不伪造通过）。</summary>
    public static void SkipGroupItems(string group, int count, string reason)
    {
        TestFramework.RecordSkipGroup(group, count, reason);
        Console.WriteLine($"  --   跳过 {group}（共 {count} 条，未执行）");
        Console.WriteLine($"       原因：{reason}");
    }

    /// <summary>
    /// 打印 [分组] 的移植条数与 Python 版条数对照（防止漏移植）。
    /// 正常时不输出任何内容；不一致时给出提示。
    /// </summary>
    public static void ReportGroupCount(string group, int expected, int executed)
    {
        if (executed != expected)
        {
            Console.WriteLine($"  --   注意：本组已执行 {executed} 条，Python 版为 {expected} 条");
        }
    }
}
