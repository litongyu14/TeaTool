// FakeEngines.cs —— 假翻译引擎（可注入设计）
//
// 对照 tests/test_core.py 第 167-212 行：
//   * Recorder(T.Translator)  —— 记录 logs / rows / calls，call_api() 用【确定性规则】造假译文
//   * fake_api —— 替换 Translator._api_request（LLM 接口调用）
//   * fake_vmct —— 替换 vmct_search（VMCT 词典查询）
//
// ---------------------------------------------------------------------------
// C# 版的可注入设计
// ---------------------------------------------------------------------------
// Python 用 monkeypatch 直接替换模块级函数；C# 不宜 monkeypatch，因此 Core 的 Translator
// 应当暴露以下【可注入钩子】（本文件即按此契约实现 Fake* 类，Translator 完成后直接接入）：
//
//   1. 假 LLM 接口（对应 _api_request / Recorder.call_api）
//        Task<Dictionary<int, string>> FakeApiAsync(
//            IReadOnlyDictionary<string, string> glossary,
//            IReadOnlyList<(int Index, string Text)> items,
//            CancellationToken ct)
//      —— 返回"下标 -> 译文"，只包含"译文里出现 CJK"的项（与 Python 的 out 构造一致）。
//
//   2. 假 VMCT 词典（对应 vmct_search）
//        Task<IReadOnlyList<FakeVmctHit>> FakeVmctAsync(string text, CancellationToken ct)
//      —— "Apple" 命中一条 苹果；其余返回空。
//
// 这两个钩子都不访问网络，保证自测完全离线。
// 另外 <see cref="Recorder"/> 实现 Core 的日志/状态/进度/行回调契约（ILogSink 等），
// 把 Python 版 Recorder 的 logs / rows / calls 字段原样搬过来。
// ---------------------------------------------------------------------------

using System.Text.RegularExpressions;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>VMCT 词典命中项（对照 Python vmct_search 返回的字典字段）。</summary>
public sealed class FakeVmctHit
{
    public string OriginName { get; init; } = "";

    public string TransName { get; init; } = "";

    public string Frequency { get; init; } = "";

    public string AllMods { get; init; } = "";

    public override string ToString() => $"{OriginName}->{TransName}(freq={Frequency},mods={AllMods})";
}

/// <summary>
/// 假翻译引擎（LLM 接口 + VMCT 词典），对应 Python 的 fake_api / fake_vmct。
///
/// 【关键：造假译文的规则必须与 Python 完全一致】Python 版：
/// <code>
/// translated = (v["t"].replace("Apple", "苹果").replace("Deals", "造成")
///               .replace("damage", "伤害").replace("Nested", "嵌套")
///               .replace("text", "文本"))
/// if T.CJK_RE.search(translated):
///     out[int(k)] = translated + "（译）"
/// </code>
/// 顺序至关重要（先 Apple 再 Deals…），C# 的 string.Replace 与 Python str.replace 同为"全部替换"，
/// 语义一致。CJK_RE = [\u3400-\u9fff]。
/// </summary>
public sealed class FakeApi
{
    /// <summary>替换映射，顺序与 Python 的链式 replace 完全一致。</summary>
    private static readonly (string From, string To)[] Replacements =
    {
        ("Apple", "苹果"),
        ("Deals", "造成"),
        ("damage", "伤害"),
        ("Nested", "嵌套"),
        ("text", "文本"),
    };

    private static readonly Regex CjkRegex = new("[\\u3400-\\u9fff]", RegexOptions.CultureInvariant);

    /// <summary>接口被调用的次数（对照 Python Recorder.calls）。</summary>
    public int Calls { get; private set; }

    /// <summary>
    /// 对应 Recorder.call_api(items)：只产出"含 CJK 的译文"，并追加"（译）"后缀。
    /// <paramref name="items"/> 为 (下标, 原文) 列表。
    /// </summary>
    public Dictionary<int, string> CallApi(IEnumerable<(int Index, string Text)> items)
    {
        Calls++;
        var result = new Dictionary<int, string>();
        foreach (var (index, text) in items)
        {
            string translated = Translate(text);
            if (CjkRegex.IsMatch(translated))
            {
                result[index] = translated + "（译）";
            }
        }

        return result;
    }

    /// <summary>按 Python 的链式 replace 规则生成假译文。</summary>
    public static string Translate(string text)
    {
        string translated = text ?? "";
        foreach (var (from, to) in Replacements)
        {
            translated = translated.Replace(from, to, StringComparison.Ordinal);
        }

        return translated;
    }

    // 注：完整"翻译引擎"（含分批、占位符校验、改写回写）本文件暂不提供——
    // 目标工程的职责是与 Python 的 produce_output() 对照，见 OutputProducer.cs。
    // Core 的 Translator 落地后，应在此处补上：
    //     Task<Dictionary<int, string>> ApiRequestAsync(
    //         IReadOnlyDictionary<string, string>? glossary,
    //         IEnumerable<(int Index, string Text)> items, CancellationToken ct)
    // 以便把本类注入 Translator 的接口调用钩子（签名见文件头）。
}

/// <summary>
/// 假 VMCT 词典，对应 Python 的 fake_vmct：
/// <code>
/// def fake_vmct(text, timeout=15):
///     if text == "Apple":
///         return [{"origin_name": "Apple", "trans_name": "苹果",
///                  "frequency": "10", "all_mods": "demo"}]
///     return []
/// </code>
/// </summary>
public sealed class FakeVmct
{
    /// <summary>词典被查询的次数。</summary>
    public int Calls { get; private set; }

    /// <summary>返回假命中列表；参数列表与 Python vmct_search(text, timeout=15) 对应。</summary>
    public IReadOnlyList<FakeVmctHit> Search(string text, double timeout = 15)
    {
        Calls++;
        if (text == "Apple")
        {
            return new[]
            {
                new FakeVmctHit
                {
                    OriginName = "Apple",
                    TransName = "苹果",
                    Frequency = "10",
                    AllMods = "demo",
                },
            };
        }

        return Array.Empty<FakeVmctHit>();
    }

    /// <summary>异步包装，便于作为 Core Translator 的"词典查询钩子"注入。</summary>
    public Task<IReadOnlyList<FakeVmctHit>> SearchAsync(
        string text, double timeout = 15, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Search(text, timeout));
    }
}

/// <summary>
/// 记录器，对应 Python 的 Recorder(T.Translator)：
/// 拦截 log / row 回调，记录本次运行产生的日志与行事件，用于断言。
/// </summary>
public sealed class Recorder
{
    /// <summary>(level, msg)，对照 Python 的 self.logs。</summary>
    public List<(string Level, string Msg)> Logs { get; } = new();

    /// <summary>(entry, path, src, dst, level)，对照 Python 的 self.rows。</summary>
    public List<RowRecord> Rows { get; } = new();

    /// <summary>接口调用次数（由注入的 <see cref="FakeApi"/> 提供真实计数）。</summary>
    public FakeApi Api { get; } = new();

    /// <summary>词典。</summary>
    public FakeVmct Vmct { get; } = new();

    /// <summary>对应 self.log(msg, level="info")。</summary>
    public void Log(string msg, string level = "info") => Logs.Add((level, msg));

    /// <summary>对应 self.row(entry, path, src, dst, level)。</summary>
    public void Row(string entry, object[] path, string src, string dst, string level)
        => Rows.Add(new RowRecord(entry, path, src, dst, level));

    /// <summary>"有被翻译的行"（对应 Python 的 any(r[4] == "ok" and r[2] != r[3] for r in tr.rows)）。</summary>
    public bool HasTranslatedRow() => Rows.Any(r => r.Level == "ok" && r.Src != r.Dst);

    /// <summary>"有占位符错误行"（对应 Python 的 r[4] == "warn"）。</summary>
    public List<RowRecord> WarnRows() => Rows.Where(r => r.Level == "warn").ToList();
}

/// <summary>
/// 一行翻译记录（对照 Python Recorder.rows 里的 5 元组 (entry, path, src, dst, level)）。
/// path 与 Python 一致：对象键为 string，数组下标为 int。
/// </summary>
public sealed record RowRecord(string Entry, object[] Path, string Src, string Dst, string Level)
{
    /// <summary>是否翻译成功（level == "ok"）。</summary>
    public bool IsOk => Level == "ok";

    public override string ToString()
        => $"(entry={Entry}, path={TestFramework.Show(Path)}, src={TestFramework.Show(Src)}, "
           + $"dst={TestFramework.Show(Dst)}, level={Level})";
}
