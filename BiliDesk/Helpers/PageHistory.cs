using System.Collections.Generic;
using BiliDesk.ViewModels;

namespace BiliDesk.Helpers;

/// <summary>
/// 主窗口的「页面访问历史」(2026-11-29 用户要求: 鼠标侧键包含前进 / 返回页面)。
///
/// 语义**与浏览器的后退 / 前进完全一致**(与播放器的 <see cref="PlayerHistoryStack"/> 同款心智):
///   · 正常访问一个新页面 → 追加到历史末尾, 并**丢弃当前位置之后的前进项**;
///   · 后退 / 前进 = 在历史里前后**移动指针**, 不新增条目、也不清前进项;
///   · 重复访问当前页(点同一个导航项) = 不动历史。
///
/// ★ 为什么用「指针 + 列表」而不是两条栈: 浏览器语义里"后退后还能前进回来"要求前进项保留,
///   而"后退后再去新页面"要求前进项清空 —— 单列表 + 索引把这两件事表达得最直白, 也最好单测。
///
/// ★ 纯逻辑, 不碰 WPF —— 判定抽到这里, BiliDesk.Tests 里穷举边界
///   (项目惯例见 长期记忆: "凡是判定/换算能脱离 WPF 的, 都抽到 Helpers 下的静态类再配单测")。
/// ★ 只在 UI 线程访问(与主窗口的一切状态同线程)。
/// </summary>
public sealed class PageHistory
{
    /// <summary>保留的页面条数上限。够"来回翻很多页"用, 又不至于无限增长。</summary>
    public const int MaxEntries = 50;

    private readonly List<PageKey> _entries = new();

    /// <summary>当前停在历史里的第几条; -1 = 还没有任何记录。</summary>
    private int _index = -1;

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;

    /// <summary>当前页; 还没记录过任何东西时为 null。</summary>
    public PageKey? Current =>
        _index >= 0 && _index < _entries.Count ? _entries[_index] : null;

    /// <summary>后退要去的那一页(不移动指针); 没有则 null。</summary>
    public PageKey? PeekBack => CanGoBack ? _entries[_index - 1] : null;

    /// <summary>前进要去的那一页(不移动指针); 没有则 null。</summary>
    public PageKey? PeekForward => CanGoForward ? _entries[_index + 1] : null;

    /// <summary>初始化: 把起始页放进历史(主窗口启动时用 Home)。会清空已有记录。</summary>
    public void Seek(PageKey start)
    {
        _entries.Clear();
        _entries.Add(start);
        _index = 0;
    }

    /// <summary>
    /// 正常访问一个页面: 追加到历史末尾, 并丢弃当前位置之后的前进项。
    /// 与当前页相同 ⇒ 什么都不做(重复点同一个导航项不该产生历史)。
    /// </summary>
    public void Navigate(PageKey to)
    {
        if (Current is { } cur && cur == to) return;

        // 从"前进到一半"的位置访问新页: 后面的前进项作废(浏览器语义)
        if (_index < _entries.Count - 1)
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);

        _entries.Add(to);
        _index = _entries.Count - 1;

        // 超上限: 丢最旧的一条, 索引跟着左移, 保证仍指向同一条
        if (_entries.Count > MaxEntries)
        {
            _entries.RemoveAt(0);
            _index--;
        }
    }

    /// <summary>后退一页: 指针前移, 返回目标页; 没有可退的返回 null(不动状态)。</summary>
    public PageKey? Back()
    {
        if (!CanGoBack) return null;
        _index--;
        return _entries[_index];
    }

    /// <summary>前进一页: 指针后移, 返回目标页; 没有可进的返回 null(不动状态)。</summary>
    public PageKey? Forward()
    {
        if (!CanGoForward) return null;
        _index++;
        return _entries[_index];
    }
}
