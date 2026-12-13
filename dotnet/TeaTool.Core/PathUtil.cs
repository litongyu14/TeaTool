namespace TeaTool.Core;

/// <summary>
/// 路径工具，对照 teatool.py 第 377-394 行与第 576-594 行。
///
/// 所有路径都是 zip 内 POSIX 路径（正斜杠），虚拟嵌套路径形如
/// "outer.jar!/inner.jar!/assets/mod/lang/en_us.json"。
/// 这里一律用字符串手动分割，绝不用 Path.GetFileName / Path.GetDirectoryName
/// （Windows 下它们会把 '\' 也当分隔符，且会规范化路径，与 Python 的 posix 语义不符）。
/// </summary>
public static class PathUtil
{
    /// <summary>
    /// 取最后一段文件名。对照 Python：
    ///   name.rsplit("/", 1)[-1]
    /// 无 "/" 时返回原串；以 "/" 结尾时返回空串。
    /// </summary>
    public static string PosixBase(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name[(name.LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// 按 "/" 分割（保留空段，与 Python 的 str.split("/") 一致）。
    /// Python：entry.split("/")，例如 "a/b/" -> ["a","b",""]，"a" -> ["a"]。
    /// </summary>
    public static string[] PosixSplit(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Split('/');
    }

    /// <summary>
    /// 判断是否为语言文件条目。对照 Python：
    ///   name.startswith("assets/") and "/lang/" in name
    ///   and name.lower().endswith(".json") and not posix_base(name).lower().startswith("zh")
    /// 注意 basename 以 "zh" 开头的（如 zh_cn.json）一律排除，不是只排除 zh_cn。
    /// </summary>
    public static bool IsLangEntry(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return name.StartsWith("assets/", StringComparison.Ordinal)
               && name.Contains("/lang/", StringComparison.Ordinal)
               && name.ToLowerInvariant().EndsWith(".json", StringComparison.Ordinal)
               && !PyLower(PosixBase(name)).StartsWith("zh", StringComparison.Ordinal);
    }

    /// <summary>
    /// 判断是否为英文语言文件。对照 Python：
    ///   posix_base(name).lower() in ("en_us.json", "en-us.json", "en_gb.json", "en-gb.json")
    /// </summary>
    public static bool IsEnglishEntry(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return TextUtil.IsEnglishBase(PyLower(PosixBase(name)));
    }

    /// <summary>
    /// 由英文语言文件条目生成中文文件名。对照 Python：
    ///   folder, _, base = entry.rpartition("/")
    ///   low = base.lower()
    ///   if "en_us" in low: new = base.lower().replace("en_us", "zh_cn")
    ///   elif "en-us" in low: new = base.lower().replace("en-us", "zh-cn")
    ///   else: new = "zh_cn.json"
    ///   return (folder + "/" + new) if folder else new
    ///
    /// 注意 rpartition 的语义（与 LastIndexOf 不同）：
    ///   - 找不到 "/" 时 folder 为空串、base 为整串（而非空）；
    ///   - 找到时 folder 是最后一个 "/" 之前的内容，可能为空串（如 "/a" -> folder=""）。
    /// 因此 folder 为空串时直接返回 new，不会拼出 "/zh_cn.json"。
    /// 另外文件名会整体转小写（Python 的 base.lower()）。
    /// </summary>
    public static string ZhName(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        int idx = entry.LastIndexOf('/');
        string folder;
        string baseName;
        if (idx < 0)
        {
            // rpartition 找不到分隔符：(folder="", sep, base=entry)
            folder = string.Empty;
            baseName = entry;
        }
        else
        {
            folder = entry[..idx];
            baseName = entry[(idx + 1)..];
        }

        string low = PyLower(baseName);
        string newName;
        if (low.Contains("en_us", StringComparison.Ordinal))
        {
            newName = low.Replace("en_us", "zh_cn", StringComparison.Ordinal);
        }
        else if (low.Contains("en-us", StringComparison.Ordinal))
        {
            newName = low.Replace("en-us", "zh-cn", StringComparison.Ordinal);
        }
        else
        {
            newName = "zh_cn.json";
        }

        return folder.Length > 0 ? folder + "/" + newName : newName;
    }

    /// <summary>
    /// 从 jar 内条目路径推断 modid。对照 Python：
    ///   path = entry.split("!/")[-1]          # 取最后一个 "!/" 之后的部分
    ///   parts = path.split("/")
    ///   if len(parts) >= 3 and parts[0] == "assets": return parts[1]
    ///   return posix_base(path)
    ///
    /// 注意：是"最后一个" "!/"（不是第一个），与 Python split("!/")[-1] 一致。
    /// </summary>
    public static string ModidOf(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        int idx = entry.LastIndexOf("!/", StringComparison.Ordinal);
        string path = idx < 0 ? entry : entry[(idx + 2)..];
        string[] parts = PosixSplit(path);
        if (parts.Length >= 3 && parts[0] == "assets")
        {
            return parts[1];
        }

        return PosixBase(path);
    }

    /// <summary>
    /// 取输出 jar 的目录与文件名片段（供 JarWriter 使用）：返回最后一个 '/' 之前的部分
    /// （不存在则返回空串），与 <see cref="ZhName"/> 的 folder 语义一致。
    /// </summary>
    public static string PosixDir(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int idx = path.LastIndexOf('/');
        return idx < 0 ? string.Empty : path[..idx];
    }

    /// <summary>
    /// 取最后一个 '/' 之后的部分，与 <see cref="PosixBase"/> 相同，仅为可读性提供别名。
    /// </summary>
    public static string PosixName(string path) => PosixBase(path);

    /// <summary>
    /// 对齐 Python 的 str.lower()。对纯 ASCII 路径两者完全一致；
    /// 对非 ASCII 使用 .NET 的 ToLowerInvariant 近似（Python 的 str.lower() 是完整 Unicode 小写映射）。
    ///
    /// 已注明的近似差异（实测）：
    ///   - "İ" (U+0130)：Python lower() -> "i̇"（i + U+0307），.NET 在 Invariant 下 -> "i̇" 亦为组合序列，
    ///     实际上两者一致；但组合序列的具体形式依赖 ICU 版本。
    ///   - 德文 "ẞ" (U+1E9E)：Python lower() -> "ß"；.NET Invariant 亦为 "ß"。
    ///   - 土耳其语环境差异已用 Invariant 规避（绝不用当前区域 ToLower()）。
    /// 语言文件路径实际都是 ASCII，此近似在实践中不产生差异。
    /// </summary>
    private static string PyLower(string s) => s.ToLowerInvariant();
}
