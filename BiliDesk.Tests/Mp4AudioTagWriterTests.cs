using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

public class Mp4AudioTagWriterTests
{
    private static readonly byte[] FakeJpeg =
        { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9 };

    [Fact]
    public void 生成的udta包含meta_fullbox头与全部标签项()
    {
        var tags = new Mp4AudioTags
        {
            Title = "测试标题 🎵",
            Artist = "某 UP 主",
            Album = "专辑标题",
            Year = "2026",
            Comment = "https://www.bilibili.com/video/BV1xx",
            TrackNumber = 3,
            TrackCount = 12,
            CoverBytes = FakeJpeg
        };
        var udta = Mp4AudioTagWriter.BuildMetadataUdta(tags);
        Assert.NotNull(udta);

        var outer = ParseChildren(udta!, 0, udta!.Length);
        var child = Assert.Single(outer);
        Assert.Equal("udta", child.Type);
        Assert.Equal(udta.Length, child.Size);

        // meta: [0..8) 盒头, [8..12) FullBox version/flags, [12..) 才是 hdlr / ilst
        var meta = ParseChildren(udta!, child.Offset + 8, (int)child.Size - 8).Single();
        Assert.Equal("meta", meta.Type);
        Assert.Equal(new byte[4], udta!.Skip(meta.Offset + 8).Take(4).ToArray());
        var metaChildren = ParseChildren(udta, meta.Offset + 12, (int)meta.Size - 12);
        Assert.Equal(new[] { "hdlr", "ilst" }, metaChildren.Select(c => c.Type).ToArray());

        var hdlr = metaChildren[0];
        // hdlr: 盒头 8 + v/f 4 + pre_defined 4 = 16 字节之后才是 handler_type "mdir"
        Assert.Equal("mdir", Encoding.ASCII.GetString(udta!, hdlr.Offset + 16, 4));

        var items = ParseChildren(udta, metaChildren[1].Offset + 8, (int)metaChildren[1].Size - 8);
        // © 是单字节 0xA9: 如果误用 UTF-8(两字节), 后续子项的偏移会全部错位, 下面解析会直接失败
        Assert.Equal(
            new[] { "©nam", "©ART", "©alb", "©day", "©cmt", "trkn", "covr" },
            items.Select(i => ReadMacRoman4(i.TypeBytes)).ToArray());

        var dict = items.ToDictionary(
            i => ReadMacRoman4(i.TypeBytes), i => i);
        Assert.Equal("测试标题 🎵", ReadText(udta, dict["©nam"]));
        Assert.Equal("某 UP 主", ReadText(udta, dict["©ART"]));
        Assert.Equal("专辑标题", ReadText(udta, dict["©alb"]));
        Assert.Equal("2026", ReadText(udta, dict["©day"]));

        // trkn: data 类型 0, 载荷 8 字节, 曲目号在第 2..4 字节, 总数在第 4..6 字节
        var trknData = ParseChildren(udta, dict["trkn"].Offset + 8, (int)dict["trkn"].Size - 8).Single();
        var trknPayloadOffset = trknData.Offset + 16;
        Assert.Equal(0u, ReadU32(udta, trknData.Offset + 8));
        Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(udta!.AsSpan(trknPayloadOffset + 2, 2)));
        Assert.Equal(12, BinaryPrimitives.ReadUInt16BigEndian(udta.AsSpan(trknPayloadOffset + 4, 2)));

        // covr: data 类型 13 = JPEG
        var covrData = ParseChildren(udta, dict["covr"].Offset + 8, (int)dict["covr"].Size - 8).Single();
        Assert.Equal(13u, ReadU32(udta, covrData.Offset + 8));
        var coverPayload = udta.Skip(covrData.Offset + 16).Take((int)covrData.Size - 16).ToArray();
        Assert.Equal(FakeJpeg, coverPayload);
    }

    [Fact]
    public void Webp封面不会被冒充JPEG写进covr()
    {
        var webp = Encoding.ASCII.GetBytes("RIFF\x24\x00\x00\x00WEBPVP8 ").ToArray();
        // 只有一张不被支持的 WebP 时没有任何可写项 → 不生成空 udta
        Assert.Null(Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags { CoverBytes = webp }));

        // 有文字标签时忽略 WebP, 只保留文字
        var udta = Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags
        {
            Title = "只有标题",
            CoverBytes = webp
        });
        Assert.NotNull(udta);
        Assert.Contains("只有标题", Encoding.UTF8.GetString(udta!));
        Assert.DoesNotContain("covr", Encoding.ASCII.GetString(udta!));
    }

    [Fact]
    public void PNG封面使用类型14_空白字段全部省略()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var udta = Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags
        {
            Title = "   ",
            Artist = "",
            CoverBytes = png
        });
        Assert.NotNull(udta);
        Assert.Single(ParseChildren(udta!, 0, udta!.Length)); // 只有 meta

        var text = Encoding.ASCII.GetString(udta!);
        Assert.Contains("ilst", text);
        Assert.Contains("covr", text);
        Assert.DoesNotContain("©nam", Encoding.Latin1.GetString(udta!));

        var covrIdx = IndexOf(udta!, Encoding.ASCII.GetBytes("covr"));
        var dataIdx = IndexOf(udta!, Encoding.ASCII.GetBytes("data"), covrIdx);
        Assert.Equal(14u, ReadU32(udta!, dataIdx + 4));

        Assert.Null(Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags()));
        Assert.Null(Mp4AudioTagWriter.BuildMetadataUdta(null));
    }

    [Fact]
    public void 保存格式标签映射与音频文件名标签()
    {
        foreach (var output in new[]
                 { DownloadOutput.MuxedMp4, DownloadOutput.Separate, DownloadOutput.AudioOnly, DownloadOutput.CoverOnly })
        {
            Assert.Equal(output, DownloadSelection.OutputOfLabel(DownloadSelection.LabelOfOutput(output)));
        }
        Assert.Equal(DownloadOutput.MuxedMp4, DownloadSelection.OutputOfLabel("不认识的格式"));
        Assert.Equal("无损", DownloadSelection.BuildAudioLabel(AudioTier.HiRes, "无损"));
        Assert.Equal("192K", DownloadSelection.BuildAudioLabel(AudioTier.Aac192, "单流(无独立音轨)"));

        var audioReq = new VideoDownloadRequest
        {
            Bvid = "BV1", Cid = 100, Output = DownloadOutput.AudioOnly, AudioTier = AudioTier.Aac192
        };
        var videoReq = new VideoDownloadRequest
        {
            Bvid = "BV1", Cid = 100, Output = DownloadOutput.MuxedMp4, AudioTier = AudioTier.Aac192
        };
        Assert.NotEqual(DownloadQueueStore.BuildId(audioReq), DownloadQueueStore.BuildId(videoReq));
    }

    // ------------------------------------------------------------ 字节解析小工具

    private sealed record BoxView(int Offset, int Size, byte[] TypeBytes)
    {
        public string Type => Encoding.ASCII.GetString(TypeBytes);
    }

    private static List<BoxView> ParseChildren(byte[] data, int start, int length)
    {
        var result = new List<BoxView>();
        var end = start + length;
        for (var p = start; p + 8 <= end;)
        {
            var size = (int)ReadU32(data, p);
            if (size < 8 || p + size > end) break;
            result.Add(new BoxView(p, size, data.Skip(p + 4).Take(4).ToArray()));
            p += size;
        }
        return result;
    }

    private static string ReadText(byte[] udta, BoxView item)
    {
        var dataBox = ParseChildren(udta, item.Offset + 8, (int)item.Size - 8).Single();
        Assert.Equal(1u, ReadU32(udta, dataBox.Offset + 8)); // 文本类型 1
        return Encoding.UTF8.GetString(udta, dataBox.Offset + 16, (int)dataBox.Size - 16);
    }

    private static string ReadMacRoman4(byte[] type4)
    {
        // 只处理本测试用到的 ASCII + 0xA9(©)
        var chars = type4.Select(b => b == 0xA9 ? '©' : (char)b).ToArray();
        return new string(chars);
    }

    private static uint ReadU32(byte[] b, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(offset, 4));

    private static int IndexOf(byte[] haystack, byte[] needle, int start = 0)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }
}
