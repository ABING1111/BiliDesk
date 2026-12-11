using System.Windows;
using System.Windows.Input;
using BiliDesk.Helpers;

namespace BiliDesk.Views;

/// <summary>
/// 播放器 · 播完页(2026-12-11 回归简约版)。
///
/// 分片职责: 「视频播完之后屏幕上是什么、能做什么」的全部 UI 状态。
///   · 背景: 当前视频封面的模糊版(纯装饰, 不参与命中);
///   · 普通态: 「已播完」+ 当前视频标题 + 重播;
///   · 连播态: 下一条的封面/标题/倒计时 +「立即播放」「取消连播」。
///
/// ★ 与 2026-12-05 那版整页相关推荐相比, 这一版只保留两个真正的出口 ——
///   重播与下一条。用户在设置里关掉「显示相关视频」后, 播完页也不会再出现推荐。
/// ★ 两种形态互斥, 由 <see cref="SetEndPanels"/> 统一切换; 倒计时状态机仍在
///   PlayerWindow.Autoplay.cs, 这里只负责可见性。
/// ★★ 现在**只有一个入口**能改 EndOverlay.Visibility —— <see cref="ShowEndPage"/> /
///   <see cref="HideEndPage"/>。新增调用点请走这两个方法。
/// </summary>
public partial class PlayerWindow : FluentWindow
{
    /// <summary>播完页是否正显示在屏幕上(所有"该不该让手势/滚轮穿透"的判断都用它)。</summary>
    private bool _endPageVisible;

    // ---------------------------------------------------------------- 显示 / 收起

    /// <summary>
    /// 显示播完页。
    ///
    /// ★ 由 <see cref="HandleEndReached"/> 的"真播完"分支与 <see cref="RestoreEndedOverlay"/>
    ///   (重建失败兜底)调用。
    /// ★ 顺手收起控制栏: 播完之后 `_mp.IsPlaying` 为 false, 控制栏的自动隐藏判据
    ///   (<see cref="ShouldHideControls"/>) 在非播放态恒不成立 —— 一开始不收的话它会一直压在
    ///   结束页上。★ 但用户仍可移动鼠标把它**临时唤出**(拖回去重看/调清晰度), 由 ShouldHideControls
    ///   对播完页新增的"静止自动收起"分支负责再藏起来(2026-12-06)。
    /// ★ 光标必须恢复成箭头: <see cref="HideControls"/> 会把视频区光标设成 None,
    ///   在"整页都是可点内容"的结束页上不显示指针等于没法操作。
    /// </summary>
    /// <param name="refresh">true = 同时刷新内容(首次显示); false = 只保证可见
    /// (例如"取消连播"退回普通态, 内容没变, 不必重刷)。</param>
    private void ShowEndPage(bool refresh = true)
    {
        if (_closing || EndOverlay == null) return;

        _endPageVisible = true;
        EndOverlay.Visibility = Visibility.Visible;

        // 控制栏: 立刻收掉, 并停掉那条"鼠标动了就再显示"的倒计时。
        _controlsHideTimer?.Stop();
        if (!_controlsHidden) HideControls();
        if (VideoAreaRoot != null) VideoAreaRoot.Cursor = Cursors.Arrow;

        // 首次显示先落回普通态; 需要连播时由 Autoplay 紧接着切到连播卡片。
        SetEndPanels(normal: true);
        if (refresh) RefreshEndPage();
    }

    /// <summary>
    /// 收起播完页(重播 / 拖进度条续播 / 换片)。
    /// ★ 只收 UI, 不动 `_ended` —— 那个标记的语义是"这条片子播完了", 由调用方各自维护。
    /// </summary>
    /// <param name="restoreControls">
    /// true(默认) = 把控制栏还回来。重播/续播之后用户回到播放态, 不恢复的话
    /// 要等下一次鼠标移动才看得到控件。
    /// false = 换片路径: 那边紧接着会进加载遮罩并重新起播, 由 Playing 里的
    /// 倒计时逻辑接管, 这里不必抢先把控制栏亮一下(会闪)。
    /// </param>
    private void HideEndPage(bool restoreControls = true)
    {
        var wasVisible = _endPageVisible;
        if (EndOverlay == null) { _endPageVisible = false; return; }

        _endPageVisible = false;
        EndOverlay.Visibility = Visibility.Collapsed;
        SetEndPanels(normal: true);
        // ★ 背景图与倒计时小封面都是位图, 收起就放开引用。
        //   ★ 必须**同时**清掉附加属性: 下次显示时设回同一个 URL, 若附加属性值没变
        //     依赖属性回调不会触发 ⇒ 图永远不回来(设 Source=null 而 url 没变是这个坑的入口)。
        if (EndBackdropImage != null)
        {
            Cover.SetImageSource(EndBackdropImage, null);
            EndBackdropImage.Source = null;
        }
        if (EndAutoCover != null) Cover.SetSource(EndAutoCover, null);

        // ★ 把控制栏还回来: ShowEndPage 为了不压住页面内容把它收掉了(HideControls),
        //   重播/续播之后必须恢复, 否则用户回到播放态却看不到任何控件。
        //   ★ 只在"确实是从播完页退回"时才恢复: 这个方法也会在普通 seek 路径上被调用
        //     (MarkSeekIssued), 每次都 ShowControls 会让键盘跳转时控制栏莫名弹出来。
        //   ★ 换片路径传 false: 那边紧接着进加载遮罩并重新起播, 由 Playing 接管, 抢先亮一下会闪。
        if (restoreControls && wasVisible && !_closing) ShowControls();
    }

    // ---------------------------------------------------------------- 内容刷新

    /// <summary>
    /// 刷新普通态的内容: 背景图 + 当前视频标题。
    /// ★ 数据全部来自本窗口已有的字段(`_coverUrl` / `_videoTitle`), 不额外打接口。
    /// ★ 本地文件没有 `_videoTitle`, 退回信息栏正在显示的标题(文件名)。
    /// </summary>
    private void RefreshEndPage()
    {
        if (_closing || !_endPageVisible) return;

        // 背景: 封面模糊铺底。用 ImageSource(512 宽)而不是 Cover.Source —— 反正要糊掉。
        if (EndBackdropImage != null)
            Cover.SetImageSource(EndBackdropImage, string.IsNullOrWhiteSpace(_coverUrl) ? null : _coverUrl);

        if (EndVideoTitleText == null) return;
        var title = !string.IsNullOrWhiteSpace(_videoTitle)
            ? _videoTitle
            : (VideoTitleText?.Text ?? "");
        EndVideoTitleText.Text = title;
        EndVideoTitleText.Visibility = string.IsNullOrWhiteSpace(title)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>
    /// 普通态 / 连播态互斥切换。
    ///
    /// ★ 两态住在同一个 Grid 里、位置完全一致 —— 切换时只有内容变化, 背景保持不变,
    ///   不会出现"先闪一下普通态再出下一条"。
    /// ★ 连播状态机在 PlayerWindow.Autoplay.cs; 那边只调
    ///   <see cref="SetEndAutoPanelVisible"/>, 由它转发到这里。
    /// </summary>
    private void SetEndPanels(bool normal)
    {
        if (EndNormalPanel != null)
            EndNormalPanel.Visibility = normal ? Visibility.Visible : Visibility.Collapsed;
        if (EndAutoPanel != null)
            EndAutoPanel.Visibility = normal ? Visibility.Collapsed : Visibility.Visible;
    }
}
