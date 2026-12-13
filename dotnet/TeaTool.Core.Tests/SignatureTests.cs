// SignatureTests.cs —— [signature] 2 条（对照 tests/test_core.py 第 303-327 行）
//
// "MANIFEST 里的签名名可能不带 META-INF/ 前缀，不能误删同名普通条目。"
//
// 逐条对应 test_signature_handling() 里的 2 个 check()。
// 依赖 JarWriter.WriteJar（Core 尚未提供时整组 SKIP，不伪造通过）。

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>[signature] 用例组。</summary>
public static class SignatureTests
{
    /// <summary>本组用例条数（与 Python 版对照）。</summary>
    public const int ExpectedCount = 2;

    /// <summary>执行 [signature] 全部 2 条断言。</summary>
    public static void Run(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("signature");
        if (!JarWriterAdapter.Available)
        {
            Extra.SkipGroupItems("signature", ExpectedCount,
                "依赖 JarWriter.WriteJar 与签名清理逻辑（dotnet/TeaTool.Core/JarWriter.cs），该模块尚在编写中");
            return;
        }

        var tmp = tmpFactory.Create("sig-");
        try
        {
            string jar = Path.Combine(tmp, "signed-1.0.jar");
            TestJars.MakeSignedJar(jar);

            // Python:
            //   src = T.JarSource(jar)
            //   parsed = {"assets/demo/lang/en_us.json": {"item.minecraft.apple": "苹果"}}
            //   out = T.write_jar(jar, parsed, tmp, remove_sig=T.signature_entries(jar), source=src)
            var src = new JarSource(jar);
            var removeSig = src.SignatureEntries();
            var parsed = new OrderedJsonMap
            {
                ["assets/demo/lang/en_us.json"] = new JsonObject
                {
                    ["item.minecraft.apple"] = "苹果",
                },
            };
            string outPath = JarWriterAdapter.WriteJar(jar, parsed, tmp, removeSig, src);

            // Python: names = set(read_output(out))
            var names = File.Exists(outPath)
                ? new HashSet<string>(TestJars.ReadOutput(outPath).Keys, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var sortedNames = names.OrderBy(n => n, StringComparer.Ordinal).ToList();

            // check("签名文件已删除",
            //       "META-INF/DEMO.SF" not in names and "META-INF/DEMO.RSA" not in names, str(sorted(names)))
            TestFramework.Check("签名文件已删除",
                !names.Contains("META-INF/DEMO.SF") && !names.Contains("META-INF/DEMO.RSA"),
                TestFramework.ShowList(sortedNames));

            // check("同名普通条目保留", "assets/demo/DEMO.EC" in names, str(sorted(names)))
            TestFramework.Check("同名普通条目保留", names.Contains("assets/demo/DEMO.EC"),
                TestFramework.ShowList(sortedNames));
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }
}
