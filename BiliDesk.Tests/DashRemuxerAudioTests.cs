using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 仅音频下载用 DashRemuxer.TryRemuxAudio 把 B 站音频 .m4s(fMP4) 转成标准非分片 .m4a。
/// 这里用合成的两段 fMP4 音频(样本时长只写 mvex/trex 缺省值, 与 B 站真实音轨一致)验证:
///   1. moov 在 mdat 前面、不再有 moof, stts/stsc/stsz/stco 都是完整普通 MP4 表;
///   2. 单轨输出 track_id=1 时不会误写 stss(视频同步样本表);
///   3. stco 指向的 mdat 位置确实是对应样本字节(标签让 moov 变长时偏移也准确);
///   4. 内嵌 udta/meta/ilst 标签完整可读。
/// </summary>
public class DashRemuxerAudioTests
{
    [Fact]
    public void 单轨音频fmp4转标准m4a并内嵌标签()
    {
        var dir = Directory.CreateTempSubdirectory();
        var srcPath = Path.Combine(dir.FullName, "audio.m4s");
        var outPath = Path.Combine(dir.FullName, "audio.m4a");
        try
        {
            var frag1Samples = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }; // 大小 5 + 7
            var frag2Samples = new byte[] { 21, 22, 23, 24, 25, 26, 27, 28, 29, 30 }; // 大小 6 + 4
            File.WriteAllBytes(srcPath, BuildAudioFmp4(
                (frag1Samples, new[] { 5u, 7u }, 0u),
                (frag2Samples, new[] { 6u, 4u }, 2048u)));

            var cover = new byte[] { 0xFF, 0xD8, 0xFF, 0xDB, 1, 2, 3, 0xFF, 0xD9 };
            var udta = Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags
            {
                Title = "曲名 - 分P1",
                Artist = "UP主昵称",
                TrackNumber = 1,
                CoverBytes = cover
            });
            Assert.NotNull(udta);

            Assert.True(DashRemuxer.TryRemuxAudio(srcPath, outPath, out var err, udta), err);
            Assert.False(File.Exists(outPath + ".tmp"));

            var output = File.ReadAllBytes(outPath);
            var top = ReadTopBoxes(output);
            Assert.Equal(new[] { "ftyp", "moov", "mdat" }, top.Select(b => b.Type).ToArray());

            // 音频 moov 里没有 stss、没有视频 moof; 但 stts/stsc/stsz/stco 都齐
            var moov = top[1];
            Assert.DoesNotContain("stss", Encoding.ASCII.GetString(output, moov.Offset, moov.Size));
            Assert.DoesNotContain("moof", Encoding.ASCII.GetString(output, moov.Offset, moov.Size));

            var moovChildren = ReadChildBoxes(output, moov.Offset + 8, moov.Size - 8);
            var trak = moovChildren.Single(b => b.Type == "trak");
            var mdia = ReadChildBoxes(output, trak.Offset + 8, trak.Size - 8).Single(b => b.Type == "mdia");
            var mdhd = ReadChildBoxes(output, mdia.Offset + 8, mdia.Size - 8).Single(b => b.Type == "mdhd");
            // mdhd: [8..12) v/f, [12..16) creation, [16..20) mod, [20..24) timescale, [24..28) duration
            Assert.Equal(44100u, U32(output, mdhd.Offset + 20));
            Assert.Equal(4096u, U32(output, mdhd.Offset + 24)); // 4 个样本 × 1024

            var tkhd = FindBoxDeep(output, trak.Offset + 8, trak.Size - 8, "tkhd");
            Assert.Equal(1u, U32(output, tkhd.Offset + 20)); // track_id = 1

            var stbl = FindBoxDeep(output, trak.Offset + 8, trak.Size - 8, "stbl");
            Assert.False(HasChild(stbl, output, "stss"));
            var stblChildren = ReadChildBoxes(output, stbl.Offset + 8, stbl.Size - 8);
            Assert.Equal(
                new[] { "stsd", "stts", "stsc", "stsz", "stco" },
                stblChildren.Select(b => b.Type).ToArray());

            // stsz: v/f(4) + sample_size(4) + sample_count(4) 后逐个 u32 大小
            var stsz = stblChildren.Single(b => b.Type == "stsz");
            Assert.Equal(0u, U32(output, stsz.Offset + 12)); // sample_size = 0 逐个列
            Assert.Equal(4u, U32(output, stsz.Offset + 16));
            Assert.Equal(new uint[] { 5, 7, 6, 4 },
                new[] { U32(output, stsz.Offset + 20), U32(output, stsz.Offset + 24),
                        U32(output, stsz.Offset + 28), U32(output, stsz.Offset + 32) });

            // stts: trex 1024 合并成 1 段 4 个样本
            var stts = stblChildren.Single(b => b.Type == "stts");
            Assert.Equal(1u, U32(output, stts.Offset + 12));
            Assert.Equal(4u, U32(output, stts.Offset + 16));
            Assert.Equal(1024u, U32(output, stts.Offset + 20));

            // stco: 2 个分片 = 2 个 chunk; 第一个指向 mdat payload 开头, 第二个在其后 12 字节
            var stco = stblChildren.Single(b => b.Type == "stco");
            Assert.Equal(2u, U32(output, stco.Offset + 12));
            var chunk0 = U32(output, stco.Offset + 16);
            var chunk1 = U32(output, stco.Offset + 20);
            var mdatPayload = top[2].Offset + 8;
            Assert.Equal((uint)mdatPayload, chunk0);
            Assert.Equal((uint)(mdatPayload + 12), chunk1);

            // 真实样本字节逐一比对(证明偏移没有被标签引起的 moov 变长带偏)
            Assert.Equal(frag1Samples, output.Skip((int)chunk0).Take(12).ToArray());
            Assert.Equal(frag2Samples, output.Skip((int)chunk1).Take(10).ToArray());

            // 标签树与内容完整存在
            var udtaBox = moovChildren.Single(b => b.Type == "udta");
            var udtaBytes = output.Skip(udtaBox.Offset).Take(udtaBox.Size).ToArray();
            Assert.Contains("曲名 - 分P1", Encoding.UTF8.GetString(udtaBytes));
            Assert.Contains("UP主昵称", Encoding.UTF8.GetString(udtaBytes));
            Assert.Contains("covr", Encoding.ASCII.GetString(udtaBytes));
        }
        finally
        {
            try { dir.Delete(true); } catch { }
        }
    }

    // ------------------------------------------------------------ 合成 B 站式 fMP4 音频

    private static byte[] BuildAudioFmp4(
        params (byte[] Data, uint[] Sizes, uint DecodeTime)[] frags)
    {
        var ftyp = Box("ftyp", Ascii("M4A "), U32Bytes(0), Ascii("M4A isom"));
        var mvhdPayload = new byte[100]; // 前 4 字节是 FullBox version/flags
        WriteU32(mvhdPayload, 12, 1000); // mvhd timescale (box+20)
        var mvhd = Box("mvhd", mvhdPayload);

        var tkhdPayload = new byte[84];
        WriteU32(tkhdPayload, 12, 1); // track_id (box+20 = payload+12)
        var tkhd = Box("tkhd", tkhdPayload);

        var mdhdPayload = new byte[28];
        WriteU32(mdhdPayload, 12, 44100); // timescale (box+20)
        var mdhd = Box("mdhd", mdhdPayload);
        var minf = Box("minf", Box("stbl", Box("stsd", new byte[4], U32Bytes(1), Box("mp4a", new byte[16]))));
        var trak = Box("trak", tkhd, Box("mdia", mdhd, minf));

        // trex: track_id=1, desc=1, default_duration=1024, default_size=0(大小在 trun 给)
        var trexPayload = new byte[24];
        WriteU32(trexPayload, 4, 1);
        WriteU32(trexPayload, 8, 1);
        WriteU32(trexPayload, 12, 1024);
        WriteU32(trexPayload, 16, 0);
        var mvex = Box("mvex", Box("trex", trexPayload));
        var moov = Box("moov", mvhd, trak, mvex);

        var parts = new List<byte[]> { ftyp, moov };
        foreach (var (data, sizes, decodeTime) in frags)
        {
            var tfhd = FullBox("tfhd", 0, 0x020000, U32Bytes(1)); // default-base-is-moof
            var tfdtPayload = new byte[8];
            WriteU32(tfdtPayload, 4, decodeTime);
            var tfdt = Box("tfdt", tfdtPayload);

            var sizeTable = new byte[sizes.Length * 4];
            for (var i = 0; i < sizes.Length; i++) WriteU32(sizeTable, i * 4, sizes[i]);
            // trun 去掉 FullBox v/f 后的正文: sample_count(4) + data_offset(4) + 样本大小表
            // flags = 0x000201 (data_offset + sample_size), duration 走 trex
            var trunBody = new byte[8 + sizeTable.Length];
            WriteU32(trunBody, 0, (uint)sizes.Length);
            // [4..8) data_offset 先占位, 拼完 moof 再回填
            sizeTable.CopyTo(trunBody, 8);
            var trun = FullBox("trun", 0, 0x000201, trunBody);
            var traf = Box("traf", tfhd, tfdt, trun);
            var moof = Box("moof", traf);

            // data_offset = moof 起点到样本数据的距离 = moof 长度 + mdat 盒头 8 字节
            var trunOffsetInMoof = IndexOf(moof, Ascii("trun")) - 4;
            WriteU32(moof, trunOffsetInMoof + 16, (uint)(moof.Length + 8));

            parts.Add(moof);
            parts.Add(Box("mdat", data));
        }
        return Concat(parts.ToArray());
    }

    /// <summary>普通盒子: 只写 8 字节盒头(size + type), 不自动加 FullBox 的 4 字节 version/flags。</summary>
    private static byte[] Box(string type, params byte[][] payloads)
    {
        var body = Concat(payloads);
        var box = new byte[8 + body.Length];
        WriteU32(box, 0, (uint)box.Length);
        Ascii(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] FullBox(string type, byte version, uint flags, params byte[][] payloads)
    {
        var vf = new byte[4];
        vf[0] = version;
        vf[1] = (byte)((flags >> 16) & 0xFF);
        vf[2] = (byte)((flags >> 8) & 0xFF);
        vf[3] = (byte)(flags & 0xFF);
        return Box(type, new[] { vf }.Concat(payloads).ToArray());
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static byte[] U32Bytes(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    private static void WriteU32(byte[] b, int offset, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(offset, 4), v);

    private static byte[] Concat(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var p in parts) ms.Write(p, 0, p.Length);
        return ms.ToArray();
    }

    private static int IndexOf(byte[] data, byte[] needle)
    {
        for (var i = 0; i <= data.Length - needle.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length; j++) if (data[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private sealed record BoxInfo(string Type, int Offset, int Size);

    private static List<BoxInfo> ReadTopBoxes(byte[] data) => ReadChildBoxes(data, 0, data.Length);

    private static List<BoxInfo> ReadChildBoxes(byte[] data, int start, int length)
    {
        var list = new List<BoxInfo>();
        var end = start + length;
        for (var p = start; p + 8 <= end;)
        {
            var size = (int)U32(data, p);
            if (size < 8 || p + size > end) break;
            list.Add(new BoxInfo(Encoding.ASCII.GetString(data, p + 4, 4), p, size));
            p += size;
        }
        return list;
    }

    private static BoxInfo FindBoxDeep(byte[] data, int start, int length, string type)
    {
        foreach (var b in ReadChildBoxes(data, start, length))
        {
            if (b.Type == type) return b;
            var found = TryFindInContainer(data, b, type);
            if (found != null) return found;
        }
        throw new InvalidOperationException("找不到盒子 " + type);
    }

    private static BoxInfo? TryFindInContainer(byte[] data, BoxInfo box, string type)
    {
        if (box.Type is not ("trak" or "mdia" or "minf" or "stbl" or "moov")) return null;
        foreach (var child in ReadChildBoxes(data, box.Offset + 8, box.Size - 8))
        {
            if (child.Type == type) return child;
            var nested = TryFindInContainer(data, child, type);
            if (nested != null) return nested;
        }
        return null;
    }

    private static bool HasChild(BoxInfo parent, byte[] data, string type) =>
        FindChildOrNull(data, parent, type) != null;

    private static BoxInfo? FindChildOrNull(byte[] data, BoxInfo parent, string type)
    {
        foreach (var c in ReadChildBoxes(data, parent.Offset + 8, parent.Size - 8))
        {
            if (c.Type == type) return c;
            var r = FindChildOrNull(data, c, type);
            if (r != null) return r;
        }
        return null;
    }
}
