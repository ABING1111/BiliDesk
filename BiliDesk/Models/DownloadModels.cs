using System;
using System.Collections.Generic;
using BiliDesk.Helpers;

namespace BiliDesk.Models;

/// <summary>下载产物的保存格式。</summary>
public enum DownloadOutput
{
    /// <summary>音视频合流成一个 MP4(默认; 依赖 <see cref="Helpers.DashRemuxer"/>)</summary>
    MuxedMp4 = 0,

    /// <summary>视频/音频各存一个 .m4s, 不封装(片源结构不认识时的兜底, 也能保留原始轨道)</summary>
    Separate = 1,

    /// <summary>只下载 DASH 音轨并封装成标准 .m4a(嵌入标题/UP 主/封面等标签), 不下载视频流</summary>
    AudioOnly = 2,

    /// <summary>只保存视频封面原图(不请求/下载音视频流; 同一稿件多选分 P 也只存一张)</summary>
    CoverOnly = 3,
}

/// <summary>一档**视频轨道**(同一清晰度下不同编码是不同轨道)。</summary>
public sealed class DownloadVideoTrack
{
    public int Qn { get; init; }
    public string Label { get; init; } = "";

    /// <summary>接口原始 codecs 串(avc1.640032 / hev1.2.4.L150 / av01.0.08M.08)</summary>
    public string Codecs { get; init; } = "";

    /// <summary>给用户看的编码短名(HEVC / AVC / AV1)</summary>
    public string CodecLabel { get; init; } = "";

    public long Bandwidth { get; init; }
    public long EstimatedBytes { get; init; }
    public long EstimatedVideoBytes { get; init; }
    public long EstimatedAudioBytes { get; init; }
    public List<string> Urls { get; init; } = new();

    public string SizeText => EstimatedBytes > 0 ? "约 " + ByteSize.Format(EstimatedBytes) : "大小未知";
}

/// <summary>一档**音轨**。档位沿用 <see cref="AudioTier"/>, 与播放器音质按钮同一套 id。</summary>
public sealed class DownloadAudioOption
{
    public AudioTier Tier { get; init; }
    public string Label { get; init; } = "";
    public long Bandwidth { get; init; }

    /// <summary>按码率与时长估算的字节数(仅音频下载的进度分母; 0 = 无法估算)</summary>
    public long EstimatedBytes { get; init; }

    public List<string> Urls { get; init; } = new();

    public string DisplayText => string.IsNullOrWhiteSpace(Label)
        ? AudioPreference.ShortLabelOf(Tier)
        : Label;
}

/// <summary>下载窗里可选的一集/一个分 P。</summary>
public sealed class DownloadEpisode
{
    public int Index { get; init; }
    public long Cid { get; init; }

    /// <summary>分 P 名或剧集标题(界面原样显示)</summary>
    public string Title { get; init; } = "";
    public long DurationMs { get; init; }

    /// <summary>界面上的行文案("第 3 P · 标题" / "第 3 集 · 标题")</summary>
    public string DisplayText => string.IsNullOrWhiteSpace(Title)
        ? $"第 {Index} 集"
        : $"第 {Index} 集 · {Title}";

    public bool IsValid => Cid > 0 && Index > 0;
}

/// <summary>
/// 一个可下载的清晰度档位(下载选择窗里的一行)。
///
/// 与播放用的 <see cref="QualityPreference"/> 分开:
/// 那边是"开始播放前可预选的档位表"(固定几档, 不含 8K/杜比视界/HDR);
/// 这里是接口这次真实返回了什么, 所以可能包含 127(8K)/126(杜比视界)/125(HDR),
/// 也可能一个都没有(只能回退 durl 单流)。菜单只列真实存在的档, 不列"点了必然降级"的假项。
/// </summary>
public sealed class DownloadQualityOption
{
    /// <summary>B 站清晰度 id(127/126/125/120/116/112/80/74/64/32/16…)</summary>
    public int Qn { get; init; }

    /// <summary>给用户看的档位名(见 <see cref="Services.ApiClient.QnToLabel"/>)</summary>
    public string Label { get; init; } = "";

    /// <summary>这一档实际选中的编码(HEVC / AVC / AV1 / 单流)。同档优先 HEVC: 体积约为 AVC 的一半。</summary>
    public string CodecLabel { get; init; } = "";

    /// <summary>视频流码率(bps), 用于估算体积与展示</summary>
    public long Bandwidth { get; init; }

    /// <summary>按码率估算的下载体积(字节)。0 = 无法估算(durl 单流没有码率字段)</summary>
    public long EstimatedBytes { get; init; }

    /// <summary>估算的视频流字节数(用于下载进度折算)</summary>
    public long EstimatedVideoBytes { get; init; }

    /// <summary>估算的音频流字节数(用于下载进度折算)</summary>
    public long EstimatedAudioBytes { get; init; }

    /// <summary>预计大小的可读文本; 估算不出来时显示"大小未知"</summary>
    public string SizeText => EstimatedBytes > 0 ? "约 " + ByteSize.Format(EstimatedBytes) : "大小未知";

    /// <summary>
    /// 这一档的候选下载地址(已选中的线路排第一, 其余是备用线路)。
    /// 下载时按顺序重试 —— 单条 CDN 偶发 403/超时时不至于整个任务失败。
    /// </summary>
    public List<string> VideoUrls { get; init; } = new();
}

/// <summary>
/// 一次"读取下载选项"的结果: 可选的清晰度 + 音轨 + 时长。
///
/// 音轨只有一份(不随清晰度变化): 下载走 DASH 双流合流, 音轨取当前账号能拿到的最高档,
/// 与播放器里"音质"按钮的选择无关 —— 下载是"拿走一份成品", 不该因为当时播放用 64K
/// 就只下 64K 的声音。
/// </summary>
public sealed class DownloadOptions
{
    public string Bvid { get; init; } = "";
    public long Cid { get; init; }
    public string Title { get; init; } = "";

    /// <summary>接口给的时长(毫秒), 用于体积估算与展示</summary>
    public long DurationMs { get; init; }

    /// <summary>可选清晰度(按 qn 聚合的默认视图, 每档取编码优先级最高的一条), 从高到低</summary>
    public List<DownloadQualityOption> Qualities { get; init; } = new();

    /// <summary>
    /// 全部视频轨道: 同一 qn 的 HEVC/AVC/AV1 各占一项。下载窗的"编码"下拉从这里取。
    /// </summary>
    public List<DownloadVideoTrack> VideoTracks { get; init; } = new();

    /// <summary>全部可用音轨, 按档位从高到低。空 = 只能走 durl 单流。</summary>
    public List<DownloadAudioOption> Audios { get; init; } = new();

    /// <summary>音轨候选地址(已选线路排第一)。保留给"自动最高音质"这条老路径。</summary>
    public List<string> AudioUrls { get; init; } = new();

    /// <summary>音轨档位的短文案(如 "192K" / "无损")</summary>
    public string AudioLabel { get; init; } = "";

    /// <summary>
    /// true = 没有可用的 DASH 双流, 只能下载 durl 单流(音视频已合并的 MP4, 上限 720P)。
    /// 这时 <see cref="MuxedUrls"/> 有值, 且 <see cref="Qualities"/> 只有一项。
    /// </summary>
    public bool UseMuxed { get; init; }

    /// <summary>durl 单流的候选地址(已选线路排第一)</summary>
    public List<string> MuxedUrls { get; init; } = new();

    /// <summary>
    /// true = 这个 cid 只能拿到试看片段(接口返回的时长明显短于剧集时长)。
    /// 下载窗据此提示"仅能下载试看片段", 不阻止用户下载。
    /// </summary>
    public bool IsPreview { get; init; }
}

/// <summary>
/// 交给 <see cref="Helpers.VideoDownloader"/> 的一次下载任务。
/// 由下载选择窗在用户点「开始下载」时组装, 调用方不需要再碰接口。
/// </summary>
public sealed class VideoDownloadRequest
{
    public string Bvid { get; init; } = "";
    public string Title { get; init; } = "";
    public long Cid { get; init; }
    public int Qn { get; init; }

    /// <summary>
    /// 这一档的显示名(如 "1080P 高码率 HEVC"), 用来拼文件名。
    /// 文件名里必须带清晰度: 否则同一视频下多个清晰度会写进同一个文件互相覆盖,
    /// 下完 4 档只留下最后一档(实测就是这样"四个清晰度都是最低档")。
    /// </summary>
    public string QualityLabel { get; init; } = "";

    /// <summary>
    /// 封面地址。下载成功后写进 downloads.json,
    /// 离线缓存页据此给这一条显示封面; 空串 = 没有封面, 界面显示占位图。
    /// </summary>
    public string Cover { get; init; } = "";

    /// <summary>视频流候选地址(第一项优先)</summary>
    public List<string> VideoUrls { get; init; } = new();

    /// <summary>音轨候选地址(第一项优先)</summary>
    public List<string> AudioUrls { get; init; } = new();

    public long DurationMs { get; init; }

    /// <summary>true = 走 durl 单流(不下载音轨、不合流)</summary>
    public bool UseMuxed { get; init; }

    public List<string> MuxedUrls { get; init; } = new();

    /// <summary>按码率估算的总字节数(下载进度条的分母; 0 = 未知)</summary>
    public long EstimatedBytes { get; init; }

    /// <summary>估算的视频流字节数(0 = 未知)。用于把两路下载折算成一条总进度。</summary>
    public long EstimatedVideoBytes { get; init; }

    /// <summary>估算的音频流字节数(0 = 未知)</summary>
    public long EstimatedAudioBytes { get; init; }

    /// <summary>完成后在资源管理器里定位到文件</summary>
    public bool OpenFolderWhenDone { get; init; }

    // ---------------------------------------------------------------- 增强字段

    /// <summary>这一条对应的分 P/剧集序号(1 起; 单 P 视频为 1)。文件名与记录用它区分多条。</summary>
    public int EpisodeIndex { get; init; } = 1;

    /// <summary>分 P/剧集标题(可能为空)。写进文件名与 downloads.json。</summary>
    public string PartTitle { get; init; } = "";

    /// <summary>保存格式: 合并 MP4 / 音视频分轨。</summary>
    public DownloadOutput Output { get; init; } = DownloadOutput.MuxedMp4;

    /// <summary>实际选中的音轨档位(用于记录与离线页展示)。</summary>
    public AudioTier AudioTier { get; init; } = AudioTier.Auto;

    /// <summary>实际选中的视频编码短名(HEVC / AVC / AV1 / 单流)。</summary>
    public string CodecLabel { get; init; } = "";

    /// <summary>是否随包保存弹幕 XML。</summary>
    public bool SaveDanmaku { get; init; } = true;

    /// <summary>是否随包保存字幕 SRT。</summary>
    public bool SaveSubtitles { get; init; } = true;

    /// <summary>是否随包额外保存同名封面图片(仅音频嵌入标签的封面不受此项控制)。</summary>
    public bool SaveCover { get; init; } = true;

    /// <summary>UP 主昵称(写入音频标签 ©ART; 未知时由下载窗/下载器补查)。</summary>
    public string OwnerName { get; init; } = "";

    /// <summary>稿件发布时间(Unix 秒, 用于 ©day 年份标签; 0 = 未知)。</summary>
    public long Pubdate { get; init; }

    /// <summary>任务标识(用于断点续传索引; 空 = 由下载器按内容生成)。</summary>
    public string TaskId { get; init; } = "";

    /// <summary>
    /// true = 这条任务的音视频地址还没解析(多选时非当前集), 由下载器按同一
    /// qn/编码/音质重新请求。空地址 + 非单流时也按此处理。
    /// </summary>
    public bool NeedsResolve { get; init; }
}

/// <summary>
/// 下载选择窗的**纯逻辑**部分(不碰 UI, 便于单测)。
/// </summary>
public static class DownloadSelection
{
    /// <summary>
    /// 选默认档: 优先"与当前播放清晰度完全一致"的那一档;
    /// 没有就取**不高于**它的最高档(降级比升级更符合预期);
    /// 连更低的都没有(例如当前是 360P 而接口只给了 1080P)才取最高档。
    /// 列表为空返回 null。
    /// </summary>
    public static DownloadQualityOption? PickDefault(
        IReadOnlyList<DownloadQualityOption>? options, int preferredQn)
    {
        if (options == null || options.Count == 0) return null;

        DownloadQualityOption? exact = null;
        DownloadQualityOption? below = null;
        DownloadQualityOption? highest = null;

        foreach (var o in options)
        {
            if (highest == null || o.Qn > highest.Qn) highest = o;
            if (o.Qn == preferredQn) exact = o;
            if (preferredQn > 0 && o.Qn <= preferredQn &&
                (below == null || o.Qn > below.Qn)) below = o;
        }

        return exact ?? below ?? highest;
    }

    /// <summary>
    /// 从全部轨道里挑默认视频轨道: 先按 qn 走 <see cref="PickDefault"/>, 再在该档内
    /// 取"编码优先级最高、码率最大"的一条(HEVC 体积约为 AVC 的一半)。
    /// </summary>
    public static DownloadVideoTrack? PickDefaultTrack(
        IReadOnlyList<DownloadVideoTrack>? tracks, int preferredQn)
    {
        if (tracks == null || tracks.Count == 0) return null;

        var qualities = new List<DownloadQualityOption>();
        foreach (var track in tracks)
        {
            if (qualities.Exists(q => q.Qn == track.Qn)) continue;
            qualities.Add(new DownloadQualityOption { Qn = track.Qn });
        }
        var qn = PickDefault(qualities, preferredQn)?.Qn;
        if (qn == null) return null;

        DownloadVideoTrack? best = null;
        foreach (var track in tracks)
        {
            if (track.Qn != qn) continue;
            if (best == null || Rank(track) > Rank(best)) best = track;
        }
        return best;

        static int Rank(DownloadVideoTrack track) =>
            CodecRank(track.Codecs) * 1000 + (int)Math.Min(int.MaxValue / 2000, track.Bandwidth / 1000);
    }

    /// <summary>
    /// 编码优先级: HEVC &gt; AV1 &gt; AVC(与取流侧一致)。未知编码排最后。
    /// </summary>
    public static int CodecRank(string? codecs)
    {
        if (string.IsNullOrEmpty(codecs)) return 0;
        if (codecs.StartsWith("hev", StringComparison.OrdinalIgnoreCase) ||
            codecs.StartsWith("hvc", StringComparison.OrdinalIgnoreCase)) return 3;
        if (codecs.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return 2;
        if (codecs.StartsWith("avc", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    /// <summary>
    /// 按用户选择的音质挑实际音轨: 精确命中优先, 否则按档位从高到低降级(宁低不缺);
    /// 选「自动」时直接取最高档。
    /// </summary>
    public static DownloadAudioOption? PickAudio(
        IReadOnlyList<DownloadAudioOption>? options, AudioTier preferred)
    {
        if (options == null || options.Count == 0) return null;
        var ordered = new List<DownloadAudioOption>(options);
        ordered.Sort((a, b) => AudioRank(b.Tier).CompareTo(AudioRank(a.Tier)));

        if (preferred == AudioTier.Auto) return ordered[0];
        foreach (var option in ordered)
            if (option.Tier == preferred) return option;
        return ordered[0];
    }

    /// <summary>音轨档位高度(数字越大音质越高), 只用于降级排序。</summary>
    public static int AudioRank(AudioTier tier) => tier switch
    {
        AudioTier.HiRes => 500,
        AudioTier.Dolby => 400,
        AudioTier.Aac192 => 300,
        AudioTier.Aac132 => 200,
        AudioTier.Aac64 => 100,
        _ => 0,
    };

    /// <summary>
    /// 拼文件名的质量标签("1080P HEVC" / "1080P+ AV1")。编码为空时不带编码。
    /// </summary>
    public static string BuildQualityLabel(string? quality, string? codec)
    {
        var label = (quality ?? "").Trim();
        var code = (codec ?? "").Trim();
        if (code.Length == 0) return label;
        return label.Length == 0 ? code : label + " " + code;
    }

    /// <summary>保存格式在下拉框里的显示文案(下载窗与设置页共用, 避免两处字符串漂移)。</summary>
    public static string LabelOfOutput(DownloadOutput output) => output switch
    {
        DownloadOutput.Separate => "音视频分轨",
        DownloadOutput.AudioOnly => "仅音频 (.m4a)",
        DownloadOutput.CoverOnly => "仅封面图片",
        _ => "合并 MP4",
    };

    /// <summary>下拉框显示文案 → 保存格式(未知文案回落默认合并 MP4)。</summary>
    public static DownloadOutput OutputOfLabel(string? label) => label switch
    {
        "音视频分轨" => DownloadOutput.Separate,
        "仅音频 (.m4a)" => DownloadOutput.AudioOnly,
        "仅封面图片" => DownloadOutput.CoverOnly,
        _ => DownloadOutput.MuxedMp4,
    };

    /// <summary>仅音频文件的文件名标签(如 192K / 无损, 或用户选的音质文案)。</summary>
    public static string BuildAudioLabel(AudioTier tier, string? audioOptionLabel)
    {
        if (!string.IsNullOrWhiteSpace(audioOptionLabel) && audioOptionLabel != "单流(无独立音轨)")
            return audioOptionLabel.Trim();
        return AudioPreference.ShortLabelOf(tier);
    }
}
