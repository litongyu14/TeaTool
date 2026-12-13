// Probe.cs —— 能力探测（核心模块"是否已落地"的运行时判断）
//
// 背景下这个仓库里 Core 由多位 agent 并行编写：JarWriter / Translator 在自测工程建立时
// 可能还不存在。为了做到：
//   · 已落地的模块 —— 立即执行对应用例；
//   · 尚未落地的模块 —— 整组明确 SKIP（打印原因，不伪造通过）；
//   · 落地之后 —— 不改一行测试代码就能自动开始执行；
// 这里用【纯运行时反射探测】类型与成员是否存在，不做任何编译期假设。
//
// 注意：这不改变"零 NuGet、只用 ProjectReference"的约束。
// 反射只用于"探测 + 延迟调用"，真正的断言逻辑全部写在各自的 *Tests.cs 里。

using System.Reflection;

namespace TeaTool.Core.Tests;

/// <summary>核心能力探测结果。</summary>
public static class Probe
{
    private static readonly Assembly CoreAssembly = typeof(TeaTool.Core.PathUtil).Assembly;

    /// <summary>
    /// JarWriter 的 write_jar 静态方法（对照 teatool.py 的 write_jar）。
    /// 为 null 表示 Core 尚未提供 JarWriter。
    /// </summary>
    public static MethodInfo? WriteJarMethod { get; } = FindWriteJar();

    /// <summary>
    /// write_jar 的"探测签名"是否已确认。不是 null 即表示 JarWriter 已可用。
    /// （命名为 JarWriterConstructed 以明确语义：已能构造出写入能力）
    /// </summary>
    public static MethodInfo? JarWriterConstructed => WriteJarMethod;

    /// <summary>Translator 类型（Core 尚未提供时为 null）。</summary>
    public static Type? TranslatorType { get; } = CoreAssembly.GetType("TeaTool.Core.Translator", throwOnError: false);

    /// <summary>parse_translations（对照 teatool.py 第 1011 行），Core 提供时为对应的静态方法。</summary>
    public static MethodInfo? ParseTranslationsMethod { get; } = FindParseTranslations();

    /// <summary>make_batches（对照 teatool.py 第 614 行），Core 提供时为对应的静态方法。</summary>
    public static MethodInfo? MakeBatchesMethod { get; } = FindStaticMethod("make_batches") ?? FindStaticMethod("MakeBatches");

    /// <summary>vmct_search（对照 teatool.py 第 643 行）。</summary>
    public static MethodInfo? VmctSearchMethod { get; } = FindStaticMethod("vmct_search") ?? FindStaticMethod("VmctSearch");

    /// <summary>Core 是否提供客户端 CLI 入口（对照 teatool.py 的 --cli）。</summary>
    public static bool HasCli
    {
        get
        {
            foreach (var name in new[] { "TeaTool.Core.Cli", "TeaTool.Core.CliRunner", "TeaTool.Core.CliOutput" })
            {
                if (CoreAssembly.GetType(name, throwOnError: false) != null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>列出探测结果（在报告开头打印，便于一眼看出哪些模块已就绪）。</summary>
    public static void PrintSummary()
    {
        Console.WriteLine("核心模块探测：");
        Console.WriteLine($"  JarWriter.WriteJar : {(WriteJarMethod != null ? "已就绪" : "未提供（[write_jar]/[signature]/[zh update] 将跳过）")}");
        Console.WriteLine($"  Translator         : {(TranslatorType != null ? "已就绪" : "未提供（[full run]/[cancel]/[cancel keeps cache] 将跳过）")}");
        Console.WriteLine($"  vmct_search        : {(VmctSearchMethod != null ? "已就绪（[full run] 将使用真实词典扫描入口）" : "未提供")}");
        Console.WriteLine($"  parse_translations : {(ParseTranslationsMethod != null ? "已就绪" : "未提供（[helpers] 对应 1 条将跳过）")}");
        Console.WriteLine($"  客户端 CLI         : {(HasCli ? "已就绪" : "无（[cli]/[cli errors] 跳过）")}");
        Console.WriteLine();
    }

    private static MethodInfo? FindWriteJar()
    {
        var type = CoreAssembly.GetType("TeaTool.Core.JarWriter", throwOnError: false);
        if (type == null)
        {
            return null;
        }

        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name != "WriteJar" && method.Name != "write_jar")
            {
                continue;
            }

            var ps = method.GetParameters();
            // 形如 WriteJar(string jar, IDictionary<string, JsonNode?> parsed, string outdir, ...)
            if (ps.Length >= 3
                && ps[0].ParameterType == typeof(string)
                && ps[1].ParameterType.IsGenericType
                && ps[1].ParameterType.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                && ps[2].ParameterType == typeof(string))
            {
                return method;
            }
        }

        return null;
    }

    private static MethodInfo? FindParseTranslations()
    {
        if (TranslatorType != null)
        {
            foreach (var method in TranslatorType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name == "ParseTranslations" || method.Name == "parse_translations")
                {
                    return method;
                }
            }
        }

        return FindStaticMethod("ParseTranslations") ?? FindStaticMethod("parse_translations");
    }

    /// <summary>在 Core 程序集的所有公开类型里找同名静态方法。</summary>
    private static MethodInfo? FindStaticMethod(string name)
    {
        foreach (var type in CoreAssembly.GetExportedTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (string.Equals(method.Name, name, StringComparison.Ordinal))
                {
                    return method;
                }
            }
        }

        return null;
    }
}
