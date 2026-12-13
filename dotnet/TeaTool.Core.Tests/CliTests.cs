// CliTests.cs —— [cli errors] 1 条 / [cli] 4 条（对照 tests/test_core.py 第 356-382 行）
//
// ⚠ 关于"跳过"的说明（重要）
// ---------------------------------------------------------------------------
// Python 版这两组通过【子进程】运行 `python teatool.py --cli`，向 stdin 写入配置行，
// 然后校验 stdout 上的协议事件：
//     [cli errors]  jar=C:/nope/x.jar          → 退出码 1 且输出含 "FAIL"
//     [cli]         jar=... outdir=... 等      → 退出码 0；stdout 含 STATUS / OUTPATH；
//                                              最后一行以 DONE 开头
//
// C# 侧没有 CLI：
//   · dotnet/TeaTool.Core 是【纯类库】，没有 Main、没有 --cli 入口；
//   · 整个仓库里也没有任何 C# 控制台程序模拟该协议（TeaTool.Client 只负责【解析】Python
//     子进程输出的协议事件，不是 CLI 本身）。
// 因此这 5 条用例在 C# 侧【没有可执行对象】，只能跳过。
//
// 这里【不会】用"调用 Core 里某个方法并假装它是 CLI"的方式凑数——那既不是 Python 用例验证的东西，
// 也会给人"5 条已通过"的错觉。跳过条目不进入 ok 计数，结论里会单独列出。

namespace TeaTool.Core.Tests;

/// <summary>[cli errors] / [cli] 用例组（C# 核心无 CLI，跳过）。</summary>
public static class CliTests
{
    /// <summary>[cli errors] 条数。</summary>
    public const int CliErrorsCount = 1;

    /// <summary>[cli] 条数。</summary>
    public const int CliCount = 4;

    /// <summary>[cli errors] 1 条：跳过并说明原因。</summary>
    public static void RunCliErrors()
    {
        TestFramework.SkipGroup("cli errors", CliErrorsCount,
            "Python 版通过子进程执行 `teatool.py --cli`，输入 jar=C:/nope/x.jar 后断言"
            + "「退出码 == 1 且输出含 FAIL」。C# 核心是纯类库（无 Main / 无 --cli 协议实现），"
            + "没有对应的可执行对象，故跳过（不伪造通过）。");
    }

    /// <summary>[cli] 4 条：跳过并说明原因。</summary>
    public static void RunCli()
    {
        TestFramework.SkipGroup("cli", CliCount,
            "Python 版通过子进程执行 `teatool.py --cli`，用「自定义接口」指向 http://127.0.0.1:9/{text}"
            + "（必然连接失败）跑完整流程，然后断言 4 件事：退出码 0、stdout 含 STATUS、含 OUTPATH、"
            + "最后一行以 DONE 开头。C# 核心没有 CLI 入口、也不产出这些协议事件，故跳过（不伪造通过）。");
    }
}
