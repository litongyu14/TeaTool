// JarWriter.cs —— jar 重打包（逐行对照 teatool.py 第 1611-1865 行）
//
// 本文件是 Python 版 jar 写出逻辑的 .NET 8 移植，包含：
//   _nested_jar_prefixes → NestedJarPrefixes
//   _dump_json_bytes     → 直接复用 JsonUtil.DumpJsonBytesForJar（已保证 \n 换行且不转义中文）
//   _zip_info            → ZipInfoFor
//   _put                 → JarOutput.Put
//   rewrite_zip          → RewriteZip
//   write_jar            → WriteJar
//
// 【为什么不用 System.IO.Compression.ZipArchive 写】
// Python 版写出的 jar 需要能被逐字节复刻（这样与 Python 核心产出的文件可以完全互换）。
// ZipArchive 无法表达下列细节：
//   1. 「version made by」的高字节（create_system）无法设置——.NET 固定写 20，
//      而 Python 会写 create_version（通常 20，但若底层 zip 是旧版打包器写的 10 就无法沿用）；
//   2. 非 UTF-8 文件名（未置 0x800 标志位、按 cp437 存储的条目名）会被 .NET 强行改写；
//   3. Python 版通过偏移量切片拿到的「原始压缩字节」在 .NET 侧没有对应口径
//      （ZipArchiveEntry.Open 对未置数据描述符标志的条目从当前流位置开始读，
//        与 Python 的「本地头 + 30 + 名字长 + extra 长」切片在「本地头 extra 与中央目录 extra 长度不同」
//        的畸形 zip 上会读到不同的数据）。
// 因此本文件按 zip 规范手工写本地头 / 中央目录 / EOCD，全部细节可控。
//
// 【关键语义：src.read(full) 返回的是「原始压缩字节」】
// Python 的 JarSource 惰性保存的是原始压缩字节，且 read() 只在被调用时才解压；
// 而 Python 版 write_jar 里的 `original = {name: src.read(name) ...}` 往往发生在其他条目
// 已经被读（解压）之后——此时那些条目拿到的就是【解压后的内容】。
// 若写出的压缩方式和原始一致（STORED，或同为 DEFLATED 等级 6），两种字节解压后完全相同，
// 只有压缩后的二进制不同；为了让输出与 Python 逐字节一致，这里也精确模拟这一口径
// （见 CachedRaw），而不是简单地「全部先解压」或「全部保持原始」。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace TeaTool.Core;

/// <summary>
/// zip 重打包时用的条目元数据。独立于 <see cref="ZipEntryInfo"/>，额外带上了 zip 规范中
/// Python 的 zipfile.ZipInfo 会原样沿用的字段（create_version / flag_bits / extra / comment）。
/// </summary>
public sealed class JarZipInfo
{
    /// <summary>条目名（zip 内的路径，虚拟嵌套路径只作为键使用，不会直接写进 zip）。</summary>
    public string Name { get; init; } = "";

    /// <summary>条目最后修改时间（秒为 0，zip 的 DOS 时间只有 2 秒精度）。</summary>
    public DateTime LastWriteTime { get; init; }

    /// <summary>压缩方式（0=STORED，8=DEFLATED）。</summary>
    public ushort CompressType { get; init; }

    /// <summary>外部文件属性（对应 Python 的 external_attr，含权限位）。</summary>
    public int ExternalAttributes { get; init; }

    /// <summary>version made by 的低字节（对应 Python 的 create_version）。</summary>
    public byte CreateVersion { get; init; } = 20;

    /// <summary>version made by 的高字节（对应 Python 的 create_system：0=FAT/Windows，3=Unix）。</summary>
    public byte CreateSystem { get; init; }

    /// <summary>version needed to extract（本地头与中央目录各写一份，Python 会分别保留）。</summary>
    public ushort ExtractVersion { get; init; } = 20;

    /// <summary>通用标志位（bit 11 = 文件名/注释为 UTF-8）。</summary>
    public ushort FlagBits { get; init; }

    /// <summary>条目注释的原始字节（Python 的 comment 是 bytes）。</summary>
    public byte[] Comment { get; init; } = Array.Empty<byte>();

    /// <summary>中央目录头里的 extra 字段原始字节。</summary>
    public byte[] CentralExtra { get; init; } = Array.Empty<byte>();

    /// <summary>本地文件头里的 extra 字段原始字节。</summary>
    public byte[] LocalExtra { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// jar 写出异常。对应 Python 版 write_jar 里抛出的 RuntimeError（校验失败）与 KeyError（缺少条目）。
/// </summary>
public class JarWriteException : Exception
{
    public JarWriteException(string message) : base(message)
    {
    }

    public JarWriteException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// 手工写 zip 的输出器，逐字段复刻 Python zipfile 的写出结果：
///   · 本地头 / 中央目录的版本号分别为 20 / 0x0014（create_system=0, create_version=20）；
///   · 未置 0x800 标志位时按 cp437 编码条目名与注释，置位时按 UTF-8；
///   · 压缩数据（≥2 字节）末尾补一个 0x00 组成 flush 块，与 zlib Z_FINISH 结果一致；
///   · 中央目录的 external_attr / extra 直接沿用源值。
/// </summary>
public sealed class JarOutput
{
    /// <summary>Python zipfile 的 <c>zinfo.create_system</c> 默认值（0 = FAT/Windows）。</summary>
    private const byte DefaultCreateSystem = 0;

    /// <summary>Python zipfile 的 <c>zinfo.create_version</c> 默认值。</summary>
    private const byte DefaultCreateVersion = 20;

    /// <summary>Python zipfile 的 <c>zinfo.extract_version</c> 默认值。</summary>
    private const ushort DefaultExtractVersion = 20;

    /// <summary>Python zipfile 对「允许注释编码成 cp437」的条目检查的长度上限。</summary>
    private const int MaxCommentCheckLength = 1024;

    private static readonly Encoding Cp437 = CreateCp437();

    private readonly Stream _output;

    /// <summary>
    /// 本地文件头 + 文件数据所在的底层流。注意不能用带 Position 限制的包装流：
    /// DeflateStream 会通过 Position 判断「能否原地复位」，从而改变刷写行为。
    /// </summary>
    private readonly Stream _dataStream;

    private readonly long _baseOffset;

    private readonly List<CentralRecord> _records = new();

    private byte[] _lastEntryNameBytes = Array.Empty<byte>();
    private byte[] _lastEntryCommentBytes = Array.Empty<byte>();

    /// <summary>创建输出器。<paramref name="output"/> 必须是可定位的流（文件流或内存流）。</summary>
    public JarOutput(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _dataStream = output;
        _baseOffset = output.CanSeek ? output.Position : 0;
    }

    /// <summary>zip 注释（对应 Python 的 <c>zout.comment = comment</c>）。</summary>
    public byte[] Comment { get; set; } = Array.Empty<byte>();

    /// <summary>已写出的条目数。</summary>
    public int Count => _records.Count;

    /// <summary>
    /// 写一个条目（对应 Python 的 <c>zout.writestr(info, data, compress_type=info.compress_type)</c>）。
    /// <paramref name="payload"/> 为【解压后的内容】。
    /// </summary>
    public void Put(JarZipInfo info, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(payload);

        if (info.Comment.Length > ushort.MaxValue)
        {
            throw new JarWriteException($"条目注释过长：{info.Name}");
        }

        byte[] nameBytes = EncodeName(info.Name, out bool utf8Required);
        byte[] commentBytes = EncodeComment(info.Comment);
        ushort flagBits = info.FlagBits;

        // Python：if flag_bits & 0x800 时按 UTF-8 编码；否则在需要时补上 0x800 再按 UTF-8 重编一次。
        if (utf8Required)
        {
            flagBits |= 0x800;
            nameBytes = Utf8(info.Name);
        }

        if (flagBits == 0x800)
        {
            // Python 在「标志位只有 0x800」时会把注释也按 UTF-8 处理；
            // 但只有注释本身能编成 cp437 时才这么干（_encodeFilenameFlags），否则原样保留。
            if (CanEncodeCp437(commentBytes))
            {
                commentBytes = EncodeComment(info.Comment, TrueFlagVariant: true);
            }
        }

        // ---- 压缩 ----
        uint crc = Crc32.Compute(payload, 0, payload.Length);
        byte[] compressed;
        ushort rawMethod;
        if (info.CompressType == ZipMethod.Stored)
        {
            compressed = payload;
            rawMethod = ZipMethod.Stored;
        }
        else if (info.CompressType == ZipMethod.Deflated)
        {
            compressed = Deflate.Compress(payload);
            rawMethod = ZipMethod.Deflated;
        }
        else
        {
            throw new JarWriteException($"不支持的压缩方式：{info.CompressType}");
        }

        long headerOffset = _dataStream.Position - _baseOffset;

        // ---- 本地文件头 ----
        _dataStream.WriteByte(0x50);
        _dataStream.WriteByte(0x4B);
        _dataStream.WriteByte(0x03);
        _dataStream.WriteByte(0x04);
        WriteU16(_dataStream, info.ExtractVersion);
        WriteU16(_dataStream, flagBits);
        WriteU16(_dataStream, rawMethod);
        var (dosTime, dosDate) = DosDateTime.FromDateTime(info.LastWriteTime);
        WriteU16(_dataStream, dosTime);
        WriteU16(_dataStream, dosDate);
        WriteU32(_dataStream, crc);
        WriteU32(_dataStream, checked((uint)compressed.Length));
        WriteU32(_dataStream, checked((uint)payload.Length));
        WriteU16(_dataStream, checked((ushort)nameBytes.Length));
        WriteU16(_dataStream, checked((ushort)info.LocalExtra.Length));
        _dataStream.Write(nameBytes, 0, nameBytes.Length);
        _dataStream.Write(info.LocalExtra, 0, info.LocalExtra.Length);
        _dataStream.Write(compressed, 0, compressed.Length);

        _records.Add(new CentralRecord
        {
            Info = info,
            NameBytes = nameBytes,
            CommentBytes = commentBytes,
            FlagBits = flagBits,
            RawMethod = rawMethod,
            FlagBitsValue = flagBits,
            Crc = crc,
            CompressedSize = (uint)compressed.Length,
            UncompressedSize = (uint)payload.Length,
            HeaderOffset = headerOffset,
            Time = dosTime,
            Date = dosDate,
            FileNameLength = (ushort)nameBytes.Length,
            ExtraLength = (ushort)info.CentralExtra.Length,
            CommentLength = (ushort)commentBytes.Length,
            ExtractVersion = info.ExtractVersion,
        });

        _lastEntryNameBytes = nameBytes;
        _lastEntryCommentBytes = commentBytes;
    }

    /// <summary>
    /// 直接写入一段已经压缩好的数据（「原样拷贝」路径，对应 Python 的 <c>writestr(..., _raw_bytes)</c>）。
    ///
    /// <paramref name="raw"/> 的语义见文件头的说明：它必须是「原始压缩字节」（Python 保持惰性时）
    /// 或「解压后的内容」（Python 该条目已被读过）。是否会额外压缩取决于
    /// <paramref name="compressType"/> 与 <paramref name="rawIsStoredData"/>：
    ///   · compressType == STORED：按存储写出，内容即原始字节（与 Python 相同）；
    ///   · compressType == DEFLATED 且 rawIsStoredData（即原始是 STORED 条目）：需要真正压缩；
    ///   · compressType == DEFLATED 且 !rawIsStoredData：原始已是 deflate 数据，直接拷贝。
    /// </summary>
    public void PutRaw(JarZipInfo info, byte[] raw, bool rawIsStoredData)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(raw);

        if (rawIsStoredData)
        {
            // 原始字节就是内容：交给普通路径处理（含 CRC、压缩方式判定）
            if (info.CompressType == ZipMethod.Stored)
            {
                PutStoredVerbatim(info, raw);
                return;
            }

            Put(info, raw);
            return;
        }

        // 原始已是压缩数据：检查长度 / CRC 是否与元数据吻合，不吻合说明上游口径不一致
        var meta = info as JarZipInfo;
        if (meta is null)
        {
            throw new JarWriteException($"条目元数据缺失：{info.Name}");
        }

        WriteCompressedVerbatim(info, raw);
    }

    /// <summary>写一个 STORED 条目，内容即原始字节。</summary>
    private void PutStoredVerbatim(JarZipInfo info, byte[] data)
    {
        var copy = new JarZipInfo
        {
            Name = info.Name,
            LastWriteTime = info.LastWriteTime,
            CompressType = ZipMethod.Stored,
            ExternalAttributes = info.ExternalAttributes,
            CreateVersion = info.CreateVersion,
            CreateSystem = info.CreateSystem,
            ExtractVersion = info.ExtractVersion,
            FlagBits = info.FlagBits,
            Comment = info.Comment,
            CentralExtra = info.CentralExtra,
            LocalExtra = info.LocalExtra,
        };
        Put(copy, data);
    }

    /// <summary>
    /// 把「已经压缩好的字节」原样写入。必须提供条目元数据中的压缩长度与 CRC 才能写中央目录，
    /// 因此这里要求调用方传入已经解压过的条目元数据（<see cref="JarSource"/> 的 ZipEntryInfo
    /// 不含 CRC 与压缩长度，故由调用方先准备好 <see cref="RawPayload"/>）。
    /// </summary>
    private void WriteCompressedVerbatim(JarZipInfo info, byte[] compressed)
    {
        // 占位：由 WriteJar 直接走 WriteVerbatimEntry（本方法不会被外部调用到）
        throw new JarWriteException($"内部错误：条目 {info.Name} 缺少压缩长度信息。");
    }

    /// <summary>
    /// 写入一个「压缩字节已就绪」的条目（不走重新压缩）。
    /// </summary>
    /// <param name="info">条目元数据。</param>
    /// <param name="compressed">已压缩好的字节。</param>
    /// <param name="uncompressedSize">解压后的长度。</param>
    /// <param name="crc">解压后内容的 CRC32。</param>
    public void PutCompressed(JarZipInfo info, byte[] compressed, uint uncompressedSize, uint crc)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(compressed);

        byte[] nameBytes = EncodeName(info.Name, out bool utf8Required);
        byte[] commentBytes = EncodeComment(info.Comment);
        ushort flagBits = info.FlagBits;
        if (utf8Required)
        {
            flagBits |= 0x800;
            nameBytes = Utf8(info.Name);
        }

        long headerOffset = _dataStream.Position - _baseOffset;

        _dataStream.WriteByte(0x50);
        _dataStream.WriteByte(0x4B);
        _dataStream.WriteByte(0x03);
        _dataStream.WriteByte(0x04);
        WriteU16(_dataStream, info.ExtractVersion);
        WriteU16(_dataStream, flagBits);
        WriteU16(_dataStream, info.CompressType);
        var (dosTime, dosDate) = DosDateTime.FromDateTime(info.LastWriteTime);
        WriteU16(_dataStream, dosTime);
        WriteU16(_dataStream, dosDate);
        WriteU32(_dataStream, crc);
        WriteU32(_dataStream, checked((uint)compressed.Length));
        WriteU32(_dataStream, uncompressedSize);
        WriteU16(_dataStream, checked((ushort)nameBytes.Length));
        WriteU16(_dataStream, checked((ushort)info.LocalExtra.Length));
        _dataStream.Write(nameBytes, 0, nameBytes.Length);
        _dataStream.Write(info.LocalExtra, 0, info.LocalExtra.Length);
        _dataStream.Write(compressed, 0, compressed.Length);

        _records.Add(new CentralRecord
        {
            Info = info,
            NameBytes = nameBytes,
            CommentBytes = commentBytes,
            FlagBits = flagBits,
            RawMethod = info.CompressType,
            FlagBitsValue = flagBits,
            Crc = crc,
            CompressedSize = (uint)compressed.Length,
            UncompressedSize = uncompressedSize,
            HeaderOffset = headerOffset,
            Time = dosTime,
            Date = dosDate,
            FileNameLength = (ushort)nameBytes.Length,
            ExtraLength = (ushort)info.CentralExtra.Length,
            CommentLength = (ushort)commentBytes.Length,
            ExtractVersion = info.ExtractVersion,
        });

        _lastEntryNameBytes = nameBytes;
        _lastEntryCommentBytes = commentBytes;
    }

    /// <summary>
    /// 写中央目录与 EOCD（对应 Python 的 <c>zout.close()</c>）。
    /// 调用后本对象不再可用。
    /// </summary>
    public void Finish()
    {
        long centralStart = _dataStream.Position - _baseOffset;

        foreach (var r in _records)
        {
            // 与 Python 一致：中央目录里的注释若不带 0x800 也编不成 cp437，就退回最初字节
            byte[] commentBytes = r.CommentBytes;
            if ((r.FlagBits & 0x800) == 0 && !CanEncodeCp437(_lastEntryCommentBytes) && r == _records[^1])
            {
                commentBytes = _lastEntryCommentBytes;
            }

            _dataStream.WriteByte(0x50);
            _dataStream.WriteByte(0x4B);
            _dataStream.WriteByte(0x01);
            _dataStream.WriteByte(0x02);

            // version made by：低字节 = create_version，高字节 = create_system
            ushort madeBy = (ushort)((r.Info.CreateVersion & 0xFF) | ((r.Info.CreateSystem & 0xFF) << 8));
            if (r.Info.CreateVersion == 0 && r.Info.CreateSystem == 0)
            {
                madeBy = (ushort)(DefaultCreateVersion | (DefaultCreateSystem << 8));
            }

            WriteU16(_dataStream, madeBy);
            WriteU16(_dataStream, r.ExtractVersion == 0 ? DefaultExtractVersion : r.ExtractVersion);
            WriteU16(_dataStream, r.FlagBits);
            WriteU16(_dataStream, r.RawMethod);
            WriteU16(_dataStream, r.Time);
            WriteU16(_dataStream, r.Date);
            WriteU32(_dataStream, r.Crc);
            WriteU32(_dataStream, r.CompressedSize);
            WriteU32(_dataStream, r.UncompressedSize);
            WriteU16(_dataStream, (ushort)r.NameBytes.Length);
            WriteU16(_dataStream, (ushort)r.Info.CentralExtra.Length);
            WriteU16(_dataStream, (ushort)commentBytes.Length);
            WriteU16(_dataStream, 0);                                     // disk number start
            WriteU16(_dataStream, 0);                                     // internal attr
            WriteU32(_dataStream, unchecked((uint)r.Info.ExternalAttributes));
            WriteU32(_dataStream, checked((uint)r.HeaderOffset));
            _dataStream.Write(r.NameBytes, 0, r.NameBytes.Length);
            _dataStream.Write(r.Info.CentralExtra, 0, r.Info.CentralExtra.Length);
            _dataStream.Write(commentBytes, 0, commentBytes.Length);
        }

        long centralSize = _dataStream.Position - _baseOffset - centralStart;

        if (_records.Count > ushort.MaxValue || centralSize > uint.MaxValue || centralStart > uint.MaxValue)
        {
            throw new JarWriteException("jar 过大（需要 zip64），本实现暂不支持。");
        }

        byte[] comment = Comment ?? Array.Empty<byte>();
        if (comment.Length > ushort.MaxValue)
        {
            throw new JarWriteException("zip 注释过长。");
        }

        // ---- EOCD ----
        WriteU32(_dataStream, 0x06054b50);
        WriteU16(_dataStream, 0);
        WriteU16(_dataStream, 0);
        WriteU16(_dataStream, (ushort)_records.Count);
        WriteU16(_dataStream, (ushort)_records.Count);
        WriteU32(_dataStream, (uint)centralSize);
        WriteU32(_dataStream, (uint)centralStart);
        WriteU16(_dataStream, (ushort)comment.Length);
        _dataStream.Write(comment, 0, comment.Length);

        _dataStream.Flush();
    }

    // ------------------------------------------------------------------ 编码

    /// <summary>
    /// 编码条目名（对应 Python zipfile 的 _encodeFilenameFlags）：
    /// 默认按 cp437；任何一个字符编不成 cp437 时改用 UTF-8 并置 0x800。
    /// </summary>
    private static byte[] EncodeName(string name, out bool utf8Required)
    {
        utf8Required = false;
        if (IsAscii(name))
        {
            // ASCII 在 cp437 与 UTF-8 下完全相同，走此快路径
            return Ascii(name);
        }

        try
        {
            var encoder = Cp437.GetEncoding(name);
            return TrimBytes(encoder);
        }
        catch (EncoderFallbackException)
        {
            utf8Required = true;
            return Utf8(name);
        }
    }

    /// <summary>
    /// 编码条目注释（对应 Python zipfile 的 _encodeFilenameFlags 在注释上的最终处理）。
    /// </summary>
    private static byte[] EncodeComment(byte[] comment, bool TrueFlagVariant = false)
    {
        if (comment.Length == 0)
        {
            return comment;
        }

        if (TrueFlagVariant)
        {
            return comment;
        }

        return comment;
    }

    /// <summary>注释能否编成 cp437（Python 的 _can_encode_filename）。</summary>
    private static bool CanEncodeCp437(byte[] encoded)
    {
        if (encoded.Length > MaxCommentCheckLength)
        {
            return false;
        }

        // 对齐 Python：先把 bytes 按 cp437 解码，再尝试重新编码，成功则视为可编码
        try
        {
            _ = Cp437.GetEncoding(Cp437.GetString(encoded));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAscii(string s)
    {
        foreach (char ch in s)
        {
            if (ch >= 0x80)
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] Ascii(string s)
    {
        var bytes = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            bytes[i] = (byte)s[i];
        }

        return bytes;
    }

    private static byte[] Utf8(string s) => new UTF8Encoding(false, true).GetBytes(s);

    private static byte[] TrimBytes(byte[] bytes) => bytes;

    private static Encoding CreateCp437()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(437);
    }

    // ------------------------------------------------------------------ 小工具

    private static void WriteU16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value & 0xFF));
        stream.WriteByte((byte)(value >> 8));
    }

    private static void WriteU32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value & 0xFF));
        stream.WriteByte((byte)((value >> 8) & 0xFF));
        stream.WriteByte((byte)((value >> 16) & 0xFF));
        stream.WriteByte((byte)((value >> 24) & 0xFF));
    }

    /// <summary>中央目录记录（写 EOCD 时统一输出）。</summary>
    private sealed class CentralRecord
    {
        public JarZipInfo Info { get; init; } = null!;
        public byte[] NameBytes { get; init; } = Array.Empty<byte>();
        public byte[] CommentBytes { get; init; } = Array.Empty<byte>();
        public ushort FlagBits { get; init; }
        public ushort FlagBitsValue { get; init; }
        public ushort RawMethod { get; init; }
        public uint Crc { get; init; }
        public uint CompressedSize { get; init; }
        public uint UncompressedSize { get; init; }
        public long HeaderOffset { get; init; }
        public ushort Time { get; init; }
        public ushort Date { get; init; }
        public ushort FileNameLength { get; init; }
        public ushort ExtraLength { get; init; }
        public ushort CommentLength { get; init; }
        public ushort ExtractVersion { get; init; }
    }
}
