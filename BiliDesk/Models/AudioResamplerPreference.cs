using System.Collections.Generic;

namespace BiliDesk.Models;

/// <summary>
/// 音频重采样模块的选择(设置页「音频重采样」)。
///
/// ★★ 背景(2026-12-15, issue #171): 1.8.3 为了修 44.1k→48k 的"电流音"把全进程强制成了
///   speex。随后暴露出一串稳定性问题: speex 同时接管了 VLC 的时钟漂移补偿(每块改采样率
///   都要重算 sinc 表 → 蓝牙耳机一卡一卡), 它还是 VLC 音频滤镜链里唯一有状态的模块,
///   切倍速 / 快速 seek / 暂停恢复时重置不干净, 会被听成断音、抽搐、瞬态爆音。
///
///   2.0.0 起默认值改成了 Compat, 但**老用户的配置里仍落着 "Auto"** —— 设置是整份 JSON
///   落盘的, 旧版本保存过就会把 Auto 写回去, 改默认值对这批人完全没用。这就是
///   "默认已经兼容了, 还是有人报 speex 的音频问题"的原因。
///
///   ⇒ 现在把 Auto 从可选项里**移除**, 并把已落盘的 Auto 一律归一成 Compat(见
///   <see cref="AudioResamplerPreference.Normalize"/>) —— 老配置一次迁移到位。
///   只有用户**主动**选择「强制高质量 (Speex)」时才用它; 该选项保留给确实有电流音、
///   且愿意用稳定性换音质的用户, 文案里明确写出代价。
///
/// ★ 枚举值落盘为 JSON 字符串(全局 JsonStringEnumConverter), 改名即失效, 别随手改。
///   Auto 这个枚举成员**不能删**: 老配置里还写着 "Auto", 删了会反序列化失败。
/// </summary>
public enum AudioResamplerMode
{
    /// <summary>旧版默认「自动(按端点选 speex/any)」。已停用; 读盘时归一成 Compat, 仅为兼容旧配置保留。</summary>
    Auto = 0,

    /// <summary>强制 speex: 音质优先, 任何端点都做高质量重采样(蓝牙/变速/seek 可能不稳定, 需用户主动选择)。</summary>
    Speex = 1,

    /// <summary>兼容模式(默认): 不强制模块, 完全交给 libvlc(= 1.8.2 行为)。</summary>
    Compat = 2,
}

/// <summary>音频重采样档位的显示名与说明。</summary>
public static class AudioResamplerPreference
{
    /// <summary>下拉框里的顺序(默认项在最前)。Auto 已停用, 不再出现在可选项里。</summary>
    public static readonly AudioResamplerMode[] All =
    {
        AudioResamplerMode.Compat,
        AudioResamplerMode.Speex,
    };

    /// <summary>
    /// 落盘/读盘用的取值校验。
    /// ★ 2026-12-15: Auto(旧版默认, 会按端点强制 speex)与任何非法值一律归一成 Compat ——
    ///   这是给老用户的一次性迁移, 不能只是"原样保留合法选择"。
    /// </summary>
    public static AudioResamplerMode Normalize(AudioResamplerMode mode) =>
        All.Contains(mode) ? mode : AudioResamplerMode.Compat;

    public static string LabelOf(AudioResamplerMode mode) => mode switch
    {
        AudioResamplerMode.Speex => "强制高质量 (Speex)",
        AudioResamplerMode.Compat => "兼容模式 (默认, 不干预)",
        _ => "自动 (旧版, 已停用)",
    };

    /// <summary>副标题: 说清"哪种情况该改" —— 别让普通用户为了音质乱切。</summary>
    public static string HintOf(AudioResamplerMode mode) => mode switch
    {
        AudioResamplerMode.Speex =>
            "仅建议在确实有电流音、且愿意用稳定性换音质时选择; 蓝牙耳机、频繁变速/拖动进度时可能出现卡顿或爆音",
        AudioResamplerMode.Compat =>
            "默认策略, 优先保证播放与音频稳定; 44.1k 音轨在 48k 声卡上可能有轻微电流音",
        _ => "旧版自动模式已停用, 已回退兼容模式",
    };
}
