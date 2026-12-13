// JarSource.cs —— jar 读取与嵌套展开（对照 teatool.py 第 424-573 行）
//
// 设计要点：
// 1. 用 System.IO.Compression.ZipArchive 获取条目元数据（名称 / 时间 / 压缩方式 / 外属性 / 注释），
//    并取得每条目「原始压缩字节」在整份 jar 中的位置，这样读/写全程只需一份字节，
//    且不反复开关原始 zip（与 Python 版一致，避免 zip 库内部状态互相干扰）。
// 2. 条目内容【惰性解压】：初始化只保存原始压缩字节，首次 Read 才真正解压。
//    模组 jar 常含大量纹理 / 音频，全部预解压会显著拖慢扫描并占用成倍内存。
// 3. 嵌套 jar 展开最多 3 轮，把内部条目登记为 "outer.jar!/inner" 虚拟路径，同样保持惰性。
// 4. BZIP2(12) / LZMA(14) 本次不实现解压：条目原样保留（不解压），Read 时抛出明确异常。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;

namespace TeaTool.Core;

/// <summary>
/// zip 条目元数据（对应 Python 的 zipfile.ZipInfo）。
/// </summary>
public sealed class ZipEntryInfo
{
    /// <summary>条目在 zip 中的完整名字。</summary>
    public string Name { get; init; } = "";

    /// <summary>条目最后写入时间。zip 未记录时间时为 <see cref="DateTime.MinValue"/>。</summary>
    public DateTime LastWriteTime { get; init; } = DateTime.MinValue;

    /// <summary>压缩方式（zip 规范编号：0=STORED，8=DEFLATED，12=BZIP2，14=LZMA，…）。</summary>
    public ushort CompressType { get; init; }

    /// <summary>外部文件属性（对应 Python 的 info.external_attr，保留时间戳 / 权限位时使用）。</summary>
    public int ExternalAttributes { get; init; }

    /// <summary>是否为目录条目（名字以 '/' 结尾，与 Python 的 info.is_dir() 等价）。</summary>
    public bool IsDirectory { get; init; }

    /// <summary>条目注释（对应 Python 的 info.comment）。</summary>
    public string Comment { get; init; } = "";

    /// <summary>是否为目录条目。</summary>
    public bool IsDir() => IsDirectory;

    public override string ToString() => $"{Name} (method={CompressType})";
}

/// <summary>zip 压缩方式常量（对应 zipfile 的 ZIP_STORED 等）。</summary>
public static class ZipMethod
{
    public const ushort Stored = 0;
    public const ushort Deflated = 8;
    public const ushort Bzip2 = 12;
    public const ushort Lzma = 14;
}

/// <summary>
/// jar 条目相关异常。Python 版用 KeyError 同时表示「条目不存在」与「无法解压」，
/// 这里统一用本异常，消息文案与 Python 保持一致。
/// </summary>
public class JarEntryException : Exception
{
    public JarEntryException(string message) : base(message)
    {
    }

    public JarEntryException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// 条目内容存储：按需解压（对应 Python 的 _EntryStore）。
/// 初始化时只保留原始压缩字节，首次取值时才解压，并把结果缓存下来、丢弃原始字节。
/// </summary>
internal sealed class EntryStore
{
    /// <summary>尚未解压的哨兵值（对应 Python 的 _PENDING）。</summary>
    private static readonly object Pending = new();

    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ZipEntryInfo Info, byte[] Payload)> _raw = new(StringComparer.Ordinal);

    /// <summary>条目名集合（对应 Python 的 dict 键集合）。</summary>
    public IReadOnlyCollection<string> Keys => _values.Keys;

    /// <summary>登记尚未解压的条目（用于从嵌套 jar 展开时保持惰性）。</summary>
    public void AddPending(string name, ZipEntryInfo info, byte[] payload)
    {
        _values[name] = Pending;
        _raw[name] = (info, payload);
    }

    /// <summary>直接登记已解压的内容（对应 Python 的 files[full] = ...）。</summary>
    public void AddValue(string name, byte[] value)
    {
        _values[name] = value;
        _raw.Remove(name);
    }

    /// <summary>返回尚未解压的原始数据；已解压或不存在时返回 null（对应 pending_raw）。</summary>
    public (ZipEntryInfo Info, byte[] Payload)? PendingRaw(string name)
        => _raw.TryGetValue(name, out var raw) ? raw : null;

    public bool ContainsKey(string name) => _values.ContainsKey(name);

    /// <summary>按需解压并返回条目内容；不存在或无法解压时抛 <see cref="JarEntryException"/>。</summary>
    public byte[] Get(string name)
    {
        if (!_values.TryGetValue(name, out var value))
        {
            throw new JarEntryException($"jar 中不存在条目：{name}");
        }
        if (!ReferenceEquals(value, Pending))
        {
            return (byte[])value;
        }

        var (info, payload) = _raw[name];
        byte[] content;
        try
        {
            content = JarSource.DecompressRaw(info.CompressType, payload);
        }
        catch (Exception exc)
        {
            // 与 Python 一致：包装为「无法解压条目：名字（原因）」
            throw new JarEntryException($"无法解压条目：{name}（{exc.Message}）", exc);
        }

        _raw.Remove(name);
        _values[name] = content;
        return content;
    }

    /// <summary>等价于 Python 的 dict.get：条目不存在时返回 null。</summary>
    public byte[]? GetOrDefault(string name) => _values.ContainsKey(name) ? Get(name) : null;

    /// <summary>条目是否已经解压过（自测用，验证惰性）。</summary>
    public bool IsDecoded(string name)
        => _values.TryGetValue(name, out var value) && !ReferenceEquals(value, Pending);

    /// <summary>仍保持压缩态的条目数（自测用，验证惰性）。</summary>
    public int PendingCount => _raw.Count;
}

/// <summary>
/// ZipArchiveEntry 内部成员的反射访问。
///
/// .NET 8 的 ZipArchiveEntry【不公开】CompressionMethod 与 OffsetOfCompressedData（都是 internal），
/// 而本类需要：
///   · 压缩方式：判断 STORED / DEFLATED 以决定如何解压，并识别 BZIP2 / LZMA；
///   · 压缩数据偏移：直接定位原始压缩字节，实现惰性解压。
/// 因此在这里做一次反射缓存。若运行时版本变化导致这些成员不可用，调用方会走降级路径。
/// </summary>
internal static class ZipEntryInternals
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>internal 属性 CompressionMethod（类型为内部的压缩方式枚举）。</summary>
    private static readonly PropertyInfo? CompressionMethodProperty =
        typeof(ZipArchiveEntry).GetProperty("CompressionMethod", Flags);

    /// <summary>internal 属性 OffsetOfCompressedData（压缩数据的文件内偏移）。</summary>
    private static readonly PropertyInfo? OffsetOfCompressedDataProperty =
        typeof(ZipArchiveEntry).GetProperty("OffsetOfCompressedData", Flags);

    /// <summary>反射是否可用（不可用时无法判断压缩方式，只能整条目按需读取）。</summary>
    public static bool Available =>
        CompressionMethodProperty != null && OffsetOfCompressedDataProperty != null;

    /// <summary>取压缩方式编号；失败返回 null。</summary>
    public static ushort? GetCompressType(ZipArchiveEntry entry)
    {
        if (CompressionMethodProperty == null)
        {
            return null;
        }
        try
        {
            var value = CompressionMethodProperty.GetValue(entry);
            if (value == null)
            {
                return null;
            }
            // 枚举名的字面量即 zip 规范编号的助记名（Stored / Deflated / BZip2 / LZMA …）
            return value.ToString() switch
            {
                "Stored" => ZipMethod.Stored,
                "Deflated" => ZipMethod.Deflated,
                "BZip2" => ZipMethod.Bzip2,
                "LZMA" => ZipMethod.Lzma,
                _ => Convert.ToUInt16(value),
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取压缩数据偏移；失败返回 null。</summary>
    public static long? GetDataOffset(ZipArchiveEntry entry)
    {
        if (OffsetOfCompressedDataProperty == null)
        {
            return null;
        }
        try
        {
            var value = OffsetOfCompressedDataProperty.GetValue(entry);
            return value == null ? null : Convert.ToInt64(value);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 以只读方式持有 jar 的所有条目（含嵌套 jar 的虚拟路径）及其元数据。
///
/// 对应 teatool.py 的 JarSource：直接解析 zip 结构并按需解压，读取/重写过程中不反复开关原始 zip。
/// 这样既避免部分 Python 版本在同一调用内多次打开同一路径时的读取异常，
/// 也避免 zip 库内部状态在多次读写之间被复用而互相干扰。
/// </summary>
public sealed class JarSource
{
    /// <summary>本次实现支持解压的压缩方式：STORED / DEFLATED。BZIP2 / LZMA 保留但不解压。</summary>
    private static readonly HashSet<ushort> Supported = new() { ZipMethod.Stored, ZipMethod.Deflated };

    /// <summary>嵌套展开的最大轮数（与 Python 的 range(3) 一致）。</summary>
    private const int MaxExpandRounds = 3;

    private readonly List<string> _order = new();
    private readonly Dictionary<string, ZipEntryInfo> _infos = new(StringComparer.Ordinal);
    private readonly EntryStore _files = new();

    // ------------------------------------------------------------------ 公开属性

    /// <summary>顶层条目顺序（不含目录条目）。</summary>
    public IReadOnlyList<string> Order => _order;

    /// <summary>全部条目的元数据（含嵌套虚拟路径 "outer.jar!/inner"）。</summary>
    public IReadOnlyDictionary<string, ZipEntryInfo> Infos => _infos;

    /// <summary>zip 注释（对应 Python 的 zf.comment）。</summary>
    public byte[] Comment { get; private set; } = Array.Empty<byte>();

    /// <summary>全部可读取的条目名（含嵌套虚拟路径），顺序不保证。</summary>
    public IReadOnlyCollection<string> Files => _files.Keys;

    /// <summary>仍保持压缩态（尚未解压）的条目数，用于验证惰性。</summary>
    public int PendingCount => _files.PendingCount;

    // ------------------------------------------------------------------ 构造

    /// <summary>从磁盘上的 jar 文件读取。</summary>
    public JarSource(string path) : this(File.ReadAllBytes(path))
    {
    }

    private JarSource(byte[] data) => Init(data);

    /// <summary>从内存字节构造（对应 Python 的 JarSource.from_bytes）。</summary>
    public static JarSource FromBytes(byte[] data) => new(data);

    // ------------------------------------------------------------------ 初始化

    private void Init(byte[] data)
    {
        var entries = new List<(ZipEntryInfo Info, byte[] Payload)>();

        // ZipArchive 按中央目录顺序枚举，与 Python 的 infolist() / namelist() 顺序一致。
        using (var stream = new MemoryStream(data, writable: false))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
        {
            Comment = ReadComment(archive);

            foreach (var entry in archive.Entries)
            {
                var info = new ZipEntryInfo
                {
                    Name = entry.FullName,
                    LastWriteTime = ReadLastWriteTime(entry),
                    CompressType = ZipEntryInternals.GetCompressType(entry) ?? ZipMethod.Stored,
                    ExternalAttributes = entry.ExternalAttributes,
                    IsDirectory = entry.FullName.EndsWith("/", StringComparison.Ordinal),
                    Comment = SafeComment(entry),
                };

                var raw = ReadRawPayload(data, entry, info);
                if (raw == null)
                {
                    // 与 Python 一致：结构越界 / 无法定位的条目直接跳过
                    continue;
                }
                // 降级路径下 info 的 CompressType 会变成 STORED（负载已是解压后的内容）
                entries.Add((raw.Value.Info, raw.Value.Payload));
            }
        }

        foreach (var (info, _) in entries)
        {
            if (!info.IsDirectory)
            {
                _order.Add(info.Name);
            }
            _infos[info.Name] = info;
        }

        // 只有「非目录 + 受支持压缩方式」的条目进入内容存储（与 Python 的 raw 构造条件一致）。
        // BZIP2 / LZMA 条目会出现在 order / infos 中，但【不存在于 files 中】——这与 Python 相同，
        // 因此重写时这些条目会被原样拷贝（见 JarWriter）；Read 这类条目会得到「不存在」错误。
        foreach (var (info, payload) in entries)
        {
            if (info.IsDirectory || !Supported.Contains(info.CompressType))
            {
                continue;
            }
            _files.AddPending(info.Name, info, payload);
        }

        Expand();
    }

    /// <summary>
    /// 取得条目的原始压缩字节。
    /// 优先使用 ZipArchive 内部的 OffsetOfCompressedData 属性定位；反射不可用时退化为
    /// 通过 entry.Open() 直接解压（惰性失效，但结果仍然正确）。
    ///
    /// 返回值 <c>Payload</c> 为「原始压缩字节」，<c>Decompressed</c> 为 true 表示它其实是
    /// 已经解压好的内容（降级路径），此时 <c>CompressType</c> 会被改为 STORED 以便直接使用。
    /// 返回 null 表示应跳过该条目。
    /// </summary>
    private static (byte[] Payload, ZipEntryInfo Info)? ReadRawPayload(
        byte[] data, ZipArchiveEntry entry, ZipEntryInfo info)
    {
        int length = data.Length;

        long? offset = ZipEntryInternals.GetDataOffset(entry);
        if (offset is { } start)
        {
            // 对应 Python 的 header_offset 越界 / 数据超出文件末尾时跳过
            if (start < 0 || start > length || entry.CompressedLength < 0
                || start + entry.CompressedLength > length)
            {
                return null;
            }
            var payload = new byte[entry.CompressedLength];
            if (payload.Length > 0)
            {
                Buffer.BlockCopy(data, (int)start, payload, 0, payload.Length);
            }
            return (payload, info);
        }

        // 降级路径：反射不可用，拿不到原始压缩字节，只能让 ZipArchive 直接解压。
        // 此时把内容按 STORED 登记（内容即负载），惰性失效但功能保持正确。
        if (!Supported.Contains(info.CompressType))
        {
            // BZIP2 / LZMA 无法处理：与 Python 一致，不放入 files（重写时原样拷贝）
            return (Array.Empty<byte>(), info);
        }
        try
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var decoded = new ZipEntryInfo
            {
                Name = info.Name,
                LastWriteTime = info.LastWriteTime,
                CompressType = ZipMethod.Stored,
                ExternalAttributes = info.ExternalAttributes,
                IsDirectory = info.IsDirectory,
                Comment = info.Comment,
            };
            return (buffer.ToArray(), decoded);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取 zip 注释；读不到时返回空数组。</summary>
    private static byte[] ReadComment(ZipArchive archive)
    {
        try
        {
            // ZipArchive.Comment 是 string（zip 以 UTF-8 存储），按 UTF-8 还原为字节
            return Encoding.UTF8.GetBytes(archive.Comment ?? "");
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// 读取条目的最后写入时间。zip 未记录时间（DOS 时间为 0）时返回 <see cref="DateTime.MinValue"/>，
    /// 避免访问 ZipArchiveEntry.LastWriteTime 抛 ArgumentOutOfRangeException。
    /// </summary>
    private static DateTime ReadLastWriteTime(ZipArchiveEntry entry)
    {
        try
        {
            return entry.LastWriteTime.DateTime;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>读取条目注释；失败返回空串。</summary>
    private static string SafeComment(ZipArchiveEntry entry)
    {
        try
        {
            return entry.Comment ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ 嵌套展开

    /// <summary>
    /// 把所有名字以 ".jar" 结尾的条目内部条目以 "outer.jar!/inner" 虚拟路径登记，最多 3 轮。
    /// 对应 Python 的 JarSource._expand。
    /// </summary>
    private void Expand()
    {
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        for (int round = 0; round < MaxExpandRounds; round++)
        {
            var pending = _files.Keys
                .Where(n => n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !expanded.Contains(n))
                .ToList();
            if (pending.Count == 0)
            {
                break;
            }

            bool added = false;
            foreach (var name in pending)
            {
                expanded.Add(name);
                string prefix = name + "!/";

                JarSource inner;
                try
                {
                    // 外层可能是尚未解压的 DEFLATED 字节，也可能是已解压的直接内容
                    inner = FromBytes(_files.Get(name));
                }
                catch
                {
                    continue; // 不是合法 jar / 不支持的压缩方式：跳过（与 Python 的 except: continue 一致）
                }

                foreach (var item in inner.Order)
                {
                    string full = prefix + item;
                    if (inner._files.PendingRaw(item) is { } raw)
                    {
                        // 其余条目继续保持压缩态，读取时才解压
                        _files.AddPending(full, raw.Info, raw.Payload);
                    }
                    else
                    {
                        // 嵌套 jar 自身已解压，直接复用其内容
                        _files.AddValue(full, inner._files.Get(item));
                    }
                    _infos[full] = inner._infos[item];
                    added = true;
                }
            }

            if (!added)
            {
                break;
            }
        }
    }

    // ------------------------------------------------------------------ 查询

    /// <summary>条目是否存在（含嵌套虚拟路径）。</summary>
    public bool Exists(string entry) => _files.ContainsKey(entry);

    /// <summary>读取条目内容（首次调用时才解压）；不存在或无法解压时抛 <see cref="JarEntryException"/>。</summary>
    public byte[] Read(string entry) => _files.Get(entry);

    /// <summary>读取条目内容；不存在时返回 null（对应 Python 的 files.get）。</summary>
    public byte[]? TryRead(string entry) => _files.GetOrDefault(entry);

    /// <summary>条目是否已经解压过（自测用，验证惰性）。</summary>
    public bool IsDecoded(string entry) => _files.IsDecoded(entry);

    /// <summary>取条目元数据；不存在时返回 null。</summary>
    public ZipEntryInfo? InfoOf(string entry) => _infos.TryGetValue(entry, out var info) ? info : null;

    // ------------------------------------------------------------------ 解压

    /// <summary>
    /// 按原始 zip 压缩数据解压条目内容（对应 Python 的 _decompress_raw）。
    /// 只依赖压缩方式与原始字节，不依赖 ZipArchive 的状态。
    /// </summary>
    public static byte[] DecompressRaw(ushort method, byte[] payload)
    {
        switch (method)
        {
            case ZipMethod.Stored:
                // STORED：原始数据即内容
                return payload;

            case ZipMethod.Deflated:
                // DeflateStream 处理的是 raw deflate（无 zlib 头），与 zlib.decompress(data, -15) 等价
                using (var input = new MemoryStream(payload, writable: false))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    deflate.CopyTo(output);
                    return output.ToArray();
                }

            case ZipMethod.Bzip2:
                // 按项目约定：本次不实现解压，重写时原样拷贝
                throw new JarEntryException("该压缩方式暂不支持（BZIP2，zip 压缩方式编号 12）");

            case ZipMethod.Lzma:
                // 按项目约定：本次不实现解压，重写时原样拷贝
                throw new JarEntryException("该压缩方式暂不支持（LZMA，zip 压缩方式编号 14）");

            default:
                throw new JarEntryException($"不支持的压缩方式：{method}");
        }
    }

    // ------------------------------------------------------------------ 语言文件扫描

    /// <summary>
    /// 扫描 jar 中的语言文件（对应 Python 的 scan_lang_entries）。
    /// 返回「顶层语言文件 + 嵌套语言文件」去重保序后的列表，以及其中属于嵌套 jar 的部分。
    /// </summary>
    public (List<string> Entries, List<string> Nested) ScanLangEntries()
    {
        var candidates = new List<string>();
        foreach (var name in _order)
        {
            if (PathUtil.IsLangEntry(name))
            {
                candidates.Add(name);
            }
        }

        var nested = NestedLangEntries("", 0, 3);
        candidates.AddRange(nested);

        // 去重并保持顺序
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var outList = new List<string>(candidates.Count);
        foreach (var name in candidates)
        {
            if (seen.Add(name))
            {
                outList.Add(name);
            }
        }
        return (outList, nested);
    }

    /// <summary>
    /// 递归扫描嵌套 jar 内的语言文件，返回 "outer.jar!/inner" 形式路径
    /// （对应 Python 的 nested_lang_entries）。
    /// </summary>
    private List<string> NestedLangEntries(string prefix, int depth, int maxDepth)
    {
        var found = new List<string>();
        foreach (var name in _order)
        {
            if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                var inner = FromBytes(_files.Get(name));
                foreach (var item in inner._order)
                {
                    if (PathUtil.IsLangEntry(item))
                    {
                        found.Add(prefix + name + "!/" + item);
                    }
                }
                if (depth + 1 < maxDepth)
                {
                    found.AddRange(inner.NestedLangEntries(prefix + name + "!/", depth + 1, maxDepth));
                }
            }
            catch
            {
                continue; // 与 Python 一致：无法解析的内层 jar 直接跳过
            }
        }
        return found;
    }

    /// <summary>
    /// 返回 jar 中 META-INF 下的签名文件（对应 Python 的 signature_entries，从已加载数据扫描而不重新打开文件）。
    /// 条件：位于 META-INF/ 下，且名字大写后以 .SF / .RSA / .DSA / .EC 结尾。
    /// </summary>
    public List<string> SignatureEntries()
    {
        var result = new List<string>();
        // 对齐 Python 的 namelist()：按中央目录顺序（即 infos 的插入顺序）遍历，包含目录条目
        foreach (var name in _infos.Keys)
        {
            if (!name.StartsWith("META-INF/", StringComparison.Ordinal))
            {
                continue;
            }
            var upper = name.ToUpperInvariant();
            if (upper.EndsWith(".SF", StringComparison.Ordinal)
                || upper.EndsWith(".RSA", StringComparison.Ordinal)
                || upper.EndsWith(".DSA", StringComparison.Ordinal)
                || upper.EndsWith(".EC", StringComparison.Ordinal))
            {
                result.Add(name);
            }
        }
        return result;
    }
}
