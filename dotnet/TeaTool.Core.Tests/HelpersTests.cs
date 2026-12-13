// HelpersTests.cs —— [helpers] 文本工具 23 条（对照 tests/test_core.py 第 43-89 行）
//
// 逐条对应 test_text_helpers() 里的 23 个 check()，用例名完全相同（含中文与英文部分），
// 便于与 Python 版输出直接 diff。
//
// 23 条的分布：
//   needs_translation 4 + 占位符保护 7 + zh_name 2 + make_batches 1 + fill_missing 2
//   + merge_translation 5 + parse_translations 1 + [原文] 后缀清理 1 + 占位符区分 1 = 23

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>[helpers] 文本工具用例组。</summary>
public static class HelpersTests
{
    /// <summary>本组用例条数（与 Python 版对照）。</summary>
    public const int ExpectedCount = 23;

    /// <summary>本组实际已执行（ok + FAIL）的条数。</summary>
    public static int ExecutedCount { get; private set; }

    /// <summary>执行 [helpers] 全部 23 条断言。</summary>
    public static void Run()
    {
        TestFramework.Group("helpers");
        int before = TestFramework.PassedCount + TestFramework.FailedCount;

        // ---------------------------------------------------------------- needs_translation（4 条）
        // 对照 test_core.py 第 45-48 行
        TestFramework.Check("needs_translation 英文", TextUtil.NeedsTranslation("Hello world"));
        TestFramework.Check("needs_translation 中文", !TextUtil.NeedsTranslation("你好"));
        TestFramework.Check("needs_translation 纯符号", !TextUtil.NeedsTranslation("---"));
        TestFramework.Check("needs_translation 空", !TextUtil.NeedsTranslation("   "));

        // ---------------------------------------------------------------- 占位符保护（7 条）
        // 对照 test_core.py 第 50-60 行
        const string src = "Deal %s damage to %1$s and {0} [{name}] §a%02d%%";
        const string good = "对 {0} 和 %1$s 和 {name} §a%02d%% 造成 %s 伤害";
        TestFramework.Check("占位符一致通过", TextUtil.ProtectedOk(src, good),
            Extra.ShowPlaceholder((src, good)));
        TestFramework.Check("占位符缺失拒绝", !TextUtil.ProtectedOk(src, "造成伤害"));

        // 注意：这里的 "\n" 是【真正的换行符】（Python 源码 "a\nb" 中的 \n 即换行 0x0A），
        // 与 [write_jar] 里 tool.tip 的"字面反斜杠 + n"是两回事，不要混淆。
        TestFramework.Check("换行数量不一致拒绝", !TextUtil.ProtectedOk("a\nb", "甲 乙"));
        TestFramework.Check("换行一致通过", TextUtil.ProtectedOk("a\nb", "甲\n乙"));
        TestFramework.Check("JSON 示例不算占位符",
            TextUtil.ProtectedOk("Click {\"text\":\"OK\"} now", "点击 {\"text\":\"OK\"} 开始"));
        TestFramework.Check("非中文译文拒绝", !TextUtil.ProtectedOk("Hello", "Hello"));
        TestFramework.Check("终末颜色码 §r 受保护", TextUtil.ProtectedOk("§rDone", "§r完成"));

        // ---------------------------------------------------------------- zh_name（2 条）
        // 对照 test_core.py 第 62-63 行
        string zh1 = PathUtil.ZhName("assets/a/lang/en_us.json");
        TestFramework.Check("zh_name en_us", zh1 == "assets/a/lang/zh_cn.json", Extra.ShowActual(zh1));
        string zh2 = PathUtil.ZhName("assets/a/lang/en-us.json");
        TestFramework.Check("zh_name en-us", zh2 == "assets/a/lang/zh-cn.json", Extra.ShowActual(zh2));

        // ---------------------------------------------------------------- make_batches（1 条）
        // 对照 test_core.py 第 65-66 行：
        //   len(list(T.make_batches([("e", ("k",), "x"*50, "h"), ("e", ("k2",), "y"*50, "h2")], 1))) == 2
        int batchCount = Extra.CountBatches(new[]
        {
            new Extra.Job("e", new object[] { "k" }, new string('x', 50), "h"),
            new Extra.Job("e", new object[] { "k2" }, new string('y', 50), "h2"),
        }, maxItems: 1);
        TestFramework.Check("分批按条数", batchCount == 2, Extra.ShowActual(batchCount));

        // ---------------------------------------------------------------- fill_missing（2 条）
        // 对照 test_core.py 第 68-74 行
        var outDict = new JsonObject();
        MergeLogic.FillMissing(outDict, new JsonObject { ["a"] = 1, ["b"] = new JsonObject { ["c"] = 2 } });
        MergeLogic.FillMissing(outDict, new JsonObject
        {
            ["a"] = 9,
            ["b"] = new JsonObject { ["c"] = 9, ["d"] = 3 },
        });
        TestFramework.Check("fill_missing 只补缺失键",
            Extra.JsonEquals(outDict, new JsonObject { ["a"] = 1, ["b"] = new JsonObject { ["c"] = 2, ["d"] = 3 } }),
            Extra.ShowJson(outDict));

        var out2 = new JsonObject { ["keep"] = "旧" };
        MergeLogic.FillMissing(out2, new JsonObject { ["keep"] = "新", ["add"] = "新" }, new HashSet<string> { "add" });
        TestFramework.Check("fill_missing 键过滤",
            Extra.JsonEquals(out2, new JsonObject { ["keep"] = "旧", ["add"] = "新" }),
            Extra.ShowJson(out2));

        // ---------------------------------------------------------------- merge_translation（5 条）
        // 对照 test_core.py 第 76-83 行
        var merged = MergeLogic.MergeTranslation(
            new JsonObject { ["a"] = "Apple", ["n"] = 42 },
            new JsonObject { ["a"] = "苹果", ["n"] = 42 });
        TestFramework.Check("merge_translation 以原文为准",
            Extra.PyListEquals(Extra.JsonKeys(merged), new[] { "a", "n" }), Extra.ShowJson(merged));
        string mergedA = Extra.JsonGetString(merged, "a") ?? "<null>";
        TestFramework.Check("merge_translation 替换为中文", mergedA == "苹果", Extra.ShowJson(merged));

        var merged2 = MergeLogic.MergeTranslation(
            new JsonObject { ["a"] = "Apple", ["n"] = 42 },
            new JsonObject { ["a"] = "苹果", ["n"] = 42, ["extra"] = "额外" });
        TestFramework.Check("merge_translation 不新增原文没有的键",
            Extra.PyListEquals(Extra.JsonKeys(merged2), new[] { "a", "n" }), Extra.ShowJson(merged2));

        var nested = MergeLogic.MergeTranslation(
            new JsonObject { ["k"] = new JsonObject { ["s"] = "Hello", ["n"] = 1 } },
            new JsonObject { ["k"] = new JsonObject { ["s"] = "你好" } });
        TestFramework.Check("merge_translation 嵌套保留",
            Extra.JsonEquals(nested, new JsonObject { ["k"] = new JsonObject { ["s"] = "你好", ["n"] = 1 } }),
            Extra.ShowJson(nested));

        // ---------------------------------------------------------------- parse_translations（1 条）
        // 对照 test_core.py 第 85-86 行。
        // parse_translations 属于 Translator 实现（teatool.py 第 1011 行）；Core 的 Translator 尚未提供，
        // 因此该条按 SKIP 处理（打印原因），Core 提供后会自动接入真实调用。
        if (Probe.ParseTranslationsMethod != null)
        {
            CheckParseJsonFence();
        }
        else
        {
            Extra.SkipItem("解析 ```json``` 包裹",
                "依赖 Translator.parse_translations（teatool.py 第 1011 行），Core 的 Translator 尚未提供");
        }

        // ---------------------------------------------------------------- MyMemory 后缀清理（1 条）
        // 对照 test_core.py 第 87 行：T.strip_source_suffix("Hello", "你好 [Hello]") == "你好"
        string stripped = Providers.StripSourceSuffix("Hello", "你好 [Hello]");
        TestFramework.Check("MyMemory [原文] 后缀清理", stripped == "你好", Extra.ShowActual(stripped));

        // ---------------------------------------------------------------- 占位符区分（1 条）
        // 对照 test_core.py 第 88-89 行
        TestFramework.Check("占位符 {name} 与 %(name)s 区分",
            TextUtil.ProtectedOk("Give %(player)s {count} items", "给 %(player)s {count} 个物品"));

        ExecutedCount = TestFramework.PassedCount + TestFramework.FailedCount - before;
        Extra.ReportGroupCount("helpers", ExpectedCount, ExecutedCount);
    }

    /// <summary>
    /// 对照 Python：T.parse_translations('```json\n{"translations":{"1":"甲"}}\n```', {1}) == {1: "甲"}
    /// 这里的 \n 是真正的换行（Python 源码中的普通字符串）。
    /// 同一逻辑也验证"去掉 ```json 围栏"的处理。
    /// </summary>
    private static void CheckParseJsonFence()
    {
        const string content = "```json\n{\"translations\":{\"1\":\"甲\"}}\n```";
        object? result;
        try
        {
            result = Probe.ParseTranslationsMethod!.Invoke(null, new object?[] { content, new HashSet<int> { 1 } });
        }
        catch (System.Reflection.TargetInvocationException exc)
        {
            TestFramework.Check("解析 ```json``` 包裹", false, "调用 parse_translations 抛异常："
                                                          + (exc.InnerException?.Message ?? exc.Message));
            return;
        }

        // 兼容返回 Dictionary<int, string> 或 JsonObject 两种实现
        string? value = null;
        if (result is IDictionary<int, string> dictIntStr && dictIntStr.TryGetValue(1, out var v1))
        {
            value = v1;
        }
        else if (result is JsonObject obj && JsonUtil.AsString(obj["1"]) is { } v2)
        {
            value = v2;
        }

        TestFramework.Check("解析 ```json``` 包裹", value == "甲", Extra.ShowActual(value));
    }
}
