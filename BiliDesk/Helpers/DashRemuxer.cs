using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>
/// 把 B 站 DASH 的两路分片流(视频/音频各一个 .m4s)纯拷贝合成一个本地 mp4。
///
/// 为什么需要它: 只有"单一输入"(一个本地 mp4)能同时拿到快跳转与完整结尾 —— 远端双流
///   `input-slave` 的跳转只作用在主输入上, 画面恢复明显更慢。结尾缺失(1911ms)的根因
///   其实是 libvlc 自带 mp4 demux 读不出 B 站 fMP4 最后一个分片的 bug, 已用 Media 级
///   `:demux=avformat` 修掉(见 PlayerWindow.BuildMedia); 合流如今只剩"seek 更快更准"的收益。
///
/// 产出必须是"普通 MP4"(完整样本表), 不是分片 MP4: 没有索引的分片 MP4 跳转时只能靠
///   解复用器边扫边定位, 落点不保证落在同步样本上, 会跳转花屏 + 音轨不同步。
///   B 站单流文件(durl)是普通 MP4(ftyp+moov+free+mdat), moov 里是完整 stbl
///   (stts/ctts/stss/stsc/stsz/stco), 解复用器据此能精确跳到关键帧。样本数据仍是原字节
///   拷贝、不重编码, 只是把 trun 的样本表翻译成 stts/ctts/stss/stsc/stsz/stco。
///
/// 六个"不经手就会错"的点:
///   1. 样本数据只搬不改: 分片样本在源文件里连续(起点 = moof 起点 + trun.data_offset,
///      长度 = 各样本 size 之和), 整段拷贝即可。
///   2. tfdt / 样本时长用 mdhd 的媒体时间基换算秒(视频 16000 / 音频 44100), 不是 mvhd 的 1000,
///      用错会把两路的交错顺序整体排错。
///   3. 两路 trak 的 track_id 原本都是 1, 合进同一 moov 必须把音频改成 2。
///   4. elst 必须保留 media_time(视频 1600 / 音频 0): 那是 B 站有意的 0.1 秒音画对位
///      (视频首个样本的 cts 偏移正好 1600); 只把占位的 segment_duration 补成该轨真实时长。
///   5. stss 只能由样本标志推: 视频每个分片的第 1 个样本是同步样本
///      (`first_sample_flags=0x02000000`, non-sync 位为 0), 其余用 tfhd 默认标志
///      (`0x01010000`, non-sync 位为 1)。这份表是跳转能不能准的关键。
///   6. moov 在 mdat 前面, 写 moov 前需要知道 mdat 里每个分片的位置: 先用占位偏移组一遍
///      moov 拿到长度(只取决于表的条目数, 与偏移值无关), 再填真实偏移重建。两次长度必须
///      一致, 不一致说明有依赖偏移长度的东西, 直接放弃(宁可回落到远端播放)。
/// </summary>
public static class DashRemuxer
{
    private const int CopyBufSize = 256 * 1024;

    /// <summary>
    /// 32 位 mdat 头放不下载荷时, 需要换成 16 字节的 largesize 头。
    /// 单独抽成方法是为了可单测 —— 这段逻辑只在 >4GB 的输出上生效, 手工造一个 4GB 文件不现实。
    /// </summary>
    public static bool NeedsLargeMdat(long payloadBytes) => payloadBytes + 8 > uint.MaxValue;

    /// <summary>mdat 起点 + 载荷超过 32 位偏移上限时, stco 必须换成 co64。</summary>
    public static bool NeedsCo64(long mdatStart, long payloadBytes)
        => mdatStart + payloadBytes > uint.MaxValue;

    /// <summary>合流。失败返回 false 并给出原因(调用方会当作"没这个优化", 照旧远端播放)</summary>
    public static bool TryMerge(string videoPath, string audioPath, string outPath, out string? error)
    {
        error = null;
        FileStream? vFs = null, aFs = null;
        var tmp = outPath + ".tmp";
        try
        {
            vFs = OpenRead(videoPath);
            aFs = OpenRead(audioPath);

            var v = SourceTrack.Parse(vFs, 1, out var verr);
            if (v == null) { error = "视频流: " + verr; return false; }
            var a = SourceTrack.Parse(aFs, 2, out var aerr);
            if (a == null) { error = "音频流: " + aerr; return false; }
            if (v.Frags.Count == 0 || a.Frags.Count == 0) { error = "没有解析到分片"; return false; }

            // 交错顺序: 按各分片的解码时刻(同刻先视频)
            var all = new List<Frag>(v.Frags.Count + a.Frags.Count);
            all.AddRange(v.Frags);
            all.AddRange(a.Frags);
            all.Sort((x, y) =>
            {
                var c = x.Seconds.CompareTo(y.Seconds);
                return c != 0 ? c : x.TrackId.CompareTo(y.TrackId);
            });

            // 1) 先排好 mdat 里的位置(写入顺序 = 上面这个顺序), 供 stco 用
            long offset = 0;
            foreach (var f in all)
            {
                f.OutOffset = offset;
                offset += f.TotalSize;
            }
            var mdatPayload = offset;

            // 支持 >4GB 的输出(4K 长视频整段下载)。
            //   ISO 14496-12 里 mdat 的 32 位 size 放不下时要改成 largesize(16 字节头);
            //   同理 stco 里的绝对偏移超过 uint.MaxValue 时要换成 co64(8 字节/条)。
            //   这两件事必须成对判断: 只换 mdat 不换 co64, 解复用器会读到截断的偏移。
            var largeMdat = NeedsLargeMdat(mdatPayload);

            // 2) 占位偏移组一遍 moov, 只为拿长度
            var moovProbe = BuildMoov(v, a, 0, useCo64: false);
            var mdatStart = v.Ftyp.Length + moovProbe.Length + (largeMdat ? 16 : 8);

            // co64 的条目比 stco 宽, 会改变 moov 长度 ⇒ 需要重算一次长度, 否则偏移会整体错位
            var useCo64 = NeedsCo64(mdatStart, mdatPayload);
            byte[] moov;
            if (useCo64)
            {
                var probe64 = BuildMoov(v, a, 0, useCo64: true);
                mdatStart = v.Ftyp.Length + probe64.Length + (largeMdat ? 16 : 8);
                moov = BuildMoov(v, a, mdatStart, useCo64: true);
                if (moov.Length != probe64.Length)
                {
                    error = "内部错误: moov 两次构建长度不一致(co64)";
                    return false;
                }
            }
            else
            {
                // 3) 填真实偏移重建(moov 里没有长度依赖偏移值的东西, 两次长度必须相等)
                moov = BuildMoov(v, a, mdatStart, useCo64: false);
                if (moov.Length != moovProbe.Length)
                {
                    error = "内部错误: moov 两次构建长度不一致";
                    return false;
                }
            }

            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                       FileShare.None, CopyBufSize, false))
            {
                dst.Write(v.Ftyp, 0, v.Ftyp.Length);
                dst.Write(moov, 0, moov.Length);

                // mdat 头: 32 位放得下就用 8 字节头; 放不下改成 size=1 + largesize 的 16 字节头
                if (largeMdat)
                {
                    var bigHdr = new byte[16];
                    WriteU32(bigHdr, 0, 1);
                    Encoding.ASCII.GetBytes("mdat").CopyTo(bigHdr, 4);
                    WriteU64(bigHdr, 8, (ulong)(mdatPayload + 16));
                    dst.Write(bigHdr, 0, 16);
                }
                else
                {
                    // 用 total - 8 反推实际大小, 保证与实际写入一致
                    var hdr = new byte[8];
                    WriteU32(hdr, 0, (uint)(mdatPayload + 8));
                    Encoding.ASCII.GetBytes("mdat").CopyTo(hdr, 4);
                    dst.Write(hdr, 0, 8);
                }

                foreach (var f in all) CopyBytes(f.Track.Fs, f.SrcDataStart, dst, f.TotalSize);
            }

            // 全部写完才改名: 中断/失败时不会留下一个"看着正常其实是半截"的文件
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmp, outPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不影响结果 */ }
            vFs?.Dispose();
            aFs?.Dispose();
        }
    }

    /// <summary>
    /// 把单路 B 站音频 .m4s(fMP4 分片) 转成标准非分片 .m4a(moov 前置、完整 stbl),
    /// 可选在 moov 里一次写入 <paramref name="tagsUdta"/>(由 <see cref="Mp4AudioTagWriter"/> 生成的 udta)。
    ///
    /// 与 <see cref="TryMerge"/> 同一套纯拷贝原则: 样本字节原样搬进 mdat, 不重编码、不引 ffmpeg;
    /// 因为标签在建 moov 时就一并算好长度, stco/co64 直接写最终偏移, 无需事后二次修补文件。
    /// </summary>
    public static bool TryRemuxAudio(string audioPath, string outPath, out string? error, byte[]? tagsUdta = null)
    {
        error = null;
        FileStream? aFs = null;
        var tmp = outPath + ".tmp";
        try
        {
            aFs = OpenRead(audioPath);
            var a = SourceTrack.Parse(aFs, 1, out var aerr);
            if (a == null) { error = "音频流: " + aerr; return false; }
            if (a.Frags.Count == 0) { error = "音频流没有解析到分片"; return false; }

            long mdatPayload = 0;
            foreach (var f in a.Frags)
            {
                f.OutOffset = mdatPayload;
                mdatPayload += f.TotalSize;
            }
            if (mdatPayload <= 0) { error = "音频流没有可用样本"; return false; }

            var largeMdat = NeedsLargeMdat(mdatPayload);

            var moovProbe = BuildAudioMoov(a, 0, useCo64: false, tagsUdta);
            var mdatStart = a.Ftyp.Length + moovProbe.Length + (largeMdat ? 16 : 8);
            var useCo64 = NeedsCo64(mdatStart, mdatPayload);

            byte[] moov;
            if (useCo64)
            {
                var probe64 = BuildAudioMoov(a, 0, useCo64: true, tagsUdta);
                mdatStart = a.Ftyp.Length + probe64.Length + (largeMdat ? 16 : 8);
                moov = BuildAudioMoov(a, mdatStart, useCo64: true, tagsUdta);
                if (moov.Length != probe64.Length)
                {
                    error = "内部错误: 音频 moov 两次构建长度不一致(co64)";
                    return false;
                }
            }
            else
            {
                moov = BuildAudioMoov(a, mdatStart, useCo64: false, tagsUdta);
                if (moov.Length != moovProbe.Length)
                {
                    error = "内部错误: 音频 moov 两次构建长度不一致";
                    return false;
                }
            }

            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                       FileShare.None, CopyBufSize, false))
            {
                dst.Write(a.Ftyp, 0, a.Ftyp.Length);
                dst.Write(moov, 0, moov.Length);

                if (largeMdat)
                {
                    var bigHdr = new byte[16];
                    WriteU32(bigHdr, 0, 1);
                    Encoding.ASCII.GetBytes("mdat").CopyTo(bigHdr, 4);
                    WriteU64(bigHdr, 8, (ulong)(mdatPayload + 16));
                    dst.Write(bigHdr, 0, 16);
                }
                else
                {
                    var hdr = new byte[8];
                    WriteU32(hdr, 0, (uint)(mdatPayload + 8));
                    Encoding.ASCII.GetBytes("mdat").CopyTo(hdr, 4);
                    dst.Write(hdr, 0, 8);
                }

                foreach (var f in a.Frags) CopyBytes(a.Fs, f.SrcDataStart, dst, f.TotalSize);
            }

            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmp, outPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不影响结果 */ }
            aFs?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 数据模型

    /// <summary>一个样本(只需要能写回 stbl 的字段)</summary>
    private sealed class Sample
    {
        public int Size;
        public long Duration;     // 媒体时间基单位
        public int Flags;         // sample flags(non-sync 位在 0x00010000)
        public int CtsOffset;     // composition time offset(PTS = DTS + 它)
        public bool IsSync => (Flags & 0x0001_0000) == 0;
    }

    /// <summary>一个源分片(展开成输出里"一段连续样本" = 一个 chunk)</summary>
    private sealed class Frag
    {
        public SourceTrack Track = null!;
        public int TrackId => Track.TrackId;
        public double Seconds;          // 解码时刻(秒)
        public long SrcDataStart;       // 该分片样本数据在源文件里的起点
        public long TotalSize;          // 所有样本大小之和
        public readonly List<Sample> Samples = new();
        public long OutOffset;          // 在输出 mdat 载荷中的偏移(回填到 stco)
    }

    private sealed class SourceTrack
    {
        public FileStream Fs = null!;
        /// <summary>**输出**里的 track id(视频 1 / 音频 2)</summary>
        public int TrackId;
        /// <summary>**源文件里**自己声明的 track id。两路各自都是独立 init 段, 所以都是 1 ——
        /// 校验只能验"同一文件内前后一致", 不能拿它跟输出 id 比。</summary>
        public int SrcTrackId;
        public byte[] Ftyp = Array.Empty<byte>();
        public byte[] Mvhd = Array.Empty<byte>();
        public int MvhdVersion;
        public long MvhdTimescale = 1000;
        public int MvhdDurationOffset;
        public byte[] Trak = Array.Empty<byte>();
        public byte[] Stsd = Array.Empty<byte>();
        public int MdiaSizeOffset = -1;
        public int MinfSizeOffset = -1;
        public int TkhdVersion;
        public int TkhdIdOffset = -1;
        public int TkhdDurationOffset = -1;
        public int MdhdVersion;
        public int MdhdDurationOffset = -1;
        public int MdhdTimescale;
        public int ElstVersion;
        public int ElstSegDurOffset = -1;
        /// <summary>elst 第一条是不是 media_time=-1 的**空编辑**(是 => segment_duration 不补, 保持原样)</summary>
        public bool ElstFirstEntryIsEmpty;
        /// <summary>**主编辑**(media_time >= 0 的那条)的 media_time 字段在 trak 里的偏移; -1 = 没有</summary>
        public int ElstMediaTimeOffset = -1;
        /// <summary>主编辑当前的 media_time 值</summary>
        public long ElstMainMediaTime;
        public byte[] Udta = Array.Empty<byte>();
        public readonly List<Frag> Frags = new();

        /// <summary>
        /// moov 里 <c>mvex/trex</c> 声明的轨道缺省样本时长/大小(按 track id 索引)。
        ///
        /// ISO/IEC 14496-12 的缺省链是三级:
        ///   trun.sample_duration → tfhd.default_sample_duration → trex.default_sample_duration。
        ///   B 站的音频流(CBR, 每帧 1024 采样)只给到第三级: trun 里不带 sample_duration、
        ///   tfhd 也不带 default_sample_duration。
        ///   少了这一级回落, 每个样本的时长都算成 0 → 合流直接失败("音频流: 样本时长为 0"),
        ///   下载只好退到 durl 单流 —— 而 durl 对多数视频只给 360P, 于是"选了 1080P 却拿到 360P"。
        /// </summary>
        public readonly Dictionary<int, (long Duration, long Size)> TrexDefaults = new();

        /// <summary>moov 里只有一条 trex 时的兜底值(track id 对不上时用)。</summary>
        public (long Duration, long Size) TrexOnly = (0, 0);

        /// <summary>按 track id 取 trex 缺省值; 对不上就退回"唯一那条 trex"。</summary>
        public (long Duration, long Size) LookupTrexDefault(int trackId)
        {
            if (TrexDefaults.TryGetValue(trackId, out var v)) return v;
            return TrexOnly;
        }

        /// <summary>媒体时长(媒体时间基单位) = 所有样本时长之和</summary>
        public long MediaDuration
        {
            get
            {
                long sum = 0;
                foreach (var f in Frags) foreach (var s in f.Samples) sum += s.Duration;
                return sum;
            }
        }

        /// <summary>
        /// 解析一个 .m4s: 取 init 段(ftyp/moov 里需要的东西) + 逐分片展开成样本表。
        /// 结构不认识就返回 null 并给出原因 —— 宁可回落到远端播放, 也不要产出一个坏文件。
        /// </summary>
        public static SourceTrack? Parse(FileStream fs, int trackId, out string error)
        {
            error = "";
            var t = new SourceTrack { Fs = fs, TrackId = trackId };
            var top = TopLevelBoxes(fs);

            foreach (var b in top)
            {
                if (b.Type == "ftyp") t.Ftyp = ReadBox(fs, b.Offset, b.Size);
                else if (b.Type == "moov" && !t.ParseMoov(ReadBox(fs, b.Offset, b.Size), out error)) return null;
            }
            if (t.Ftyp.Length == 0) { error = "缺 ftyp"; return null; }
            if (t.Trak.Length == 0) { error = "缺 trak"; return null; }
            if (t.Stsd.Length == 0) { error = "缺 stsd"; return null; }
            if (t.MdhdTimescale <= 0) { error = "缺 mdhd.timescale"; return null; }

            for (var i = 0; i < top.Count; i++)
            {
                if (top[i].Type != "moof") continue;
                if (i + 1 >= top.Count || top[i + 1].Type != "mdat") { error = "moof 后面不是 mdat"; return null; }
                var moof = ReadBox(fs, top[i].Offset, top[i].Size);
                var frag = ParseFragment(t, moof, top[i].Offset, top[i + 1], out error);
                if (frag == null) return null;
                t.Frags.Add(frag);
            }
            return t;
        }

        /// <summary>解析 moov: 留下需要搬/打补丁的东西, 并记下各长度字段的位置</summary>
        private bool ParseMoov(byte[] moov, out string error)
        {
            error = "";
            foreach (var (type, off, size, hdr) in ChildrenOf(moov))
            {
                switch (type)
                {
                    case "mvhd":
                        Mvhd = Slice(moov, off, size);
                        MvhdVersion = Mvhd[8];
                        if (MvhdVersion == 0)
                        {
                            MvhdTimescale = ReadU32(Mvhd, 20);
                            MvhdDurationOffset = 24;
                        }
                        else
                        {
                            MvhdTimescale = ReadU32(Mvhd, 28);
                            MvhdDurationOffset = 32;
                        }
                        break;

                    case "trak":
                        {
                            Trak = Slice(moov, off, size);
                            var path = FindPath(moov, off + hdr, off + size, "mdia", "minf", "stbl");
                            if (path.Count != 3) { error = "trak 里找不到 mdia/minf/stbl"; return false; }
                            // path 是 moov 内的绝对下标, 换算成 Trak 数组内的相对下标
                            MdiaSizeOffset = path[0].Offset - off;
                            MinfSizeOffset = path[1].Offset - off;

                            var stblOff = path[2].Offset;
                            var stblSize = path[2].Size;
                            foreach (var (bt, bo, bs, _) in Children(moov, stblOff + 8, stblOff + stblSize))
                            {
                                if (bt == "stsd") Stsd = Slice(moov, bo, bs);
                            }
                            if (Stsd.Length == 0) { error = "stbl 里没有 stsd"; return false; }

                            var tk = FindPath(moov, off + hdr, off + size, "tkhd");
                            if (tk.Count != 1) { error = "trak 里找不到 tkhd"; return false; }
                            TkhdVersion = moov[tk[0].Offset + 8];
                            TkhdIdOffset = tk[0].Offset + (TkhdVersion == 0 ? 20 : 28) - off;
                            TkhdDurationOffset = tk[0].Offset + (TkhdVersion == 0 ? 28 : 40) - off;

                            var md = FindPath(moov, off + hdr, off + size, "mdia", "mdhd");
                            if (md.Count != 2) { error = "trak 里找不到 mdia/mdhd"; return false; }
                            MdhdVersion = moov[md[1].Offset + 8];
                            MdhdTimescale = (int)(MdhdVersion == 0
                                ? ReadU32(moov, md[1].Offset + 20)
                                : ReadU32(moov, md[1].Offset + 28));
                            MdhdDurationOffset = md[1].Offset + (MdhdVersion == 0 ? 24 : 32) - off;

                            var elst = FindPath(moov, off + hdr, off + size, "edts", "elst");
                            if (elst.Count == 2)
                            {
                                ElstVersion = moov[elst[1].Offset + 8];
                                // entry_count 之后就是第一条编辑(见 ISO 14496-12: version/flags(4)
                                // + entry_count(4) + entries)。第一条 media_time 为 -1 表示**空编辑**
                                // (对位垫片): 它的 segment_duration 绝不能被"补真实时长"逻辑放大,
                                // 否则整条轨被宣告成静默编辑期("有画面没声音", 见 BuildTrak 的说明)。
                                // entry 大小: ver 0 是 segDur(u32)+mediaTime(u32 各 4B), ver 1 是各 8B。
                                var firstEntry = elst[1].Offset + 16;
                                var entrySize = ElstVersion == 0 ? 8 : 16;
                                var entryCount = (int)ReadU32(moov, elst[1].Offset + 12);
                                var mtOff = firstEntry + (ElstVersion == 0 ? 4 : 8);
                                var mediaTime = ElstVersion == 0
                                    ? (long)(int)ReadU32(moov, mtOff)
                                    : (long)ReadU64(moov, mtOff);
                                ElstFirstEntryIsEmpty = mediaTime < 0;
                                // 真正要补的是**主编辑**(media_time >= 0 的那条), 可能不是第一条:
                                //   视频轨的 elst 是"空编辑(46ms 对位垫片) + 主编辑"两条,
                                //   主编辑在第二条。B 站自己的单流文件里, 它的 media_time
                                //   指向**该轨末尾**(如 225366), 而不是 0。
                                for (var i = 0; i < entryCount; i++)
                                {
                                    var ent = firstEntry + i * entrySize;
                                    var entMtOff = ent + (ElstVersion == 0 ? 4 : 8);
                                    var entMediaTime = ElstVersion == 0
                                        ? (long)(int)ReadU32(moov, entMtOff)
                                        : (long)ReadU64(moov, entMtOff);
                                    if (entMediaTime < 0) continue;
                                    ElstSegDurOffset = ent - off;              // 主编辑的 segment_duration
                                    ElstMediaTimeOffset = entMtOff - off;      // 主编辑的 media_time
                                    ElstMainMediaTime = entMediaTime;
                                    break;
                                }
                            }
                            break;
                        }

                    case "mvex":
                        {
                            // trex: 轨道缺省样本时长/大小(缺省链的最后一级, 见 TrexDefaults 的说明)
                            foreach (var (tt, to, ts, th) in Children(moov, off + hdr, off + size))
                            {
                                if (tt != "trex") continue;
                                // trex 是 FullBox: version/flags(4) + track_ID(4)
                                //   + default_sample_description_index(4) + default_sample_duration(4)
                                //   + default_sample_size(4)
                                var tid = (int)ReadU32(moov, to + 12);
                                var trexDur = (long)ReadU32(moov, to + 20);
                                var trexSize = (long)ReadU32(moov, to + 24);
                                TrexDefaults[tid] = (trexDur, trexSize);
                                if (TrexOnly == (0, 0)) TrexOnly = (trexDur, trexSize);
                            }
                            break;
                        }

                    case "udta":
                        if (Udta.Length == 0) Udta = Slice(moov, off, size);
                        break;
                }
            }
            if (Mvhd.Length == 0) { error = "缺 mvhd"; return false; }
            return true;
        }

        /// <summary>把一(单 traf、单 trun 的)分片展开成样本列表</summary>
        private static Frag? ParseFragment(SourceTrack t, byte[] moof, long moofStart,
            Box mdat, out string error)
        {
            error = "";
            var frag = new Frag { Track = t };

            long defDur = 0, defSize = 0;
            // 缺省的样本标志: 同步位(non'sync, 0x00010000)默认置上 ⇒ 非同步。
            //   B 站的 tfhd 里没有 default_sample_flags(flags=0x020000 只有
            //   default-base-is-moof), 若这里留 0 ⇒ 每个样本都被当成同步样本,
            //   stss 会把几乎所有样本都列进去 ⇒ 同步表失去意义, 跳转精度也受影响。
            var defFlags = 0x0001_0000;
            long tfdt = -1, dataOffset = 0;
            var sampleCount = 0;
            var firstSampleFlags = -1;
            var haveDur = false; var haveSize = false; var haveFlags = false; var haveCts = false;
            long[] durs = Array.Empty<long>(), sizes = Array.Empty<long>(), ctss = Array.Empty<long>();
            int[] flags = Array.Empty<int>();
            var trunVersion = 0;
            var trafSeen = 0;

            foreach (var (type, off, size, hdr) in ChildrenOf(moof))
            {
                if (type != "traf") continue;
                trafSeen++;
                foreach (var (t2, off2, size2, _) in Children(moof, off + hdr, off + size))
                {
                    switch (t2)
                    {
                        case "tfhd":
                            {
                                var fl = (int)ReadU24(moof, off2 + 9);
                                var p = off2 + 12;
                                var tid = (int)ReadU32(moof, p); p += 4;
                                if (t.SrcTrackId == 0) t.SrcTrackId = tid;
                                else if (tid != t.SrcTrackId) { error = $"tfhd.track_id 前后不一致({tid} != {t.SrcTrackId})"; return null; }
                                if ((fl & 0x1) != 0) p += 8;                 // base_data_offset
                                if ((fl & 0x2) != 0) p += 4;                 // sample_description_index
                                if ((fl & 0x8) != 0) { defDur = ReadU32(moof, p); p += 4; }
                                if ((fl & 0x10) != 0) { defSize = ReadU32(moof, p); p += 4; }
                                if ((fl & 0x20) != 0) { defFlags = (int)ReadU32(moof, p); p += 4; }
                                break;
                            }
                        case "tfdt":
                            {
                                var ver = moof[off2 + 8];
                                tfdt = ver == 0 ? ReadU32(moof, off2 + 12) : (long)ReadU64(moof, off2 + 12);
                                break;
                            }
                        case "trun":
                            {
                                trunVersion = moof[off2 + 8];
                                var fl = (int)ReadU24(moof, off2 + 9);
                                sampleCount = (int)ReadU32(moof, off2 + 12);
                                var p = off2 + 16;
                                if ((fl & 0x1) != 0) { dataOffset = (int)ReadU32(moof, p); p += 4; }
                                if ((fl & 0x4) != 0) { firstSampleFlags = (int)ReadU32(moof, p); p += 4; }

                                haveDur = (fl & 0x100) != 0;
                                haveSize = (fl & 0x200) != 0;
                                haveFlags = (fl & 0x400) != 0;
                                haveCts = (fl & 0x800) != 0;

                                var need = sampleCount * (
                                    (haveDur ? 4 : 0) + (haveSize ? 4 : 0) +
                                    (haveFlags ? 4 : 0) + (haveCts ? 4 : 0));
                                if (p + need > off2 + size2) { error = "trun 样本表越界"; return null; }

                                if (haveDur) durs = new long[sampleCount];
                                if (haveSize) sizes = new long[sampleCount];
                                if (haveFlags) flags = new int[sampleCount];
                                if (haveCts) ctss = new long[sampleCount];

                                for (var i = 0; i < sampleCount; i++)
                                {
                                    if (haveDur) { durs[i] = ReadU32(moof, p); p += 4; }
                                    if (haveSize) { sizes[i] = ReadU32(moof, p); p += 4; }
                                    if (haveFlags) { flags[i] = (int)ReadU32(moof, p); p += 4; }
                                    if (haveCts)
                                    {
                                        // trun version 1 时 composition offset 是有符号的
                                        ctss[i] = trunVersion == 1 ? (int)ReadU32(moof, p) : ReadU32(moof, p);
                                        p += 4;
                                    }
                                }
                                break;
                            }
                    }
                }
            }

            if (trafSeen != 1) { error = $"一个 moof 里有 {trafSeen} 个 traf, 不认识"; return null; }
            if (tfdt < 0) { error = "缺 tfdt"; return null; }
            if (sampleCount <= 0) { error = "缺 trun 或样本数为 0"; return null; }

            // trex 兜底(缺省链的最后一级): tfhd 没带 default_sample_duration 时,
            //   用 moov 里 mvex/trex 声明的那个。B 站的音频流只有这一级 ——
            //   trun 不带 sample_duration、tfhd 也不带, 少了它每个样本时长都是 0,
            //   合流会以"音频流: 样本时长为 0"失败, 下载只好退到 360P 的 durl 单流。
            if (defDur == 0 || defSize == 0)
            {
                var trex = t.LookupTrexDefault(t.SrcTrackId);
                if (defDur == 0) defDur = trex.Duration;
                if (defSize == 0) defSize = trex.Size;
            }

            // 样本数据起点: tfhd 没给 base_data_offset 时基准就是 moof 起点(本片源带 default-base-is-moof)
            frag.SrcDataStart = moofStart + dataOffset;
            frag.Seconds = tfdt / (double)t.MdhdTimescale;

            long cursor = frag.SrcDataStart;
            long total = 0;
            for (var i = 0; i < sampleCount; i++)
            {
                var s = new Sample
                {
                    Size = (int)(haveSize ? sizes[i] : defSize),
                    Duration = haveDur ? durs[i] : defDur,
                    // 单个样本的标志优先; 否则第 1 个样本用 first_sample_flags, 其余用 tfhd 缺省
                    Flags = haveFlags ? flags[i]
                        : (i == 0 && firstSampleFlags >= 0 ? firstSampleFlags : defFlags),
                    CtsOffset = haveCts ? (int)ctss[i] : 0
                };
                if (s.Size <= 0) { error = "样本大小为 0"; return null; }
                if (s.Duration <= 0) { error = "样本时长为 0"; return null; }
                frag.Samples.Add(s);
                cursor += s.Size;
                total += s.Size;
            }
            frag.TotalSize = total;

            if (frag.SrcDataStart + total > mdat.Offset + mdat.Size)
            {
                error = "样本数据超出 mdat";
                return null;
            }
            return frag;
        }
    }

    // ------------------------------------------------------------------ 组 moov

    /// <summary>
    /// 组新的 moov: 两条 trak(视频 1 / 音频 2) + 补好的 mvhd/udta。
    /// 每条 trak 都是**原样搬过来**再替换掉 stbl、打几个补丁 —— 这样 hdlr/stsd/编解码参数
    /// 全部保持 B 站原样, 只把我们能算准的表换成新的。
    /// </summary>
    private static byte[] BuildMoov(SourceTrack v, SourceTrack a, long mdatStart, bool useCo64)
    {
        var vDurMovie = ToMovieScale(v, v.MediaDuration);
        var aDurMovie = ToMovieScale(a, a.MediaDuration);

        var mvhd = (byte[])v.Mvhd.Clone();
        var maxDur = Math.Max(vDurMovie, aDurMovie);
        if (v.MvhdVersion == 0) WriteU32(mvhd, v.MvhdDurationOffset, (uint)maxDur);
        else WriteU64(mvhd, v.MvhdDurationOffset, (ulong)maxDur);

        var vtrak = BuildTrak(v, v.MediaDuration, vDurMovie, trackId: 1, mdatStart, useCo64, isVideo: true);
        var atrak = BuildTrak(a, a.MediaDuration, aDurMovie, trackId: 2, mdatStart, useCo64, isVideo: false);

        return MakeBox("moov", Concat(mvhd, vtrak, atrak, v.Udta));
    }

    private static byte[] BuildAudioMoov(SourceTrack a, long mdatStart, bool useCo64, byte[]? tagsUdta)
    {
        var aDurMovie = ToMovieScale(a, a.MediaDuration);
        var mvhd = (byte[])a.Mvhd.Clone();
        if (a.MvhdVersion == 0) WriteU32(mvhd, a.MvhdDurationOffset, (uint)aDurMovie);
        else WriteU64(mvhd, a.MvhdDurationOffset, (ulong)aDurMovie);

        // 输出只有一条音轨: track_id 用 1; isVideo=false 保证不因为 id=1 误写 stss。
        var atrak = BuildTrak(a, a.MediaDuration, aDurMovie, trackId: 1, mdatStart, useCo64, isVideo: false);
        return MakeBox("moov", tagsUdta is { Length: > 0 }
            ? Concat(mvhd, atrak, tagsUdta)
            : Concat(mvhd, atrak));
    }

    private static long ToMovieScale(SourceTrack t, long mediaDuration) =>
        t.MdhdTimescale <= 0 ? mediaDuration
            : (long)Math.Round(mediaDuration / (double)t.MdhdTimescale * t.MvhdTimescale);

    private static byte[] BuildTrak(SourceTrack t, long mediaDuration, long movieDuration,
        int trackId, long mdatStart, bool useCo64, bool isVideo)
    {
        var stbl = BuildStbl(t, mdatStart, useCo64, isVideo);

        var (stblOff, stblSize) = FindStblInTrak(t);
        var trak = new byte[t.Trak.Length - stblSize + stbl.Length];
        Buffer.BlockCopy(t.Trak, 0, trak, 0, stblOff);
        Buffer.BlockCopy(stbl, 0, trak, stblOff, stbl.Length);
        Buffer.BlockCopy(t.Trak, stblOff + stblSize, trak, stblOff + stbl.Length,
            t.Trak.Length - stblOff - stblSize);

        // 长度字段: trak / mdia / minf 都要跟着新 stbl 改(它们的起点都在 stbl 之前, 偏移没变)
        WriteU32(trak, 0, (uint)trak.Length);
        if (t.MdiaSizeOffset >= 0) WriteU32(trak, t.MdiaSizeOffset, (uint)(trak.Length - t.MdiaSizeOffset));
        if (t.MinfSizeOffset >= 0) WriteU32(trak, t.MinfSizeOffset, (uint)(trak.Length - t.MinfSizeOffset));

        // track_id: 视频 1 / 音频 2(源文件里两边都是 1)
        if (t.TkhdIdOffset >= 0) WriteU32(trak, t.TkhdIdOffset, (uint)trackId);
        if (t.TkhdDurationOffset >= 0)
        {
            if (t.TkhdVersion == 0) WriteU32(trak, t.TkhdDurationOffset, (uint)movieDuration);
            else WriteU64(trak, t.TkhdDurationOffset, (ulong)movieDuration);
        }
        if (t.MdhdDurationOffset >= 0)
        {
            if (t.MdhdVersion == 0) WriteU32(trak, t.MdhdDurationOffset, (uint)mediaDuration);
            else WriteU64(trak, t.MdhdDurationOffset, (ulong)mediaDuration);
        }
        // elst.segment_duration: 源文件里是占位的 0, 补成真实时长(与 B 站自己的单流文件一致)。
        // **media_time 绝不动**: 那是 B 站有意的 0.1 秒音画对位(视频首个样本 cts 偏移正好 1600)。
        //
        // 只补 media_time >= 0 的那条("整条视频没声音"的根因):
        //   B 站 DASH 的音频 init 段里 elst 有两条编辑, 第一条是 media_time = -1 的
        //   空编辑(empty edit, 对位垫片), 官方单流文件里它只有 ~11ms, 对播放无感。
        //   若把第一条的 segment_duration 补成全片时长, 就等于宣告
        //   "音频前 23.9 秒全是静默编辑期" —— 解复用器照办, 全片直到结尾都不出声。
        //   正确做法与官方单流一致: media_time = -1 的空编辑保持原样, 只补 media_time >= 0
        //   的主编辑段。找到哪条主编辑需要记录它的偏移, 见 ParseMoov 里 ElstMediaTimeNeg 标记。
        if (t.ElstSegDurOffset >= 0 && movieDuration > 0)
        {
            if (t.ElstVersion == 0) WriteU32(trak, t.ElstSegDurOffset, (uint)movieDuration);
            else WriteU64(trak, t.ElstSegDurOffset, (ulong)movieDuration);
        }
        // 主编辑的 media_time 也要补: 该轨前面有空编辑(media_time = -1, 视频轨用它
        //   做 46ms 音画对位)时, 主编辑的 media_time 要指向该轨末尾
        //   (B 站自己的单流文件就是 225366 这种值, 不是 0)。
        //   少了这一步, 解复用器会把这条编辑当成"从媒体 0 处裁一段" ⇒ 视频轨只读得到
        //   开头几个包, 画面直接没了 —— 而音频轨没有空编辑,
        //   它的 media_time 保持 0 才是对的, 所以条件里必须带上"有前置空编辑"。
        if (t.ElstMediaTimeOffset >= 0 && t.ElstFirstEntryIsEmpty
            && t.ElstMainMediaTime == 0 && movieDuration > 0)
        {
            if (t.ElstVersion == 0) WriteU32(trak, t.ElstMediaTimeOffset, (uint)movieDuration);
            else WriteU64(trak, t.ElstMediaTimeOffset, (ulong)movieDuration);
        }
        return trak;
    }

    private static (int Offset, int Size) FindStblInTrak(SourceTrack t)
    {
        var trak = t.Trak;
        foreach (var (type, off, size, hdr) in ChildrenOf(trak))
        {
            if (type != "mdia") continue;
            foreach (var (t2, off2, size2, hdr2) in Children(trak, off + hdr, off + size))
            {
                if (t2 != "minf") continue;
                foreach (var (t3, off3, size3, _) in Children(trak, off2 + hdr2, off2 + size2))
                {
                    if (t3 == "stbl") return (off3, size3);
                }
            }
        }
        throw new InvalidOperationException("trak 里找不到 stbl");
    }

    /// <summary>新 stbl: stsd(原样) + stts + [ctts] + [stss] + stsc + stsz + stco(或 co64)</summary>
    private static byte[] BuildStbl(SourceTrack t, long mdatStart, bool useCo64, bool isVideo)
    {
        var sampleCount = 0;
        foreach (var f in t.Frags) sampleCount += f.Samples.Count;

        var stts = new List<(uint Count, uint Delta)>();
        var ctts = new List<(uint Count, int Offset)>();
        var needCtts = false;
        var stss = new List<uint>();
        var sizes = new uint[sampleCount];
        var chunkOffsets = new List<long>();
        var stsc = new List<(uint FirstChunk, uint SamplesPerChunk)>();

        var idx = 0;
        uint chunkNo = 0;
        foreach (var f in t.Frags)
        {
            chunkNo++;
            if (stsc.Count == 0 || stsc[^1].SamplesPerChunk != (uint)f.Samples.Count)
                stsc.Add((chunkNo, (uint)f.Samples.Count));

            chunkOffsets.Add(f.OutOffset);

            foreach (var s in f.Samples)
            {
                sizes[idx] = (uint)s.Size;

                if (stts.Count > 0 && stts[^1].Delta == s.Duration)
                    stts[^1] = (stts[^1].Count + 1, stts[^1].Delta);
                else
                    stts.Add((1, (uint)s.Duration));

                // ctts 只要出现过非零偏移就要整表写出(否则各样本时间对不上)
                if (s.CtsOffset != 0) needCtts = true;
                if (needCtts)
                {
                    if (ctts.Count > 0 && ctts[^1].Offset == s.CtsOffset)
                        ctts[^1] = (ctts[^1].Count + 1, ctts[^1].Offset);
                    else
                        ctts.Add((1, s.CtsOffset));
                }

                // 同步样本表: 视频靠它才能精确跳到关键帧; 音频全是同步样本, 不写 stss
                // (判据用 isVideo 而不是 track_id: 单轨音频输出时 track_id 也是 1)
                if (isVideo && s.IsSync) stss.Add((uint)(idx + 1));

                idx++;
            }
        }

        var parts = new List<byte[]> { t.Stsd };

        var p = new byte[4 + stts.Count * 8];
        WriteU32(p, 0, (uint)stts.Count);
        for (var i = 0; i < stts.Count; i++)
        {
            WriteU32(p, 4 + i * 8, stts[i].Count);
            WriteU32(p, 8 + i * 8, stts[i].Delta);
        }
        parts.Add(MakeFullBox("stts", 0, p));

        if (needCtts && ctts.Count > 0)
        {
            var ver = 0;   // 有负偏移时才用 version 1(有符号); 本片源全非负
            foreach (var c in ctts) if (c.Offset < 0) ver = 1;
            var cb = new byte[4 + ctts.Count * 8];
            WriteU32(cb, 0, (uint)ctts.Count);
            for (var i = 0; i < ctts.Count; i++)
            {
                WriteU32(cb, 4 + i * 8, ctts[i].Count);
                WriteU32(cb, 8 + i * 8, (uint)ctts[i].Offset);
            }
            parts.Add(MakeFullBox("ctts", (byte)ver, cb));
        }

        if (isVideo && stss.Count > 0)
        {
            var sb = new byte[4 + stss.Count * 4];
            WriteU32(sb, 0, (uint)stss.Count);
            for (var i = 0; i < stss.Count; i++) WriteU32(sb, 4 + i * 4, stss[i]);
            parts.Add(MakeFullBox("stss", 0, sb));
        }

        // stsc 的条目是 12 字节: first_chunk + samples_per_chunk +
        //   sample_description_index(ISO/IEC 14496-12 的 SampleToChunkBox 就是三个字段;
        //   B 站自己的单流文件与 ffmpeg 产出的文件也都是 12 字节 —— 写成 8 字节会让
        //   解复用器整张表错位)。
        var sc = new byte[4 + stsc.Count * 12];
        WriteU32(sc, 0, (uint)stsc.Count);
        for (var i = 0; i < stsc.Count; i++)
        {
            WriteU32(sc, 4 + i * 12, stsc[i].FirstChunk);
            WriteU32(sc, 8 + i * 12, stsc[i].SamplesPerChunk);
            WriteU32(sc, 12 + i * 12, 1);          // sample_description_index
        }
        parts.Add(MakeFullBox("stsc", 0, sc));

        var sz = new byte[8 + sampleCount * 4];
        WriteU32(sz, 0, 0);                        // sample_size = 0: 大小逐个列在后面
        WriteU32(sz, 4, (uint)sampleCount);
        for (var i = 0; i < sampleCount; i++) WriteU32(sz, 8 + i * 4, sizes[i]);
        parts.Add(MakeFullBox("stsz", 0, sz));

        var co = useCo64
            ? new byte[4 + chunkOffsets.Count * 8]
            : new byte[4 + chunkOffsets.Count * 4];
        WriteU32(co, 0, (uint)chunkOffsets.Count);
        for (var i = 0; i < chunkOffsets.Count; i++)
        {
            if (useCo64) WriteU64(co, 4 + i * 8, (ulong)(mdatStart + chunkOffsets[i]));
            else WriteU32(co, 4 + i * 4, (uint)(mdatStart + chunkOffsets[i]));
        }
        parts.Add(MakeFullBox(useCo64 ? "co64" : "stco", 0, co));

        return MakeBox("stbl", Concat(parts.ToArray()));
    }

    // ------------------------------------------------------------------ box 基础操作

    private sealed class Box
    {
        public string Type = "";
        public long Offset;
        public long Size;
        public int Header;
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufSize, false);

    private static List<Box> TopLevelBoxes(FileStream fs)
    {
        var list = new List<Box>();
        var len = fs.Length;
        var hdr = new byte[16];
        long pos = 0;
        while (pos + 8 <= len)
        {
            fs.Position = pos;
            if (!ReadExactly(fs, hdr, 0, 8)) break;
            long size = ReadU32(hdr, 0);
            var type = Encoding.ASCII.GetString(hdr, 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (!ReadExactly(fs, hdr, 8, 8)) break;
                size = (long)ReadU64(hdr, 8);
                header = 16;
            }
            else if (size == 0)
            {
                size = len - pos;
            }
            if (size < header || pos + size > len) break;
            list.Add(new Box { Type = type, Offset = pos, Size = size, Header = header });
            pos += size;
        }
        return list;
    }

    private static byte[] ReadBox(FileStream fs, long offset, long size)
    {
        var buf = new byte[size];
        fs.Position = offset;
        if (!ReadExactly(fs, buf, 0, buf.Length)) throw new EndOfStreamException("读取 box 失败");
        return buf;
    }

    private static bool ReadExactly(FileStream fs, byte[] buf, int offset, int count)
    {
        var got = 0;
        while (got < count)
        {
            var n = fs.Read(buf, offset + got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    private static void CopyBytes(FileStream src, long srcOffset, FileStream dst, long count)
    {
        src.Position = srcOffset;
        var buf = new byte[CopyBufSize];
        var left = count;
        while (left > 0)
        {
            var want = (int)Math.Min(buf.Length, left);
            var n = src.Read(buf, 0, want);
            if (n <= 0) throw new EndOfStreamException("拷贝样本数据时提前结束");
            dst.Write(buf, 0, n);
            left -= n;
        }
    }

    /// <summary>
    /// 一个 box 的直接子 box。
    /// **必须跳过它自己的头**: `Children` 是"从 start 开始逐个同级 box", 直接传 0 会把 box
    /// 自己当成第一个子 box(Python 原型与 C# 版各踩过一次, 表现是"结构不认识")。
    /// </summary>
    private static IEnumerable<(string Type, int Offset, int Size, int Header)> ChildrenOf(byte[] box)
    {
        var header = ReadU32(box, 0) == 1 ? 16 : 8;
        return Children(box, header, box.Length);
    }

    private static IEnumerable<(string Type, int Offset, int Size, int Header)> Children(
        byte[] buf, int start, int end)
    {
        var i = start;
        while (i + 8 <= end && i + 8 <= buf.Length)
        {
            long size = ReadU32(buf, i);
            var type = Encoding.ASCII.GetString(buf, i + 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (i + 16 > end) break;
                size = (long)ReadU64(buf, i + 8);
                header = 16;
            }
            else if (size == 0)
            {
                size = end - i;
            }
            if (size < header || i + size > end) break;
            yield return (type, i, (int)size, header);
            i += (int)size;
        }
    }

    /// <summary>
    /// 按 "a/b/c" 逐级下钻, 返回路径上每个 box 的 (下标, 长度, 头长)。
    /// 只用于**内存里**的 box 数组, 所以下标用 int。
    /// </summary>
    private static List<(int Offset, int Size, int Header)> FindPath(
        byte[] buf, int start, int end, params string[] names)
    {
        var none = new List<(int Offset, int Size, int Header)>();
        var result = new List<(int Offset, int Size, int Header)>();

        (int Offset, int Size, int Header)? first = null;
        foreach (var (type, off, size, hdr) in Children(buf, start, end))
        {
            if (type != names[0]) continue;
            first = (off, size, hdr);
            break;
        }
        if (first == null) return none;
        result.Add(first.Value);

        for (var level = 1; level < names.Length; level++)
        {
            var prev = result[^1];
            (int Offset, int Size, int Header)? found = null;
            foreach (var (type, off, size, hdr) in
                     Children(buf, prev.Offset + prev.Header, prev.Offset + prev.Size))
            {
                if (type != names[level]) continue;
                found = (off, size, hdr);
                break;
            }
            if (found == null) return none;
            result.Add(found.Value);
        }
        return result;
    }

    private static byte[] MakeBox(string type, byte[] payload)
    {
        var buf = new byte[payload.Length + 8];
        WriteU32(buf, 0, (uint)buf.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        Buffer.BlockCopy(payload, 0, buf, 8, payload.Length);
        return buf;
    }

    private static byte[] MakeFullBox(string type, byte version, byte[] payload)
    {
        var buf = new byte[payload.Length + 12];
        WriteU32(buf, 0, (uint)buf.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        buf[8] = version;
        // flags = 0
        Buffer.BlockCopy(payload, 0, buf, 12, payload.Length);
        return buf;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var buf = new byte[total];
        var at = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, at, p.Length);
            at += p.Length;
        }
        return buf;
    }

    private static byte[] Slice(byte[] src, int offset, int size)
    {
        var buf = new byte[size];
        Buffer.BlockCopy(src, offset, buf, 0, size);
        return buf;
    }

    private static uint ReadU32(byte[] b, int i) =>
        (uint)((b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3]);

    private static uint ReadU24(byte[] b, int i) =>
        (uint)((b[i] << 16) | (b[i + 1] << 8) | b[i + 2]);

    private static ulong ReadU64(byte[] b, int i) =>
        ((ulong)ReadU32(b, i) << 32) | ReadU32(b, i + 4);

    private static void WriteU32(byte[] b, int i, uint v)
    {
        b[i] = (byte)(v >> 24);
        b[i + 1] = (byte)(v >> 16);
        b[i + 2] = (byte)(v >> 8);
        b[i + 3] = (byte)v;
    }

    private static void WriteU64(byte[] b, int i, ulong v)
    {
        WriteU32(b, i, (uint)(v >> 32));
        WriteU32(b, i + 4, (uint)v);
    }
}
