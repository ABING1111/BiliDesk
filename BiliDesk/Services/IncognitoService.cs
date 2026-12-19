using System;

namespace BiliDesk.Services;

/// <summary>
/// 无痕浏览模式状态。
///
/// 参考 PiliPlus 的行为, 但 BiliDesk 只有单账号体系, 所以不做多账号切换, 而是把
/// 「不要留下记录」的路径统一挂在 <see cref="IsActive"/> 上:
///   · 搜索请求不携带身份信息 (只留设备指纹), 不写入搜索历史;
///   · 不上报观看进度 / 专栏阅读历史, 不写入本机播放进度;
///   · 取流返回的云端进度仍可用于续播 (播放进度跟随取流);
///   · 点赞 / 投币 / 收藏 / 评论等主动操作仍用当前登录态, 不受影响。
///
/// 两种开启方式:
///   · 仅本次: 只改内存状态, 退出应用即恢复;
///   · 保存为永久: 同时写入设置, 下次启动自动进入无痕, 直到用户手动退出。
/// 退出无痕一律清掉永久标记, 恢复原状。
/// </summary>
public sealed class IncognitoService
{
    public static IncognitoService Instance { get; } = new();

    private IncognitoService() { }

    private bool _active;
    private bool _permanent;

    /// <summary>当前是否处于无痕模式。</summary>
    public bool IsActive => _active;

    /// <summary>当前无痕模式是否保存为永久 (跨重启生效)。</summary>
    public bool IsPermanent => _active && _permanent;

    /// <summary>状态变化 (进入 / 退出 / 临时与永久互换)。</summary>
    public event Action? Changed;

    /// <summary>启动时按设置恢复永久无痕。由 App.OnStartup 调一次。</summary>
    public void RestoreFromSettings()
    {
        if (!SettingsStore.Instance.IncognitoPermanent) return;
        if (_active && _permanent) return;
        _active = true;
        _permanent = true;
        Changed?.Invoke();
    }

    /// <summary>
    /// 进入或退出无痕模式。
    /// </summary>
    /// <param name="on">true = 进入, false = 退出</param>
    /// <param name="permanent">进入时是否保存为永久; 退出时恒为 false</param>
    public void SetEnabled(bool on, bool permanent = false)
    {
        var nextPermanent = on && permanent;
        if (_active == on && _permanent == nextPermanent) return;

        _active = on;
        _permanent = nextPermanent;

        var store = SettingsStore.Instance;
        if (store.IncognitoPermanent != nextPermanent)
        {
            store.IncognitoPermanent = nextPermanent;
            store.Save();
        }
        Changed?.Invoke();
    }

    /// <summary>在「仅本次」与「保存为永久」之间切换 (已开启时)。</summary>
    public void SetPermanent(bool permanent)
    {
        if (!_active || _permanent == permanent) return;
        _permanent = permanent;
        var store = SettingsStore.Instance;
        if (store.IncognitoPermanent != permanent)
        {
            store.IncognitoPermanent = permanent;
            store.Save();
        }
        Changed?.Invoke();
    }
}
