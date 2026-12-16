using System.Collections.Generic;

namespace BiliDesk.Services;

/// <summary>
/// 音频音轨 ID 的选择逻辑(纯函数, 便于单测)。2026-12-16 修「自动重选音轨把声音彻底关掉」。
///
/// ★ 背景(LibVLC 3.0.24 实测):
///   libvlc_audio_set_track 的参数是 **track ID**(libvlc_track_description_t 的 i_id),
///   不是 0 基下标。B 站 DASH 双流 / 普通 MP4 都是「一条视频 ES + 一条音频 ES」,
///   两个 ES 共用同一个编号池: 视频拿到 0、音频拿到 **1** ——
///   AudioTrackDescription 实测为 <c>[-1:Disable, 1:Track 1]</c>, AudioTrack = 1。
///   `SetAudioTrack(0)` 因为 0 不在 audio-es 的 choices 里恒返回 false;
///   `SetAudioTrack(-1)` 则合法且会真的禁用音轨。
///   ⇒ 原来「先 SetAudioTrack(-1), 再 SetAudioTrack(0) 选回来」的廉价自愈
///     第一步成功、第二步失败, 把音轨永久留在 -1(彻底无声), 直到重建 input 才恢复。
///
/// 本类只负责回答「该把哪条音轨 ID 选回去」, 不碰 LibVLC/WPF。
/// </summary>
public static class AudioTrackSelection
{
    /// <summary>libvlc 的「禁用音轨」哨兵值(也出现在 TrackDescription 的第一项里)。</summary>
    public const int DisableTrackId = -1;

    /// <summary>
    /// 从可选的音轨 ID 里挑一个可以真正 set 回去的真实音轨 ID。
    /// 规则: 优先 <paramref name="preferredId"/>(之前正在播的那条, 必须在列表里);
    /// 否则取第一条真实的(>= 0)音轨; 没有任何真实音轨时返回 -1。
    /// 负值(-1 Disable 等)永远不作为候选 —— 选它等于静音。
    /// </summary>
    /// <param name="availableIds">AudioTrackDescription 里的全部 id(通常含 -1)</param>
    /// <param name="preferredId">希望恢复的音轨 id; -1 = 没有偏好</param>
    public static int Pick(IEnumerable<int>? availableIds, int preferredId = DisableTrackId)
    {
        if (availableIds == null) return DisableTrackId;

        var firstReal = DisableTrackId;
        var preferredAvailable = false;
        foreach (var id in availableIds)
        {
            if (id < 0) continue;
            if (firstReal < 0) firstReal = id;
            if (id == preferredId) preferredAvailable = true;
        }

        return preferredAvailable ? preferredId : firstReal;
    }
}
