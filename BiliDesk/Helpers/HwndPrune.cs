using System;
using System.Collections.Generic;

namespace BiliDesk.Helpers;

/// <summary>
/// "HWND 记录表该删哪些条目"的纯逻辑(2026-12-05 新增)。
///
/// ★ 为什么单独抽出来: 真正的使用者是 <see cref="VideoBackdropInterop"/> 里那张
///   HWND → 原窗口过程 的表, 而它是 <c>internal</c> 的 P/Invoke 辅助类(不该为测试放宽可见性)。
///   而"该删哪些"这条规则恰恰是**会写错**的地方 —— 判活谓词在生产里是 Win32 的 IsWindow,
///   单测里造不出"已销毁的 HWND"(那要真的建/毁窗口)。
///   ⇒ 把判据抽成接受 <c>Func&lt;IntPtr,bool&gt;</c> 的纯函数, 两边各取所需。
///
/// ★ 为什么需要清理(背景): 那张表的 key 是 libvlc 每次重建 vout 时**新建**的 Static 句柄,
///   原来只写不删 —— 每开/关一次播放器、每次切清晰度/最大化/全屏重建 vout 就多一条永久记录。
///   长会话下只增不减, 属于典型的稳定性隐患。
/// </summary>
public static class HwndPrune
{
    /// <summary>
    /// 从一批 HWND 里挑出**已经销毁**的那些(保持原顺序)。
    /// </summary>
    /// <param name="keys">当前记录的 HWND</param>
    /// <param name="isAlive">判活谓词(生产传 Win32 IsWindow)</param>
    /// <returns>该删掉的 HWND 列表; 参数为空时返回空列表(不抛)。</returns>
    public static List<IntPtr> PickDeadKeys(IEnumerable<IntPtr> keys, Func<IntPtr, bool> isAlive)
    {
        var dead = new List<IntPtr>();
        if (keys == null || isAlive == null) return dead;

        foreach (var k in keys)
        {
            if (!isAlive(k)) dead.Add(k);
        }
        return dead;
    }
}
