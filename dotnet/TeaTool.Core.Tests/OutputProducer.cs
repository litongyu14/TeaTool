// OutputProducer.cs —— 与 Python 版 produce_output() 等价的"生产输出 jar"步骤
//
// 对照 tests/test_core.py 第 115-122 行：
// <code>
// def produce_output(jar, tmp):
//     entries, _ = T.scan_lang_entries(jar)
//     src = T.JarSource(jar)
//     parsed = {e: json.loads(src.read(e).decode("utf-8-sig")) for e in entries}
//     parsed["assets/demo/lang/en_us.json"].update({
//         "item.minecraft.apple": "苹果", "tool.tip": "造成 %s 伤害\n回复 %d 生命"})
//     parsed[next(e for e in entries if "!/" in e)]["nest.key"] = "嵌套文本 %d"
//     return T.write_jar(jar, parsed, tmp, source=src)
// </code>
//
// ---------------------------------------------------------------------------
// 注意：这不是"调用假翻译引擎"，而是等价复现
// ---------------------------------------------------------------------------
// Python 用例 [write_jar] 的目标是验证 write_jar 与 JarSource 的读取：
// 它先用 JarSource 读语言文件、按【硬编码的确定性规则】改出译文，再调用 write_jar。
// 假翻译引擎（Recorder + fake_api / fake_vmct）只服务于 [full run] / [cancel] /
// [cancel keeps cache] 三组，那三组走的是 Translator.run()。
//
// 本文件执行的步骤与 Python 逐条对应：
//   1. scan_lang_entries(jar)                  → JarSource.ScanLangEntries()
//   2. JarSource(jar)                          → new JarSource(jar)
//   3. json.loads(read(e).decode("utf-8-sig")) → JsonUtil.Parse(byte[])（容忍 BOM）
//   4. en_us 里 update 两条译文（苹果 / tool.tip 中文）
//   5. 嵌套语言文件里 nest.key = "嵌套文本 %d"
//   6. write_jar(jar, parsed, tmp, source=src)
//
// 【tool.tip 的中文】含字面反斜杠 + n（对照 Python 的 "造成 %s 伤害\\n回复 %d 生命"），
// 见 TestJars.cs 文件头的详细说明。

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>与 Python produce_output() 等价的生产步骤。</summary>
public static class OutputProducer
{
    /// <summary>英文语言文件条目（Python 里硬编码的路径）。</summary>
    public const string EnEntry = "assets/demo/lang/en_us.json";

    /// <summary>扫描结果：(顶层 + 嵌套语言文件列表, 嵌套部分)。对应 Python 的 scan_lang_entries 返回值。</summary>
    public static (List<string> Entries, List<string> Nested) ScanLang(string jar)
        => new JarSource(jar).ScanLangEntries();

    /// <summary>
    /// 构造 write_jar 需要的 parsed 字典。对应 Python produce_output 里的解析与改写部分。
    /// 返回保持插入顺序的列表（扫描顺序），便于后续断言键序。
    /// </summary>
    public static List<KeyValuePair<string, JsonNode?>> BuildParsed(JarSource src, IReadOnlyList<string> entries)
    {
        // Python: parsed = {e: json.loads(src.read(e).decode("utf-8-sig")) for e in entries}
        var parsed = new List<KeyValuePair<string, JsonNode?>>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var node = JsonUtil.Parse(src.Read(entry));
            if (index.TryGetValue(entry, out var existing))
            {
                parsed[existing] = new KeyValuePair<string, JsonNode?>(entry, node);
            }
            else
            {
                index[entry] = parsed.Count;
                parsed.Add(new KeyValuePair<string, JsonNode?>(entry, node));
            }
        }

        // Python: parsed["assets/demo/lang/en_us.json"].update({...})
        // JsonObject 索引器赋值 = 已存在的键原位替换（键序不变）、不存在则追加——与 dict.update 一致。
        var en = FindParsed(parsed, EnEntry) as JsonObject
                 ?? throw new InvalidOperationException("扫描结果里没有 " + EnEntry);
        en["item.minecraft.apple"] = "苹果";
        en["tool.tip"] = TestJars.ToolTipZh;

        // Python: parsed[next(e for e in entries if "!/" in e)]["nest.key"] = "嵌套文本 %d"
        string nestedEntry = entries.FirstOrDefault(e => e.Contains("!/", StringComparison.Ordinal))
                             ?? throw new InvalidOperationException("扫描结果里没有嵌套语言文件条目");
        var nested = FindParsed(parsed, nestedEntry) as JsonObject
                     ?? throw new InvalidOperationException("嵌套语言文件不是对象：" + nestedEntry);
        nested["nest.key"] = TestJars.NestTextZh;

        return parsed;
    }

    /// <summary>
    /// 生产输出 jar，返回输出路径。对应 Python 的 produce_output(jar, tmp)。
    /// 调用前须确认 <see cref="JarWriterAdapter.Available"/>。
    /// </summary>
    public static string ProduceOutput(string jar, string tmp)
    {
        var scan = ScanLang(jar);
        var src = new JarSource(jar);
        var parsed = BuildParsed(src, scan.Entries);
        return JarWriterAdapter.WriteJar(jar, ToDictionary(parsed), tmp, source: src);
    }

    /// <summary>把 (entry, obj) 列表转成 Python dict 语义的有序映射（保持扫描顺序）。</summary>
    public static IDictionary<string, JsonNode?> ToDictionary(List<KeyValuePair<string, JsonNode?>> parsed)
    {
        // Dictionary 在 .NET 中不承诺枚举顺序，而 write_jar 需要按 parsed 的插入顺序遍历，
        // 因此这里返回一个明确保序的实现。
        var result = new OrderedJsonMap();
        foreach (var pair in parsed)
        {
            result[pair.Key] = pair.Value;
        }

        return result;
    }

    private static JsonNode? FindParsed(List<KeyValuePair<string, JsonNode?>> parsed, string entry)
    {
        foreach (var pair in parsed)
        {
            if (string.Equals(pair.Key, entry, StringComparison.Ordinal))
            {
                return pair.Value;
            }
        }

        return null;
    }
}

/// <summary>
/// 保序的字符串 -&gt; JsonNode 映射（对照 Python dict 的"插入顺序遍历"语义）。
/// write_jar 需要按 parsed 的插入顺序处理条目，普通的 Dictionary 不承诺顺序，
/// 因此这里显式维护一个 List 记录顺序。
/// </summary>
public sealed class OrderedJsonMap : IDictionary<string, JsonNode?>
{
    private readonly Dictionary<string, JsonNode?> _map = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    public JsonNode? this[string key]
    {
        get => _map[key];
        set
        {
            if (!_map.ContainsKey(key))
            {
                _order.Add(key);
            }

            _map[key] = value;
        }
    }

    public ICollection<string> Keys => _order.AsReadOnly();

    public ICollection<JsonNode?> Values => _order.Select(k => _map[k]).ToList();

    public int Count => _map.Count;

    public bool IsReadOnly => false;

    public void Add(string key, JsonNode? value)
    {
        if (_map.ContainsKey(key))
        {
            throw new ArgumentException("重复的键：" + key, nameof(key));
        }

        this[key] = value;
    }

    public void Add(KeyValuePair<string, JsonNode?> item) => Add(item.Key, item.Value);

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    public bool Contains(KeyValuePair<string, JsonNode?> item)
        => _map.TryGetValue(item.Key, out var value) && ReferenceEquals(value, item.Value);

    public bool ContainsKey(string key) => _map.ContainsKey(key);

    public void CopyTo(KeyValuePair<string, JsonNode?>[] array, int arrayIndex)
    {
        foreach (var key in _order)
        {
            array[arrayIndex++] = new KeyValuePair<string, JsonNode?>(key, _map[key]);
        }
    }

    public IEnumerator<KeyValuePair<string, JsonNode?>> GetEnumerator()
    {
        foreach (var key in _order)
        {
            yield return new KeyValuePair<string, JsonNode?>(key, _map[key]);
        }
    }

    public bool Remove(string key)
    {
        if (!_map.Remove(key))
        {
            return false;
        }

        _order.Remove(key);
        return true;
    }

    public bool Remove(KeyValuePair<string, JsonNode?> item) => Remove(item.Key);

    public bool TryGetValue(string key, out JsonNode? value) => _map.TryGetValue(key, out value);

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
