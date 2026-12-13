// ZhUpdateTests.cs —— [zh update] 3 条（对照 tests/test_core.py 第 330-353 行）
//
// "已选中文文件、另外的英文文件也派生中文，不应写出重复条目。"
//
// 逐条对应 test_unselected_zh_update() 里的 3 个 check()。
// 依赖 JarWriter.WriteJar（Core 尚未提供时整组 SKIP，不伪造通过）。

using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>[zh update] 用例组。</summary>
public static class ZhUpdateTests
{
    /// <summary>本组用例条数（与 Python 版对照）。</summary>
    public const int ExpectedCount = 3;

    /// <summary>执行 [zh update] 全部 3 条断言。</summary>
    public static void Run(ITempDirectoryFactory tmpFactory)
    {
        TestFramework.Group("zh update");
        if (!JarWriterAdapter.Available)
        {
            Extra.SkipGroupItems("zh update", ExpectedCount,
                "依赖 JarWriter.WriteJar 的\"同条目既在 changes 又在 extra 时只写一次\"逻辑"
                + "（dotnet/TeaTool.Core/JarWriter.cs），该模块尚在编写中");
            return;
        }

        var tmp = tmpFactory.Create("zhupd-");
        try
        {
            string jar = Path.Combine(tmp, "multi-1.0.jar");
            TestJars.MakeMultiJar(jar);

            // Python: src = T.JarSource(jar); entries, _ = T.scan_lang_entries(jar)
            var src = new JarSource(jar);
            var scan = src.ScanLangEntries();
            var entries = scan.Entries;

            // check("扫描结果不含中文文件", entries == ["assets/a/lang/en_us.json"], str(entries))
            TestFramework.Check("扫描结果不含中文文件",
                Extra.PyListEquals(entries, new[] { "assets/a/lang/en_us.json" }),
                TestFramework.ShowList(entries));

            // Python:
            //   parsed = {"assets/a/lang/en_us.json": {"k": "你好"},
            //             "assets/a/lang/zh_cn.json": {"k": "你好"}}
            var parsed = new OrderedJsonMap
            {
                ["assets/a/lang/en_us.json"] = new JsonObject { ["k"] = "你好" },
                ["assets/a/lang/zh_cn.json"] = new JsonObject { ["k"] = "你好" },
            };
            string outPath = JarWriterAdapter.WriteJar(jar, parsed, tmp, source: src);

            // Python:
            //   names = z.namelist()
            //   zh = json.loads(z.read("assets/a/lang/zh_cn.json").decode("utf-8"))
            var names = File.Exists(outPath) ? TestJars.ReadNames(outPath) : new List<string>();
            var files = File.Exists(outPath) ? TestJars.ReadOutput(outPath) : new Dictionary<string, byte[]>();
            JsonNode? zh = files.TryGetValue("assets/a/lang/zh_cn.json", out var zhBytes)
                ? TestJars.ParseUtf8(zhBytes)
                : null;

            // check("无重复条目", len(names) == len(set(names)), str(names))
            TestFramework.Check("无重复条目",
                names.Count == names.Distinct(StringComparer.Ordinal).Count(),
                TestFramework.ShowList(names));

            // check("中文文件已同步", zh.get("k") == "你好", repr(zh))
            TestFramework.Check("中文文件已同步", Extra.JsonGetString(zh, "k") == "你好", Extra.ShowJson(zh));
        }
        finally
        {
            tmpFactory.Delete(tmp);
        }
    }
}
