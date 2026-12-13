// TestFramework.cs —— 极简断言框架（零 NuGet 依赖）
//
// 对照 tests/test_core.py 的 check() / _mkdtemp() / FAILS / ALL TESTS PASSED，
// 输出格式与 Python 版保持一致：
//      [helpers]
//        ok   needs_translation 英文
//        FAIL 占位符一致通过 detail
//      ...
//      ALL TESTS PASSED        （全部通过，进程退出码 0）
//      FAILED: N               （有失败，随后逐条列出用例名，进程退出码 1）
//
// 另外提供"整组跳过"（[cli] / [cli errors]，C# 核心没有 CLI）：
//      --   跳过 [cli]（C# 核心无 CLI，跳过）原因：……
// 跳过【不计入通过、不计入失败】，与 Python 版对照时会明确列出。

using System.Text;

namespace TeaTool.Core.Tests;

/// <summary>断言框架：计数、输出、临时目录管理。</summary>
public static class TestFramework
{
    /// <summary>失败用例名（顺序与失败发生顺序一致，对应 Python 的 FAILS 列表）。</summary>
    private static readonly List<string> Fails = new();

    /// <summary>已执行的 ok 用例数。</summary>
    private static int _passed;

    /// <summary>跳过的分组（用例名 -&gt; 原因），对应没有 CLI 的 [cli] / [cli errors]。</summary>
    private static readonly List<(string Name, int Count, string Reason)> Skips = new();

    // ---------------------------------------------------------------- 对外属性

    /// <summary>是否全部通过。</summary>
    public static bool AllPassed => Fails.Count == 0;

    /// <summary>ok 数。</summary>
    public static int PassedCount => _passed;

    /// <summary>失败数。</summary>
    public static int FailedCount => Fails.Count;

    /// <summary>失败用例名列表（只读快照）。</summary>
    public static IReadOnlyList<string> FailedNames => Fails;

    /// <summary>跳过总数（用例条数之和）。</summary>
    public static int SkippedCount
    {
        get
        {
            int total = 0;
            foreach (var skip in Skips)
            {
                total += skip.Count;
            }

            return total;
        }
    }

    // ---------------------------------------------------------------- 分组与断言

    /// <summary>打印分组标题（对应 Python 的 print("[helpers]")）。</summary>
    public static void Group(string name)
    {
        Console.WriteLine($"[{name}]");
    }

    /// <summary>
    /// 单条断言（对应 Python 的 check(name, cond, detail="")）。
    /// 通过打印 "  ok   name"，失败打印 "  FAIL name detail" 并记入失败列表。
    /// </summary>
    public static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            _passed++;
            Console.WriteLine($"  ok   {name}");
            return;
        }

        Fails.Add(name);
        Console.WriteLine(string.IsNullOrEmpty(detail) ? $"  FAIL {name}" : $"  FAIL {name} {detail}");
    }

    /// <summary>
    /// 断言相等（值），失败时给出"期望 / 实际"详情。用于 "结果 == 期望值" 型用例。
    /// </summary>
    public static void CheckEquals<T>(string name, T expected, T actual)
    {
        bool ok = EqualityComparer<T>.Default.Equals(expected, actual);
        Check(name, ok, ok ? "" : $"(期望 {Show(expected)} / 实际 {Show(actual)})");
    }

    /// <summary>记录一组被跳过的用例（不伪造通过，不计入任何计数）。</summary>
    public static void SkipGroup(string name, int count, string reason)
    {
        Skips.Add((name, count, reason));
        Console.WriteLine($"[{name}]");
        Console.WriteLine($"  --   跳过 {name}（C# 核心无 CLI，跳过）共 {count} 条");
        Console.WriteLine($"       原因：{reason}");
    }

    /// <summary>记录整组跳过（供 Extra.SkipGroupItems 使用）。</summary>
    public static void RecordSkipGroup(string group, int count, string reason) => Skips.Add((group, count, reason));

    /// <summary>记录单条跳过（供 Extra.SkipItem 使用，按当前分组计数）。</summary>
    public static void RecordSkip(string name, string reason) => Skips.Add(("单条:" + name, 1, reason));

    /// <summary>
    /// 输出结论并返回进程退出码（0 = 全部通过，1 = 有失败）。
    /// 对照 Python 版结尾：
    ///     if FAILS: print("FAILED: %d"); for name: print(" - " + name); sys.exit(1)
    ///     print("ALL TESTS PASSED")
    /// </summary>
    public static int Finish()
    {
        Console.WriteLine();
        Console.WriteLine($"统计：ok {_passed} 条，FAIL {Fails.Count} 条，跳过 {SkippedCount} 条"
                          + (Skips.Count > 0 ? "（" + string.Join("、", Skips.ConvertAll(s => $"[{s.Name}] {s.Count} 条")) + "）" : ""));
        if (Fails.Count > 0)
        {
            Console.WriteLine($"FAILED: {Fails.Count}");
            foreach (var name in Fails)
            {
                Console.WriteLine(" - " + name);
            }

            return 1;
        }

        Console.WriteLine("ALL TESTS PASSED");
        return 0;
    }

    // ---------------------------------------------------------------- 展示

    /// <summary>把值渲染成一行文本（字符串会转义控制字符，便于定位失败原因）。</summary>
    public static string Show(object? value) => value switch
    {
        null => "None",
        bool b => b ? "True" : "False",
        string s => ShowString(s),
        byte[] bytes => ShowBytes(bytes),
        System.Collections.IEnumerable seq and not string => "[" + string.Join(", ", SeqShow(seq)) + "]",
        _ => value.ToString() ?? "",
    };

    /// <summary>字符串转义（对照 Python repr 的可用部分：\r \n \t 与控制字符）。</summary>
    public static string ShowString(string s)
    {
        var sb = new StringBuilder();
        sb.Append('"');
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u" + ((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>字节数组的十六进制展示（过长时截断）。</summary>
    public static string ShowBytes(byte[] bytes)
    {
        string hex = Convert.ToHexString(bytes.Length > 64 ? bytes.AsSpan(0, 64).ToArray() : bytes).ToLowerInvariant();
        return bytes.Length > 64 ? $"bytes<{bytes.Length}> {hex}…" : $"bytes<{bytes.Length}> {hex}";
    }

    private static IEnumerable<string> SeqShow(System.Collections.IEnumerable seq)
    {
        int i = 0;
        foreach (var item in seq)
        {
            if (i++ >= 40)
            {
                yield return "…";
                yield break;
            }

            yield return Show(item);
        }
    }

    /// <summary>把路径列表渲染成 Python 列表风格（便于与 Python 的 str(list) 对照）。</summary>
    public static string ShowList(IEnumerable<string> items) => Show(items.ToList());
}
