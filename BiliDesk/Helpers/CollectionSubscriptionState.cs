using System.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 合集订阅状态的"脏标记"广播(2026-12-13)。
///
/// ★ 为什么需要: 订阅动作发生在**合集详情页**(SpaceCollectionPage), 而订阅列表在
///   **「我的订阅」页**(SubscriptionPage)。前者订阅成功后, 后者那份已经拉好的列表里
///   还没有这一条 —— 用户切回去看不到刚订的合集, 只能手动刷新。
///
/// ★ 与 <see cref="FavFolderSync"/> 同一套做法(版本号而不是事件): 消费方在自己方便的时候
///   比一下数字就行, 不会因为漏退订造成泄漏, 也不会在后台线程上碰 WPF 控件。
/// ★ 只在**成功**写入后自增; 失败不改版本(避免让订阅页白白重拉一次)。
/// </summary>
public static class CollectionSubscriptionState
{
    private static int _version;

    /// <summary>当前版本号。消费方记住"我上次拉列表时的版本", 对不上就该重拉。</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>订阅状态发生了变化(订阅成功 / 取消订阅成功)。</summary>
    public static void NotifyChanged() => Interlocked.Increment(ref _version);
}
