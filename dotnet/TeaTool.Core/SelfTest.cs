using System.Text;

namespace TeaTool.Core;

/// <summary>
/// 核心工具的最小自测入口（不依赖任何外部测试框架，也不需要 Main 入口——类库不允许有 Main）。
///
/// 用法：在 .test-tmp 下建一个临时控制台工程引用本类库，调用 SelfTest.Run()，
/// 返回值 0 表示全部通过。断言逐条对照 tests/test_core.py 的 [helpers] 段。
/// </summary>
public static class SelfTest
{
    private static int _failed;

    /// <summary>运行全部骨架自测，返回失败条数（0 = 全部通过）。</summary>
    public static int Run()
    {
        _failed = 0;
        TestTextHelpers();
        TestPathHelpers();
        TestJsonUtil();
        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "ALL TESTS PASSED" : $"FAILED: {_failed}");
        return _failed;
    }

    // ------------------------------------------------------------ 断言工具

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            Console.WriteLine($"  ok   {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine(string.IsNullOrEmpty(detail) ? $"  FAIL {name}" : $"  FAIL {name} {detail}");
        }
    }

    private static void CheckEq(string name, string expected, string actual)
        => Check(name, expected == actual, $"(期望 {Show(expected)} / 实际 {Show(actual)})");

    private static void CheckEq(string name, bool expected, bool actual)
        => Check(name, expected == actual, $"(期望 {expected} / 实际 {actual})");

    private static string Show(string s) => "\"" + s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

    // -------------------------------------------------------- tests/test_core.py [helpers]

    private static void TestTextHelpers()
    {
        Console.WriteLine("[helpers] 文本工具");

        // needs_translation（test_core.py 第 45-48 行）
        Check("needs_translation 英文", TextUtil.NeedsTranslation("Hello world") == true);
        Check("needs_translation 中文", TextUtil.NeedsTranslation("你好") == false);
        Check("needs_translation 纯符号", TextUtil.NeedsTranslation("---") == false);
        Check("needs_translation 空", TextUtil.NeedsTranslation("   ") == false);

        // 占位符保护（test_core.py 第 50-60 行）
        const string src = "Deal %s damage to %1$s and {0} [{name}] §a%02d%%";
        const string good = "对 {0} 和 %1$s 和 {name} §a%02d%% 造成 %s 伤害";
        Check("占位符一致通过", TextUtil.ProtectedOk(src, good),
            TextUtil.PlaceholderStats(src) + " vs " + TextUtil.PlaceholderStats(good));
        Check("占位符缺失拒绝", TextUtil.ProtectedOk(src, "造成伤害") == false);
        Check("换行数量不一致拒绝", TextUtil.ProtectedOk("a\nb", "甲 乙") == false);
        Check("换行一致通过", TextUtil.ProtectedOk("a\nb", "甲\n乙") == true);
        Check("JSON 示例不算占位符", TextUtil.ProtectedOk("Click {\"text\":\"OK\"} now", "点击 {\"text\":\"OK\"} 开始") == true);
        Check("非中文译文拒绝", TextUtil.ProtectedOk("Hello", "Hello") == false);
        Check("终末颜色码 §r 受保护", TextUtil.ProtectedOk("§rDone", "§r完成") == true);
        Check("占位符 {name} 与 %(name)s 区分",
            TextUtil.ProtectedOk("Give %(player)s {count} items", "给 %(player)s {count} 个物品") == true);

        // zh_name（test_core.py 第 62-63 行）
        CheckEq("zh_name en_us", "assets/a/lang/zh_cn.json", PathUtil.ZhName("assets/a/lang/en_us.json"));
        CheckEq("zh_name en-us", "assets/a/lang/zh-cn.json", PathUtil.ZhName("assets/a/lang/en-us.json"));

        // --- 以下是补充的边界用例，用于锁死与 Python 的等价性 ---

        // src 的占位符多重集必须与预期完全相同（防止正则行为漂移）。
        // 注意 SortedDictionary 用 Ordinal 排序：'%'(0x25) < '{'(0x7B) < '§'(0xA7)。
        var srcTokens = string.Join("|", TextUtil.ProtectedTokens(src).Select(p => $"{p.Key}*{p.Value}"));
        CheckEq("占位符多重集（含嵌套 §、双重 {0}）",
            "%%*1|%02d*1|%1$s*1|%s*1|{0}*2|{name}*1|§a*1", srcTokens);

        // BRACE_TOKEN_RE 不能把 JSON 示例当占位符
        Check("JSON 对象不产生占位符",
            TextUtil.ProtectedTokens("{\"text\":\"OK\"}").Count == 0,
            "实际 " + string.Join(",", TextUtil.ProtectedTokens("{\"text\":\"OK\"}").Keys));
        Check("{name} 被识别为占位符",
            TextUtil.ProtectedTokens("{name}").TryGetValue("{name}", out var n) && n == 1);
        Check("超过 20 字符的花括号不算占位符",
            TextUtil.ProtectedTokens("{" + new string('a', 21) + "}").Count == 0);

        // % 系列：与 Python 实测一致
        Check("%-s 被识别", TextUtil.ProtectedTokens("%-s").ContainsKey("%-s"));
        Check("%1 dollars 不匹配（字符类无前瞻，%1 后需跟字母）",
            TextUtil.ProtectedTokens("%1 dollars").Count == 0);
        Check("%%%s 拆成 % + %s",
            TextUtil.ProtectedTokens("%%%s").Count == 2
            && TextUtil.ProtectedTokens("%%%s").ContainsKey("%%")
            && TextUtil.ProtectedTokens("%%%s").ContainsKey("%s"));

        // Unicode 数字：Python 的 \d 在 str 模式下是 Unicode 语义，.NET 的 \d 亦匹配 Unicode Nd，
        // 因此两侧行为一致（实测 Python: re.compile(r"\d").match("\u0661") == True）。
        Check("ASCII 数字算 %n$s 序号", TextUtil.ProtectedTokens("%1$s").ContainsKey("%1$s"));
        Check("ASCII 数字算 {n} 占位符", TextUtil.ProtectedTokens("{12}").ContainsKey("{12}"));
        Check("Unicode 数字（阿拉伯-印度 Nd）也算 %n$s 序号（Python 同）",
            TextUtil.ProtectedTokens("%١$s").ContainsKey("%١$s"));
        Check("Unicode 数字也会被通用花括号占位符收集（Python 同为 2：TOKEN 的 {n} + BRACE 各一次）",
            TextUtil.ProtectedTokens("{١}").TryGetValue("{١}", out var arabicCount) && arabicCount == 2);
        Check("无空格 NBSP 不影响占位符匹配",
            TextUtil.ProtectedTokens("\u00a0a").Count == 0);

        // needs_translation 保持 Python 的宽松行为：非拉丁非 CJK 一律不翻译
        Check("needs_translation 希腊字母（Python 亦为 False）", TextUtil.NeedsTranslation("αβγ") == false);
        Check("needs_translation 假名（Python 亦为 False）", TextUtil.NeedsTranslation("こんにちは") == false);
        Check("needs_translation 数字", TextUtil.NeedsTranslation("12345") == false);
        Check("needs_translation 拉丁扩展字母", TextUtil.NeedsTranslation("café") == true);
        // 注意：§a§l 里的 'a' 是 [A-Za-z] 字母，Python 返回 True（会拿去翻译），这里保持一致
        Check("needs_translation 纯格式码（Python 亦为 True）", TextUtil.NeedsTranslation("§a§l") == true);
        // CJK 范围边界：\u3400-\u9fff
        Check("CJK 下界 U+3400", TextUtil.HasCjk("\u3400") == true);
        Check("CJK 上界 U+9FFF", TextUtil.HasCjk("\u9fff") == true);
        Check("CJK 扩展 A U+4DBF 在范围内", TextUtil.HasCjk("\u4dbf") == true);
        Check("超出 U+9FFF 不算 CJK", TextUtil.HasCjk("\ua000") == false);
        Check("全角标点不算 CJK", TextUtil.HasCjk("，。！") == false);

        // protected_ok 的"纯空白译文"必须拒绝（Python 的 dst.strip() 判定）
        Check("纯空白译文拒绝", TextUtil.ProtectedOk("Hello", "   ") == false);
        Check("纯中文无占位符原文通过", TextUtil.ProtectedOk("Hello", "你好") == true);
        Check("译文空串拒绝", TextUtil.ProtectedOk("Hello", "") == false);
        Check("多占位符少一个拒绝", TextUtil.ProtectedOk("%s %s", "甲 %s") == false);
        Check("占位符重复次数不同拒绝", TextUtil.ProtectedOk("%s", "甲 %s %s") == false);
        Check("换行数多一个拒绝", TextUtil.ProtectedOk("a\nb", "甲\n乙\n丙") == false);
        // Python 的 str.count("\n") 只数 \n，\r 不算
        Check("\\r 不计入换行数", TextUtil.PlaceholderStats("a\rb").Newlines == 0);
        Check("\\r\\n 计 1 个换行", TextUtil.PlaceholderStats("a\r\nb").Newlines == 1);

        // norm_text 与 Python 的近似程度
        CheckEq("norm_text 压缩空白并小写", "hello world", TextUtil.NormText("  Hello   World \n"));
        // U+3000（全角空格）与 U+00A0（NBSP）在 Python 里都算空白
        CheckEq("norm_text 全角空格也算空白", "a b", TextUtil.NormText("\u3000a\u00a0b\u3000"));
        CheckEq("norm_text U+001C 分隔符算空白", "a b", TextUtil.NormText("a\u001cb"));
        // 近似：casefold 的 ß->ss 展开 .NET 做不到
        Check("norm_text ß（近似差异：Python casefold 为 ss）", TextUtil.NormText("ß") == "ß",
            "实际 " + Show(TextUtil.NormText("ß")));

        // 空白判定的边界：U+180E / U+200B 在 Python 里不是空白
        Check("U+200B 不是空白（不 strip）",
            TextUtil.NormText("\u200bA").Length == 2, "实际 " + Show(TextUtil.NormText("\u200bA")));
    }

    // ------------------------------------------------------------ 路径工具

    private static void TestPathHelpers()
    {
        Console.WriteLine();
        Console.WriteLine("[paths] 路径工具");
        CheckEq("posix_base 正常", "en_us.json", PathUtil.PosixBase("assets/a/lang/en_us.json"));
        CheckEq("posix_base 无分隔符", "x.json", PathUtil.PosixBase("x.json"));
        CheckEq("posix_base 尾斜杠得空串", "", PathUtil.PosixBase("a/b/"));

        Check("is_lang_entry 标准路径", PathUtil.IsLangEntry("assets/mod/lang/en_us.json"));
        // 嵌套虚拟路径以 "outer.jar!/" 开头，不满足 startswith("assets/")，
        // 因此 is_lang_entry 对它返回 False（Python 同样如此，嵌套条目由 nested_lang_entries 负责）
        Check("is_lang_entry 嵌套虚拟路径不算（Python 同）",
            PathUtil.IsLangEntry("outer.jar!/assets/mod/lang/en_us.json") == false);
        Check("is_lang_entry 排除 zh_cn", PathUtil.IsLangEntry("assets/mod/lang/zh_cn.json") == false);
        Check("is_lang_entry 排除任何 zh 开头", PathUtil.IsLangEntry("assets/mod/lang/zhtw.json") == false);
        Check("is_lang_entry 大写扩展名仍算", PathUtil.IsLangEntry("assets/mod/lang/en_us.JSON"));
        Check("is_lang_entry 缺 /lang/ 不算", PathUtil.IsLangEntry("assets/mod/en_us.json") == false);
        Check("is_lang_entry 非 assets 前缀不算", PathUtil.IsLangEntry("data/mod/lang/en_us.json") == false);

        Check("is_english_entry en_us", PathUtil.IsEnglishEntry("assets/mod/lang/en_us.json"));
        Check("is_english_entry en-us", PathUtil.IsEnglishEntry("assets/mod/lang/en-us.json"));
        Check("is_english_entry en_gb", PathUtil.IsEnglishEntry("a/b/en_gb.json"));
        Check("is_english_entry en-gb", PathUtil.IsEnglishEntry("en-gb.json"));
        Check("is_english_entry 大写不匹配（Python lower 后才比较，故大写应匹配）",
            PathUtil.IsEnglishEntry("A/B/EN_US.JSON"));

        // zh_name 的 rpartition 语义
        CheckEq("zh_name 无目录", "zh_cn.json", PathUtil.ZhName("en_us.json"));
        CheckEq("zh_name 大写转小写", "assets/a/lang/zh_cn.json", PathUtil.ZhName("assets/a/lang/EN_US.JSON"));
        CheckEq("zh_name 无 en 段回退", "assets/a/lang/zh_cn.json", PathUtil.ZhName("assets/a/lang/foo.json"));
        CheckEq("zh_name 根目录斜杠不拼前导斜杠", "zh_cn.json", PathUtil.ZhName("/en_us.json"));
        CheckEq("zh_name 嵌套路径",
            "outer.jar!/assets/a/lang/zh_cn.json",
            PathUtil.ZhName("outer.jar!/assets/a/lang/en_us.json"));
        // en_us 与 en-us 同时出现时 en_us 优先（与 Python 的 if/elif 顺序一致）
        CheckEq("zh_name en_us 优先级高于 en-us",
            "d/zh_cn-en-us.json", PathUtil.ZhName("d/en_us-en-us.json"));

        // modid_of
        CheckEq("modid_of 标准", "mymod", PathUtil.ModidOf("assets/mymod/lang/en_us.json"));
        CheckEq("modid_of 嵌套", "mymod", PathUtil.ModidOf("nested.jar!/assets/mymod/lang/en_us.json"));
        CheckEq("modid_of 多层嵌套取最后一段", "mymod",
            PathUtil.ModidOf("a.jar!/b.jar!/assets/mymod/lang/en_us.json"));
        CheckEq("modid_of 非 assets 回退 basename", "en_us.json",
            PathUtil.ModidOf("data/whatever/en_us.json"));
        CheckEq("modid_of 两段不足回退", "lang", PathUtil.ModidOf("assets/lang"));

        // 与 Python 实测结果逐条对照（见程序末尾的交叉校验说明）
        Console.WriteLine("  --  以下为与 Python 实测的交叉校验值 --");
        CheckEq("交叉 1 zh_name(assets/a/lang/en_us.json)", "assets/a/lang/zh_cn.json",
            PathUtil.ZhName("assets/a/lang/en_us.json"));
        CheckEq("交叉 2 modid_of(assets/mymod/lang/en_us.json)", "mymod",
            PathUtil.ModidOf("assets/mymod/lang/en_us.json"));
    }

    // ------------------------------------------------------------ JsonUtil

    private static void TestJsonUtil()
    {
        Console.WriteLine();
        Console.WriteLine("[json] JSON 工具");

        // 键序保持
        const string srcJson = "{\"z\":1,\"a\":{\"y\":2,\"b\":3},\"m\":4}";
        var node = JsonUtil.Parse(srcJson)!;
        string keys = string.Join(",", ((System.Text.Json.Nodes.JsonObject)node).Select(p => p.Key));
        CheckEq("保持顶层键序", "z,a,m", keys);
        var inner = (System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonObject)node)["a"]!;
        CheckEq("保持嵌套键序", "y,b", string.Join(",", inner.Select(p => p.Key)));
        CheckEq("往返后键序不变", "{\"z\":1,\"a\":{\"y\":2,\"b\":3},\"m\":4}",
            JsonUtil.DumpString(node, indent: false));

        // 中文不转义
        var zh = JsonUtil.Parse("{\"k\":\"中文值\\n换行\"}");
        string zhText = Encoding.UTF8.GetString(JsonUtil.Dump(zh, indent: true));
        Check("中文不被转义为 \\uXXXX", !zhText.Contains("\\u", StringComparison.Ordinal), zhText);
        Check("中文原样保留", zhText.Contains("中文值", StringComparison.Ordinal), zhText);
        Check("BOM 化解析", JsonUtil.DumpString(JsonUtil.Parse(new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.UTF8.GetBytes("{\"a\":1}")).ToArray()), indent: false) == "{\"a\":1}");

        // 字符串形式的 BOM
        CheckEq("字符串 BOM 化解析", "{\"a\":1}", JsonUtil.DumpString(JsonUtil.Parse("\uFEFF{\"a\":1}"), indent: false));

        // 数字精度往返（不能退化成 double）
        const string bigNum = "{\"n\":123456789012345678901234567890,\"f\":1.500,\"e\":1e10}";
        CheckEq("大整数/浮点原文往返", bigNum, JsonUtil.DumpString(JsonUtil.Parse(bigNum), indent: false));

        // 已知差异：Python 的 json 会把 1.500 归一化成 1.5、1e10 归一化成 10000000000.0，
        // 而 JsonNode 保留源文件数字原文。这里锁定"保原文"的行为，便于验收时逐条对照。
        CheckEq("数字原文保留（Python 会归一化为 1.5）", "1.500",
            ((System.Text.Json.Nodes.JsonObject)JsonUtil.Parse(bigNum)!)
                ["f"]!.ToJsonString());
        Console.WriteLine("  --  与 Python 的数字输出差异：C# 保留源文件原文，Python 经 float 归一化 --");

        // 2 空格缩进（对照 Python indent=2）
        var indented = JsonUtil.DumpString(JsonUtil.Parse("{\"a\":1,\"b\":[2,3]}"), indent: true);
        string[] lines = indented.Split('\n');
        Check("缩进为 2 空格", lines.Length >= 2 && lines[1].StartsWith("  \"", StringComparison.Ordinal),
            indented.Replace("\n", "\\n"));
        Check("无尾随换行", !indented.EndsWith('\n'));
        Check("UTF-8 字节无 BOM", JsonUtil.Dump(zh, true).Length > 0 && JsonUtil.Dump(zh, true)[0] != 0xEF);

        TestJsonNewLines();

        // DeepClone 独立于原节点
        var orig = (System.Text.Json.Nodes.JsonObject)JsonUtil.Parse("{\"a\":\"x\",\"l\":[1,2]}")!;
        var clone = (System.Text.Json.Nodes.JsonObject)JsonUtil.DeepClone(orig)!;
        clone["a"] = "改";
        ((System.Text.Json.Nodes.JsonArray)clone["l"]!)[0] = 99;
        Check("DeepClone 改动不影响原节点",
            orig["a"]!.GetValue<string>() == "x"
            && ((System.Text.Json.Nodes.JsonArray)orig["l"]!)[0]!.GetValue<int>() == 1);
        CheckEq("DeepClone 内容一致（键序）", "{\"a\":\"x\",\"l\":[1,2]}",
            JsonUtil.DumpString(JsonUtil.DeepClone(JsonUtil.Parse("{\"a\":\"x\",\"l\":[1,2]}")), indent: false));
        Check("DeepClone(null) 为 null", JsonUtil.DeepClone(null) is null);

        // AsString 只对 JSON 字符串生效
        var mixed = (System.Text.Json.Nodes.JsonObject)JsonUtil.Parse("{\"s\":\"文本\",\"n\":42,\"b\":true}")!;
        Check("AsString 字符串", JsonUtil.AsString(mixed["s"]) == "文本");
        Check("AsString 数字返回 null", JsonUtil.AsString(mixed["n"]) is null);
        Check("AsString 布尔返回 null", JsonUtil.AsString(mixed["b"]) is null);

        // 文件读写往返（含 BOM 容错）
        string dir = Path.Combine(Path.GetTempPath(), "teatool-core-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "bom.json");
            byte[] payload = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\"键\":\"值\",\"序\":2}")).ToArray();
            File.WriteAllBytes(path, payload);
            var fromFile = JsonUtil.ReadFile(path);
            CheckEq("ReadFile 容忍 BOM", "{\"键\":\"值\",\"序\":2}", JsonUtil.DumpString(fromFile, indent: false));

            string outPath = Path.Combine(dir, "out.json");
            JsonUtil.WriteFile(outPath, fromFile, indent: true);
            Check("WriteFile 无 BOM", File.ReadAllBytes(outPath)[0] != 0xEF);
            CheckEq("WriteFile -> ReadFile 往返", "{\"键\":\"值\",\"序\":2}",
                JsonUtil.DumpString(JsonUtil.ReadFile(outPath), indent: false));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响结论
            }
        }

        // 非法 JSON 应抛 JsonException
        bool threw = false;
        try
        {
            JsonUtil.Parse("{不是 JSON}");
        }
        catch (System.Text.Json.JsonException)
        {
            threw = true;
        }

        Check("非法 JSON 抛 JsonException", threw);
    }

    // ------------------------------------------------------------ 换行符 / 与 Python 逐字节一致

    /// <summary>
    /// 验证 Dump 系列输出的换行符固定为 "\n"（LF），且与 Python json.dumps 逐字节一致。
    ///
    /// 参考值由本机 Python 3.14 实测得到：
    ///   json.dumps({"a": {"b": "中文"}}, ensure_ascii=False, indent=2)
    ///   == '{\n  "a": {\n    "b": "中文"\n  }\n}'
    ///   字节 = 7b 0a 2020 2261 223a ...（无 0d，即无 CR）
    ///   长度 34
    /// 修复前 System.Text.Json 在 Windows 下会输出 \r\n，与本参考不一致。
    /// </summary>
    private static void TestJsonNewLines()
    {
        Console.WriteLine();
        Console.WriteLine("[json] 换行符与 Python 逐字节一致");

        // ---- 用户指定的验证用例 ----
        var sample = JsonUtil.Parse("{\"a\":{\"b\":\"中文\"}}");
        byte[] bytesForJar = JsonUtil.DumpJsonBytesForJar(sample);
        string textForJar = Encoding.UTF8.GetString(bytesForJar);

        // Python 的精确期望值
        const string pyExpected = "{\n  \"a\": {\n    \"b\": \"中文\"\n  }\n}";
        CheckEq("DumpJsonBytesForJar 与 Python json.dumps 逐字节一致（字符串形式）", pyExpected, textForJar);

        // Python 实测字节（保证不是靠字符串比对碰巧通过）
        byte[] pyExpectedBytes = Encoding.UTF8.GetBytes(pyExpected);
        Check("与 Python 期望字节数组完全相同",
            bytesForJar.AsSpan().SequenceEqual(pyExpectedBytes),
            $"C#={Convert.ToHexString(bytesForJar)}\n        PY={Convert.ToHexString(pyExpectedBytes)}");
        Check("字节长度与 Python 一致（34）", bytesForJar.Length == 34, $"实际 {bytesForJar.Length}");

        // 关键：不得出现 CR
        Check("DumpJsonBytesForJar 不含 CR (0x0D)", Array.IndexOf(bytesForJar, (byte)0x0D) < 0,
            "十六进制 " + Convert.ToHexString(bytesForJar));
        Check("DumpJsonBytesForJar 不含 \\r 字符", !textForJar.Contains('\r', StringComparison.Ordinal));

        // ---- Dump() / DumpString() 也必须走同样的换行归一化（平台无关） ----
        Check("Dump(indent:true) 不含 CR", Array.IndexOf(JsonUtil.Dump(sample, true), (byte)0x0D) < 0);
        Check("DumpString(indent:true) 不含 \\r", !JsonUtil.DumpString(sample, true).Contains('\r'));
        CheckEq("Dump 与 DumpJsonBytesForJar 字节一致（同为 indent=2）",
            Convert.ToHexString(JsonUtil.DumpJsonBytesForJar(sample)),
            Convert.ToHexString(JsonUtil.Dump(sample, true)));

        // WriteFile 落盘也必须用 LF
        string dir = Path.Combine(Path.GetTempPath(), "teatool-lf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "lf.json");
            JsonUtil.WriteFile(path, sample, indent: true);
            byte[] written = File.ReadAllBytes(path);
            Check("WriteFile 落盘不含 CR", Array.IndexOf(written, (byte)0x0D) < 0,
                "十六进制 " + Convert.ToHexString(written));
            CheckEq("WriteFile 落盘与 Python 期望字节一致", Convert.ToHexString(pyExpectedBytes),
                Convert.ToHexString(written));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响结论
            }
        }

        // ---- 复杂嵌套：与 Python 实测字符串比对 ----
        var complexNode = JsonUtil.Parse(
            "{\"z\":1,\"a\":{\"y\":2,\"b\":[1,2,{\"k\":\"值\"}]},\"m\":[true,false,null]}");
        const string complexExpected =
            "{\n  \"z\": 1,\n  \"a\": {\n    \"y\": 2,\n    \"b\": [\n      1,\n      2,\n      {\n        \"k\": \"值\"\n      }\n    ]\n  },\n  \"m\": [\n    true,\n    false,\n    null\n  ]\n}";
        CheckEq("复杂嵌套（数组/布尔/null）与 Python 一致",
            complexExpected, Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(complexNode)));
        Check("复杂嵌套不含 CR",
            Array.IndexOf(JsonUtil.DumpJsonBytesForJar(complexNode), (byte)0x0D) < 0);

        // ---- 空容器与转义字符：与 Python 实测一致 ----
        CheckEq("空对象 {} 与 Python 一致（单行无换行）", "{}",
            Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(JsonUtil.Parse("{}"))));
        CheckEq("空数组 [] 与 Python 一致", "[]",
            Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(JsonUtil.Parse("[]"))));
        CheckEq("嵌套空容器与 Python 一致", "{\n  \"a\": {},\n  \"b\": []\n}",
            Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(JsonUtil.Parse("{\"a\":{},\"b\":[]}"))));

        // 字符串值内部的 \t \n " \\ 与 <0x20 控制字符的转义方式须与 Python 一致。
        // 参考值由 Python 3.14 实测：json.dumps(json.loads(...), ensure_ascii=False, indent=2)
        //   -> '{\n  "t": "tab\\there",\n ... "u": "\\u0001\x7f",\n  "emoji": "🎉"\n}'
        // 注意两点区别（PyJsonEncoder 已对齐）：
        //   1. U+007F 不被转义（Python 只在 <0x20 与 " \ 上转义；.NET 默认编码器会转成 \u007F）
        //   2. emoji 原样输出 UTF-8（.NET 默认编码器会转成 \uD83C\uDF89 代理对）
        var escNode = JsonUtil.Parse(
            "{\"t\":\"tab\\there\",\"n\":\"line1\\nline2\",\"q\":\"he said \\\"hi\\\"\",\"bs\":\"a\\\\b\",\"u\":\"\\u0001\\u007f\",\"emoji\":\"🎉\"}");
        string escExpected =
            "{\n  \"t\": \"tab\\there\",\n  \"n\": \"line1\\nline2\",\n  \"q\": \"he said \\\"hi\\\"\",\n  \"bs\": \"a\\\\b\",\n  \"u\": \"\\u0001" + "\u007f" + "\",\n  \"emoji\": \"🎉\"\n}";
        CheckEq("转义形式与 Python 一致（含 \\u0001 / U+007F 原样 / emoji 原样）",
            escExpected, Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(escNode)));

        // 逐字节核对上面这组转义输出（Python 实测 hex，长度 123 字节）
        const string escPyHex =
            "7b0a20202274223a20227461625c7468657265222c0a2020226e223a20226c696e65315c6e6c696e6532222c0a"
            + "20202271223a202268652073616964205c2268695c22222c0a2020226273223a2022615c5c62222c0a20202275223a"
            + "20225c75303030317f222c0a202022656d6f6a69223a2022f09f8e89220a7d";
        Check("转义输出与 Python 字节完全一致",
            Convert.ToHexString(JsonUtil.DumpJsonBytesForJar(escNode)).ToLowerInvariant() == escPyHex,
            "C#=" + Convert.ToHexString(JsonUtil.DumpJsonBytesForJar(escNode)).ToLowerInvariant());

        // U+007F 不得被转义成 \u007F
        Check("U+007F 原样输出（不被转义）",
            !Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(escNode)).Contains("\\u007f", StringComparison.OrdinalIgnoreCase));
        // emoji 不得被转义成代理对
        Check("emoji 原样输出（不转成代理对）",
            !Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(escNode)).Contains("\\ud83c", StringComparison.OrdinalIgnoreCase));

        // 所有 U+0000-U+001F 都必须被转义（与 Python 一致）
        var ctrlNode = JsonUtil.Parse("{\"c\":\"\\u0000\\u0001\\u001f\\b\\f\\n\\r\\t\"}");
        string ctrlText = Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(ctrlNode));
        Check("全部控制字符被转义（\\u0000 \\u0001 \\u001f \\b \\f \\n \\r \\t）",
            ctrlText == "{\n  \"c\": \"\\u0000\\u0001\\u001f\\b\\f\\n\\r\\t\"\n}", Show(ctrlText));

        // 字符串值里真实出现的 "\r" 必须被转义成 "\\r" 两个字符，不能被换行归一化误伤
        var crNode = JsonUtil.Parse("{\"k\":\"a\\rb\"}");
        string crText = Encoding.UTF8.GetString(JsonUtil.DumpJsonBytesForJar(crNode));
        Check("字符串内的 \\r 被正确转义（未被归一化误伤）",
            crText == "{\n  \"k\": \"a\\rb\"\n}", Show(crText));
        Check("整体仍不含真实 CR 字符", !crText.Contains('\r', StringComparison.Ordinal));

        // indent:false 的紧凑输出同样平台无关
        Check("紧凑输出不含 \\r",
            !JsonUtil.DumpString(complexNode, indent: false).Contains('\r'));

        // 与 Python 结果的整体 diff 结论提示
        Console.WriteLine("  --  结论：Dump / DumpString / DumpJsonBytesForJar / WriteFile 换行均为 LF，已与 Python 逐字节对齐 --");
        Console.WriteLine("  --  仅数字原文（如 1.500、1e10）与 Python 的 float 归一化存在已知差异（见 DumpJsonBytesForJar 注释）--");
    }
}
