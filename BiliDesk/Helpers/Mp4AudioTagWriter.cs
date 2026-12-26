using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>写入音频 MP4(m4a) 的 iTunes 标签数据。</summary>
public sealed class Mp4AudioTags
{
    /// <summary>©nam 曲名(纯逻辑层只负责原样写入, 分 P 拼接由调用方决定)</summary>
    public string Title { get; init; } = "";

    /// <summary>©ART 艺术家(这里是 UP 主昵称)</summary>
    public string Artist { get; init; } = "";

    /// <summary>©alb 专辑(一般用主视频标题)</summary>
    public string Album { get; init; } = "";

    /// <summary>©day 年份(如 "2026", 空 = 不写)</summary>
    public string Year { get; init; } = "";

    /// <summary>©cmt 备注(写 B 站原视频链接, 方便回溯来源)</summary>
    public string Comment { get; init; } = "";

    /// <summary>trkn 曲目号(&gt;0 才写; 分 P 序号)</summary>
    public int TrackNumber { get; init; }

    /// <summary>trkn 总曲目数(0 = 不写总数, 只写曲目号)</summary>
    public int TrackCount { get; init; }

    /// <summary>covr 封面字节(必须是 JPEG 或 PNG; 其它格式由调用方先转码, 非 JPEG/PNG 会被忽略)</summary>
    public byte[]? CoverBytes { get; init; }
}

/// <summary>
/// 纯 C# 生成 MP4 音频标签盒(<c>moov/udta/meta/ilst</c>), 不依赖 ffmpeg 或第三方标签库。
///
/// 结构细节:
///   · <c>meta</c> 是 FullBox: 8 字节盒头之后还有 4 字节 version/flags(全 0), 再才是子盒;
///   · 子盒为 <c>hdlr</c>(handler_type = "mdir", Apple 元数据处理器) + <c>ilst</c>;
///   · ©nam 等四字符码里的 © 是 MacRoman 0xA9 单字节, 不能按 UTF-8 写成两字节(否则盒类型变 5 字节全乱);
///   · 每个 ilst 子项里包一个 <c>data</c> 盒: 类型标识(u32, 文本 UTF-8=1 / JPEG=13 / PNG=14) + 保留位(u32=0) + 载荷;
///   · trkn 用 8 字节数值载荷(前 2 字节保留 + 曲目号 u16 + 总曲目数 u16 + 后 2 字节保留), 类型标识 0。
///
/// 本类只负责生成 <c>udta</c> 字节, 由 <see cref="DashRemuxer.TryRemuxAudio"/> 在建 moov 时一次拼装,
/// 因此不需要事后二次改写 moov 和修正 stco/co64 偏移。
/// </summary>
public static class Mp4AudioTagWriter
{
    private static readonly byte[] TextDataType = { 0, 0, 0, 1 };
    private static readonly byte[] JpegDataType = { 0, 0, 0, 13 };
    private static readonly byte[] PngDataType = { 0, 0, 0, 14 };
    private static readonly byte[] Zero4 = new byte[4];

    private static readonly byte[] TypeNam = { 0xA9, (byte)'n', (byte)'a', (byte)'m' };
    private static readonly byte[] TypeArt = { 0xA9, (byte)'A', (byte)'R', (byte)'T' };
    private static readonly byte[] TypeAlb = { 0xA9, (byte)'a', (byte)'l', (byte)'b' };
    private static readonly byte[] TypeDay = { 0xA9, (byte)'d', (byte)'a', (byte)'y' };
    private static readonly byte[] TypeCmt = { 0xA9, (byte)'c', (byte)'m', (byte)'t' };
    private static readonly byte[] TypeTrkn = { (byte)'t', (byte)'r', (byte)'k', (byte)'n' };
    private static readonly byte[] TypeCovr = { (byte)'c', (byte)'o', (byte)'v', (byte)'r' };

    /// <summary>
    /// 生成带 meta+ilst 的完整 udta 盒。若所有字段与封面都为空, 返回 null(不往 moov 塞空壳 udta)。
    /// </summary>
    public static byte[]? BuildMetadataUdta(Mp4AudioTags? tags)
    {
        if (tags == null) return null;

        var items = new List<byte[]>();
        AddTextItem(items, TypeNam, tags.Title);
        AddTextItem(items, TypeArt, tags.Artist);
        AddTextItem(items, TypeAlb, tags.Album);
        AddTextItem(items, TypeDay, tags.Year);
        AddTextItem(items, TypeCmt, tags.Comment);

        if (tags.TrackNumber > 0)
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), (ushort)Math.Min(tags.TrackNumber, ushort.MaxValue));
            if (tags.TrackCount > 0)
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4, 2), (ushort)Math.Min(tags.TrackCount, ushort.MaxValue));
            items.Add(BuildItem(TypeTrkn, Zero4, payload));
        }

        if (TryClassifyCover(tags.CoverBytes, out var coverType, out var coverPayload))
            items.Add(BuildItem(TypeCovr, coverType, coverPayload));

        if (items.Count == 0) return null;

        var ilstPayload = Concat(items);
        var ilst = MakeBox(Ascii("ilst"), ilstPayload);
        var hdlr = BuildHdlr();
        // meta 的 FullBox 4 字节 version/flags 紧跟在盒头后、子盒之前
        var meta = MakeBox(Ascii("meta"), Concat(new byte[4], hdlr, ilst));
        return MakeBox(Ascii("udta"), meta);
    }

    private static void AddTextItem(List<byte[]> into, byte[] type4, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var payload = Encoding.UTF8.GetBytes(text.Trim());
        into.Add(BuildItem(type4, TextDataType, payload));
    }

    /// <summary>识别 JPEG / PNG 魔数; 其它格式(如 WebP)返回 false, 绝不把 WebP 冒充 JPEG 写进 covr。</summary>
    private static bool TryClassifyCover(byte[]? cover, out byte[] type, out byte[] payload)
    {
        type = Array.Empty<byte>();
        payload = Array.Empty<byte>();
        if (cover == null || cover.Length < 8) return false;

        if (cover[0] == 0xFF && cover[1] == 0xD8 && cover[2] == 0xFF)
        {
            type = JpegDataType;
            payload = cover;
            return true;
        }
        if (cover[0] == 0x89 && cover[1] == 0x50 && cover[2] == 0x4E && cover[3] == 0x47 &&
            cover[4] == 0x0D && cover[5] == 0x0A && cover[6] == 0x1A && cover[7] == 0x0A)
        {
            type = PngDataType;
            payload = cover;
            return true;
        }
        return false;
    }

    private static byte[] BuildItem(byte[] itemType, byte[] dataType, byte[] payload)
    {
        // data 盒: [size]['data'][type u32][locale u32 = 0][payload]
        var dataBox = MakeBox(Ascii("data"), Concat(dataType, Zero4, payload));
        return MakeBox(itemType, dataBox);
    }

    private static byte[] BuildHdlr()
    {
        // FullBox version/flags(4) + pre_defined(4) + handler_type("mdir") + reserved(12) + name(null 结尾)
        var nameBytes = Encoding.ASCII.GetBytes("Apple\0");
        var hdlrPayload = new byte[4 + 4 + 4 + 12 + nameBytes.Length];
        Encoding.ASCII.GetBytes("mdir").CopyTo(hdlrPayload, 8);
        nameBytes.CopyTo(hdlrPayload, 24);
        return MakeBox(Ascii("hdlr"), hdlrPayload);
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] MakeBox(byte[] type4, byte[] payload)
    {
        var box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        type4.CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] Concat(List<byte[]> parts) => Concat(parts.ToArray());

    private static byte[] Concat(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var p in parts)
            if (p != null && p.Length > 0) ms.Write(p, 0, p.Length);
        return ms.ToArray();
    }
}
