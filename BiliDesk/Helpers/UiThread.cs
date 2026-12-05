using System;
using System.Windows;
using System.Windows.Threading;

namespace BiliDesk.Helpers;

/// <summary>
/// 把"在 UI 线程上做某件事"收敛成一个不会阻塞调用方线程的入口(2026-12-05 新增)。
///
/// ★ 要解决的问题: 仓库里有几处 `Application.Current.Dispatcher.Invoke(...)`。
///   它在**已经在 UI 线程**时是直调(没问题), 但在**后台线程**上调用时会**阻塞那个后台线程**
///   直到 UI 线程把活儿干完。两边的代价不对称:
///     · 后台线程被堵住 —— 通常无所谓(它本来也只是个回调);
///     · 但 UI 线程可能正忙(排版/播放心跳), 而**反过来的死锁**是真会发生的:
///       后台持锁 → Invoke 等 UI; UI 正在等同一把锁 ⇒ 双方永久卡住。
///   这类死锁在日志里表现为"UI 冻结 + 后台线程也不动", 极难定位。
///   ⇒ 用 <see cref="Dispatcher.BeginInvoke(DispatcherPriority, Delegate)"/> 代替:
///     语义对调用方是"排队去做", 不再有"等我做完"这层耦合。
///
/// ★ 什么时候**不能**用它: 调用方确实需要"做完了再往下走"的时序保证
///   (例如要在之后立刻读取被派发代码写出来的字段)。那种情况请保留 Invoke,
///   并在调用处写清为什么必须同步 —— 别为了统一风格牺牲正确性。
///
/// ★ 本项目现有的几个调用点都是**UI 事件处理器内部**触发的(本来就在 UI 线程),
///   所以换成 BeginInvoke 对实际行为没有可观察差异; 它防的是"将来某条后台路径
///   也调进来"那一天的死锁。
/// </summary>
public static class UiThread
{
    /// <summary>
    /// 把 <paramref name="action"/> 排到 UI 线程执行(不阻塞当前线程)。
    /// 已经在 UI 线程时**直接同步执行** —— 这与 <see cref="Dispatcher.Invoke(Action)"/> 的
    /// 快路径一致, 保证"UI 线程里调用"这条常见路径没有任何时序变化。
    /// </summary>
    /// <param name="action">要执行的动作。</param>
    /// <param name="priority">
    /// 派发优先级。默认 <see cref="DispatcherPriority.Normal"/> —— 与 Invoke 的默认一致。
    /// 需要"等布局/渲染之后再跑"的场合显式传 Background/Loaded。
    /// </param>
    public static void Run(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (action == null) return;

        var dispatcher = Application.Current?.Dispatcher;
        // 没有 Application(单测宿主/启动极早期/退出之后): 直接执行。
        // ★ 不吞掉动作本身: 这些调用点都是"顺手更新一下 UI", 没有 Application 时
        //   动作里对控件的访问本来就会各自 try/catch(或压根没有控件可碰)。
        if (dispatcher == null)
        {
            try { action(); } catch { /* 无宿主时的 UI 更新失败不该影响调用方 */ }
            return;
        }

        // 已经在 UI 线程: 直调(与 Invoke 的快路径一致)
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            dispatcher.BeginInvoke(priority, action);
        }
        catch
        {
            // Dispatcher 已停(进程正在退出): 丢掉这一次更新即可
        }
    }
}
