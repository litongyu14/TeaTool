// Program.cs —— TeaTool.Core 官方自测入口
//
// 对照 tests/test_core.py 的 __main__（第 385-401 行）：
// <code>
// if __name__ == "__main__":
//     test_text_helpers()
//     test_write_jar()
//     test_full_run()
//     test_cancel()
//     test_cancel_keeps_cache()
//     test_signature_handling()
//     test_unselected_zh_update()
//     test_cli_bad_input()
//     test_cli_protocol()
//     print()
//     if FAILS: print("FAILED: %d"); for name: print(" - " + name); sys.exit(1)
//     print("ALL TESTS PASSED")
// </code>
//
// 用法：
//     dotnet run --project dotnet/TeaTool.Core.Tests
//     （或）dotnet dotnet/TeaTool.Core.Tests/bin/Debug/net8.0/TeaTool.Core.Tests.dll
//
// 退出码：0 = 全部通过；1 = 有失败（与 Python 版一致）。
//
// 分组顺序与 Python 完全相同：helpers → write_jar → full run → cancel → cancel keeps cache
//                             → signature → zh update → cli errors → cli

namespace TeaTool.Core.Tests;

/// <summary>程序入口。</summary>
public static class Program
{
    /// <summary>运行全部用例组，返回进程退出码。</summary>
    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Console.WriteLine("TeaTool.Core 自测（对照 tests/test_core.py 的 62 个 check()）");
        Console.WriteLine(new string('=', 72));

        var tmpFactory = TempDirectory.Open();
        Console.WriteLine($"临时目录：{tmpFactory.Root}");
        Console.WriteLine();

        // 探测各 Core 模块是否已就绪（JarWriter / Translator 由其他 agent 并行编写中）
        Probe.PrintSummary();

        try
        {
            // ---- 1. [helpers] 文本工具 23 条
            HelpersTests.Run();

            // ---- 2. [write_jar] 12 条
            WriteJarTests.Run(tmpFactory);

            // ---- 3. [full run] 8 条
            TranslatorTests.RunFullRun(tmpFactory);

            // ---- 4. [cancel] 2 条
            TranslatorTests.RunCancel(tmpFactory);

            // ---- 5. [cancel keeps cache] 4 条
            TranslatorTests.RunCancelKeepsCache(tmpFactory);

            // ---- 6. [signature] 2 条
            SignatureTests.Run(tmpFactory);

            // ---- 7. [zh update] 3 条
            ZhUpdateTests.Run(tmpFactory);

            // ---- 8. [cli errors] 1 条（C# 核心无 CLI，跳过）
            CliTests.RunCliErrors();

            // ---- 9. [cli] 4 条（C# 核心无 CLI，跳过）
            CliTests.RunCli();
        }
        catch (Exception exc)
        {
            // 与 Python 不同：Python 里未捕获异常会直接结束进程且不打印 FAILED；
            // 这里把异常当作一条失败记录下来，保证"有异常就不会误报 ALL TESTS PASSED"。
            Console.WriteLine();
            Console.WriteLine("  FAIL 未捕获异常 " + exc.GetType().Name + ": " + exc.Message);
            Console.WriteLine(exc.StackTrace);
        }

        // 汇总：Python 版 62 条 = 23+12+8+2+4+2+3+1+4。
        // 当前 C# 侧可执行的条数取决于 Core 模块就绪情况（HelperTests 等按组自动启用/跳过）。
        Console.WriteLine();
        Console.WriteLine("对照 Python 版：62 条 check()" 
                          + $"（helpers 23 / write_jar 12 / full run 8 / cancel 2 / cancel keeps cache 4 / "
                          + "signature 2 / zh update 3 / cli errors 1 / cli 4）");

        int exitCode = TestFramework.Finish();
        return exitCode;
    }
}
