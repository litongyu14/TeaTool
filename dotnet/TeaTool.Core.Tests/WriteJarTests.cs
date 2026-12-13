// WriteJarTests.cs —— [write_jar] 12 条（对照 tests/test_core.py 第 130-163 行）
//
// 逐条对应 test_write_jar() 里的 12 个 check()，用例名完全相同。
//
// 【依赖说明】本组全部依赖 JarWriter.WriteJar（Core 的 JarWriter 由另一位 agent 编写中）。
// 若 TeaTool.Core 里还没有 JarWriter，本组用例整组 SKIP 并打印原因（经 Probe 反射探测），
// 绝不以"构造替身实现"的方式伪造通过；JarWriter 落地后无需改动本文件即可自动执行。

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>[write_jar] 用例组。</summary>
public static class WriteJarTests
{
    /// <summary>本组用例条数（与 Python 版对照）。</summary>
    public const int ExpectedCount = 12;

    /// <summary>执行 [write_jar] 全部 12 条断言。</summary>
    public static void Run(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("write_jar");
        if (!JarWriterAdapter.Available)
        {
            Extra.SkipGroupItems("write_jar", ExpectedCount,
                "依赖 JarWriter.WriteJar（dotnet/TeaTool.Core/JarWriter.cs），该模块尚在编写中");
            return;
        }

        var tmp = tmpFactory.Create("write-");
        try
        {
            string jar = Path.Combine(tmp, "demo-1.0.jar");
            TestJars.MakeJar(jar);

            // Python: entries, _ = T.scan_lang_entries(jar)
            var scan = OutputProducer.ScanLang(jar);
            var entries = scan.Entries;

            // check("扫描到 2 个语言文件", len(entries) == 2, str(entries))
            TestFramework.Check("扫描到 2 个语言文件", entries.Count == 2, TestFramework.ShowList(entries));

            // check("扫描到嵌套条目", any("!/" in e for e in entries))
            TestFramework.Check("扫描到嵌套条目", entries.Any(e => e.Contains("!/", StringComparison.Ordinal)),
                TestFramework.ShowList(entries));

            // out = produce_output(jar, tmp)
            string outPath = OutputProducer.ProduceOutput(jar, tmp);

            // check("输出文件存在", out.exists(), str(out))
            TestFramework.Check("输出文件存在", File.Exists(outPath), Extra.ShowActual(outPath));

            var files = File.Exists(outPath) ? TestJars.ReadOutput(outPath) : new Dictionary<string, byte[]>();

            // Python: root = json.loads(files["assets/demo/lang/en_us.json"]...)
            JsonNode? root = files.TryGetValue("assets/demo/lang/en_us.json", out var rootBytes)
                ? TestJars.ParseUtf8(rootBytes)
                : null;

            // Python: zh = json.loads(files["assets/demo/lang/zh_cn.json"]...)
            JsonNode? zh = files.TryGetValue("assets/demo/lang/zh_cn.json", out var zhBytes)
                ? TestJars.ParseUtf8(zhBytes)
                : null;

            // check("保留纹理条目", "assets/demo/textures/x.png" in files)
            TestFramework.Check("保留纹理条目", files.ContainsKey("assets/demo/textures/x.png"),
                TestFramework.ShowList(files.Keys));

            // check("保留 MANIFEST", "META-INF/MANIFEST.MF" in files)
            TestFramework.Check("保留 MANIFEST", files.ContainsKey("META-INF/MANIFEST.MF"),
                TestFramework.ShowList(files.Keys));

            // check("en_us 已写入译文", root.get("item.minecraft.apple") == "苹果", repr(root))
            TestFramework.Check("en_us 已写入译文", Extra.JsonGetString(root, "item.minecraft.apple") == "苹果",
                Extra.ShowJson(root));

            // check("en_us 保留未翻译条目", root.get("already.zh") == "中文" and root.get("number.value") == 42)
            // 注意 number.value == 42：C# 侧要用数值比较（JsonNode 的数字是 JsonValue，
            // 直接 == 比较会走引用/字符串语义，必须按 decimal 取值后再比）。
            decimal? numberValue = Extra.JsonGetNumber(root, "number.value");
            TestFramework.Check("en_us 保留未翻译条目",
                Extra.JsonGetString(root, "already.zh") == "中文" && numberValue == 42m,
                Extra.ShowJson(root));

            // check("en_us 保留原文键顺序", list(root) == list(EN_PAYLOAD), repr(list(root)))
            var rootKeys = Extra.JsonKeys(root);
            TestFramework.Check("en_us 保留原文键顺序",
                Extra.PyListEquals(rootKeys, TestJars.EnPayloadKeys),
                TestFramework.ShowList(rootKeys));

            // check("zh_cn 原键保留", zh.get("block.keep") == "保留方块", repr(zh))
            TestFramework.Check("zh_cn 原键保留", Extra.JsonGetString(zh, "block.keep") == "保留方块",
                Extra.ShowJson(zh));

            // check("zh_cn 丢弃原文已无的旧键", "extra.old" not in zh, repr(zh))
            TestFramework.Check("zh_cn 丢弃原文已无的旧键", !Extra.JsonHas(zh, "extra.old"), Extra.ShowJson(zh));

            // 嵌套 jar 内的语言文件：
            //   with zipfile.ZipFile(io.BytesIO(files["META-INF/jarjar/nested.jar"])) as zi:
            //       inner = {n: zi.read(n) for n in zi.namelist()}
            var inner = files.TryGetValue("META-INF/jarjar/nested.jar", out var innerBytes)
                ? TestJars.ReadZip(innerBytes)
                : new Dictionary<string, byte[]>();

            // check("嵌套 jar 已重写",
            //       json.loads(inner["assets/nest/lang/en_us.json"]...)["nest.key"] == "嵌套文本 %d")
            JsonNode? innerEn = inner.TryGetValue("assets/nest/lang/en_us.json", out var innerEnBytes)
                ? TestJars.ParseUtf8(innerEnBytes)
                : null;
            TestFramework.Check("嵌套 jar 已重写",
                Extra.JsonGetString(innerEn, "nest.key") == TestJars.NestTextZh,
                TestFramework.ShowList(inner.Keys));

            // check("嵌套 jar 新增 zh_cn", "assets/nest/lang/zh_cn.json" in inner)
            TestFramework.Check("嵌套 jar 新增 zh_cn", inner.ContainsKey("assets/nest/lang/zh_cn.json"),
                TestFramework.ShowList(inner.Keys));

            // entries2, _ = T.scan_lang_entries(jar); check("原 jar 未被修改", entries2 == entries)
            var scan2 = OutputProducer.ScanLang(jar);
            TestFramework.Check("原 jar 未被修改", Extra.PyListEquals(scan2.Entries, entries),
                TestFramework.ShowList(scan2.Entries));

            Extra.ReportGroupCount("write_jar", ExpectedCount, ExpectedCount);
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }
}
