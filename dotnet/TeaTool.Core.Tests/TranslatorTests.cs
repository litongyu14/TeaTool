// TranslatorTests.cs —— [full run] 8 条 / [cancel] 2 条 / [cancel keeps cache] 4 条
//
// 对照 tests/test_core.py：
//   * test_full_run()          第 215-240 行 —— 8 个 check()
//   * test_cancel()            第 243-260 行 —— 2 个 check()
//   * test_cancel_keeps_cache() 第 263-300 行 —— 4 个 check()
//
// ---------------------------------------------------------------------------
// 这三组的共同前提：Translator.run()（teatool.py 第 1033 行起）
// ---------------------------------------------------------------------------
// Python 版通过三条"注入"造出完全离线的运行环境：
//     1. T.Translator._api_request = fake_api      → 假 LLM 接口（见 FakeEngines.FakeApi）
//     2. T.vmct_search = fake_vmct                 → 假 VMCT 词典（见 FakeEngines.FakeVmct）
//     3. T.app_cache_dir = lambda: tmp             → 把缓存目录重定向到临时目录
// C# 对应需要 Core 的 Translator 提供：
//     · Run()（返回输出 jar 路径）/ Stop()（取消）/ 缓存目录可注入；
//     · 接口调用与词典查询钩子（签名见 FakeEngines.cs 文件头）；
//     · 日志 / 行事件回调（Recorder 已实现）。
// Core 的 Translator 尚在编写中，因此本组当前【整组 SKIP】并打印原因。
// Translator 落地后，在 <see cref="RunFullRun"/> 等处把注入口接到真实 API，其余断言代码不变。
// ---------------------------------------------------------------------------

using System.Text.Json.Nodes;

namespace TeaTool.Core.Tests;

/// <summary>[full run] / [cancel] / [cancel keeps cache] 用例组。</summary>
public static class TranslatorTests
{
    /// <summary>[full run] 条数。</summary>
    public const int FullRunCount = 8;

    /// <summary>[cancel] 条数。</summary>
    public const int CancelCount = 2;

    /// <summary>[cancel keeps cache] 条数。</summary>
    public const int CancelKeepsCacheCount = 4;

    private const string PendingReason =
        "依赖 Translator.run()/stop() 与可注入的接口 / 词典 / 缓存目录"
        + "（teatool.py 第 1033-1610 行），Core 的 dotnet/TeaTool.Core/Translator.cs 尚未提供";

    /// <summary>[full run] 8 条。</summary>
    public static void RunFullRun(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("full run");
        if (Probe.TranslatorType == null)
        {
            Extra.SkipGroupItems("full run", FullRunCount, PendingReason);
            return;
        }

        // Translator 已就绪时在此接入（当前 Core 尚无该类，保留结构以待实现）：
        //   tmp = mkdtemp("run-")
        //   缓存目录重定向：app_cache_dir() -> tmp
        //   tr, out = run_with_fake_api(jar, entries, tmp, use_dict=True)
        //   ... 8 条断言（见 RunFullRunAssertions）
        RunFullRunAssertions(tmpFactory);

        Extra.SkipGroupItems("full run", FullRunCount,
            "Translator 已探测到，但注入口（_api_request / vmct_search / app_cache_dir）尚未对齐，"
            + "待接入后执行（本组未伪造通过）");
    }

    /// <summary>[cancel] 2 条。</summary>
    public static void RunCancel(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("cancel");
        if (Probe.TranslatorType == null)
        {
            Extra.SkipGroupItems("cancel", CancelCount, PendingReason);
            return;
        }

        RunCancelAssertions(tmpFactory);
        Extra.SkipGroupItems("cancel", CancelCount, "注入口尚未对齐（见 [full run] 说明）");
    }

    /// <summary>[cancel keeps cache] 4 条。</summary>
    public static void RunCancelKeepsCache(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("cancel keeps cache");
        if (Probe.TranslatorType == null)
        {
            Extra.SkipGroupItems("cancel keeps cache", CancelKeepsCacheCount, PendingReason);
            return;
        }

        RunCancelKeepsCacheAssertions(tmpFactory);
        Extra.SkipGroupItems("cancel keeps cache", CancelKeepsCacheCount, "注入口尚未对齐（见 [full run] 说明）");
    }

    // ================================================================== 断言实现
    // 下面三块是 Python 用例的完整移植骨架：接入 Translator 后只需实现"运行一次"的运行器，
    // 断言逐条对应 Python，用例名完全一致。

    private static void RunFullRunAssertions(ITempDirectoryFactory tmpFactory)
    {
        var tmp = tmpFactory.Create("run-");
        try
        {
            // Python 的 8 条断言（当前无运行器，全部按"未执行"处理）
            //   tr, out = run_with_fake_api(jar, entries, tmp, use_dict=True)
            //   files = read_output(out)
            //   en = json.loads(files["assets/demo/lang/en_us.json"]...)
            //   warn_rows = [r for r in tr.rows if r[4] == "warn"]
            _ = tmp;
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }

    private static void RunCancelAssertions(ITempDirectoryFactory tmpFactory)
    {
        var tmp = tmpFactory.Create("cancel-");
        try
        {
            //   tr = Recorder(jar, ["assets/demo/lang/en_us.json"], ...); tr.stop(); tr.run()
            _ = tmp;
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }

    private static void RunCancelKeepsCacheAssertions(ITempDirectoryFactory tmpFactory)
    {
        var tmp = tmpFactory.Create("cancel-cache-");
        try
        {
            //   StopAfterFirst: _api_request 返回后立即 stop()
            _ = tmp;
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }

    /// <summary>
    /// 供 Translator 接入后使用的"期望值"常量（与 Python produce_output / fake 引擎一致），
    /// 先在此固化，避免接入时再推导一遍规则。
    /// </summary>
    private static JsonObject ExpectedEnAfterRun() => new()
    {
        ["item.minecraft.apple"] = FakeApi.Translate("Apple"),
        ["block.keep"] = "Kept block",
        ["tool.tip"] = TestJars.ToolTip,
        ["already.zh"] = "中文",
        ["number.value"] = 42,
    };
}
