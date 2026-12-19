using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BiliDesk.Helpers;
using BiliDesk.Services;
using BiliDesk.ViewModels;

namespace BiliDesk.Views.Pages;

/// <summary>专栏阅读页: 正文 + 评论, 由 NavigationDispatcher 内嵌到主窗口。</summary>
public partial class ArticlePage : UserControl, IRefreshable
{
    /// <summary>点赞红(与播放器 PlayerWindow.Actions 的 ActionLikeColor 同一个值)。</summary>
    private static readonly Color LikeColor = Color.FromRgb(0xF4, 0x3F, 0x5E);
    /// <summary>收藏蓝(与播放器的 ActionSaveColor 同一个值)。</summary>
    private static readonly Color SaveColor = Color.FromRgb(0x0E, 0xA5, 0xE9);

    private readonly ArticleViewModel _vm;
    private readonly string _articleId;
    private long _commentTarget;

    public ArticlePage(string articleId)
    {
        InitializeComponent();
        _articleId = articleId ?? "";
        _vm = new ArticleViewModel(_articleId);
        DataContext = _vm;
        _vm.DocumentLoaded += OnDocumentLoaded;
        _vm.PropertyChanged += OnVmPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
    }

    /// <summary>
    /// 窄窗口下把评论栏收起来, 保证正文可读。
    /// 阈值取 980: 正文最窄约 620 + 评论 360, 再窄正文就会被压成一列短行。
    /// </summary>
    private void ApplyResponsiveLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < 980;
        if (CommentsColumn == null) return;
        CommentsColumn.Width = narrow ? new GridLength(0) : new GridLength(360);
        CommentsHost.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        ApplyActionVisuals();
        // 点某条评论的「回复」→ 展开输入面板(与动态详情同一套接线)。
        Comments.ComposerRequested += OnComposerRequested;

        // 专栏的评论 oid 就是 articleId 本身, 不必等正文接口回来。
        //   必须放在 Loaded 里(而不是构造函数里):
        //     · 构造函数里控件还没进可视树, 绑定集合的线程归属尚未稳定;
        //     · 而只在"正文加载完成"后设, 正文慢/被限流时评论区就永远空着。
        //   Loaded 一定在 UI 线程, 两个问题一起解决。正文回来后由 OnDocumentLoaded
        //   补上作者 mid(评论区要它才认得出 UP 本人)。
        if (long.TryParse(_articleId, out var oid) && oid > 0)
        {
            _commentTarget = oid;
            Comments.SetTarget(oid, 12, 0);
            Comments.SetRecordContext(_vm.TitleText, "", "", _vm.AuthorText);
        }

        _ = _vm.LoadAsync();
    }

    private void OnComposerRequested(object? sender, EventArgs e) => OpenComposer();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _vm.DocumentLoaded -= OnDocumentLoaded;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }

    public void Refresh()
    {
        _commentTarget = 0;
        _ = _vm.LoadAsync();
    }

    private void OnDocumentLoaded()
    {
        // 正文回来后补上标题/作者, 发表评论写入的评论记录才有可读的来源
        Comments.SetRecordContext(_vm.TitleText, "", "", _vm.AuthorText);
        if (_vm.CommentOid <= 0) return;
        if (_vm.CommentOid != _commentTarget)
        {
            _commentTarget = _vm.CommentOid;
            Comments.SetTarget(_vm.CommentOid, _vm.CommentType, _vm.AuthorMid);
            return;
        }
        // 同一篇专栏: 只补作者 mid, 不清空已经加载的评论。
        Comments.UpdateUpperMid(_vm.AuthorMid);
    }

    /// <summary>
    /// 点赞/收藏的"点亮态"由代码写控件(与播放器 ApplyActionVisual 同一套):
    /// 图标与数字一起变色, 按钮 Tag="on" 驱动常驻浅底。
    /// 不走 XAML 触发器: 取消后鼠标仍停在按钮上时, 触发器会当场把颜色又点亮一次,
    ///   这里保持同一套时序控制。
    /// </summary>
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ArticleViewModel.IsLiked) or nameof(ArticleViewModel.IsFavorited)
            or nameof(ArticleViewModel.CanLike) or nameof(ArticleViewModel.CanFavorite))
            ApplyActionVisuals();
    }

    private void ApplyActionVisuals()
    {
        ApplyActionVisual(BtnLike, _vm.IsLiked, LikeColor);
        ApplyActionVisual(BtnFavorite, _vm.IsFavorited, SaveColor);
    }

    private static void ApplyActionVisual(Button? btn, bool on, Color accent)
    {
        if (btn == null) return;
        if (on)
        {
            var own = new SolidColorBrush(accent);
            if (own.CanFreeze) own.Freeze();
            btn.Foreground = own;
        }
        else
        {
            btn.Foreground = (Brush)Application.Current.FindResource("TextSecondaryBrush");
        }
        btn.Tag = on ? "on" : "off";
    }

    /// <summary>
    /// 图标"弹一下"(1 → 1.3 → 1, 420ms)。
    /// 每次新建 ScaleTransform: 样式里的 Freezable 会被 WPF 冻结, 对冻结对象 BeginAnimation 直接抛。
    /// </summary>
    private static void PopIcon(Grid? iconBox)
    {
        if (iconBox == null) return;
        var scale = new ScaleTransform(1, 1);
        iconBox.RenderTransform = scale;
        var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.3, KeyTime.FromPercent(0.4))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if (_vm.LikeCommand.CanExecute(null))
        {
            _vm.LikeCommand.Execute(null);
            PopIcon(LikeIconBox);
        }
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (_vm.FavoriteCommand.CanExecute(null))
        {
            _vm.FavoriteCommand.Execute(null);
            PopIcon(FavIconBox);
        }
    }

    private void OnAuthorClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.AuthorMid <= 0) return;
        e.Handled = true;
        new NavigationDispatcher(Window.GetWindow(this)).OpenUserSpace(_vm.AuthorMid.ToString());
    }

    // ------------------------------------------------------------ 评论输入(FAB + 浮出面板)
    //
    // 与 DynamicDetailView 的 ComposerLayer 同一套做法:
    //   常态只有一颗 FAB, 点开从底部浮出面板、图标换成「收起」, 再点收起。
    //   为什么不复用 DynamicDetailView 那份代码: 那是 UserControl 的私有成员,
    //     而这里要的是"同一套观感", 不是同一份实例 —— 复制这十几行比抽公共基类更轻。

    /// <summary>输入面板是否展开。</summary>
    private bool _composerOpen;

    /// <summary>面板动画代次: 快速连点时只认最后一次, 避免淡入淡出互相打断。</summary>
    private int _composerAnimGen;

    private void OnCommentFabClick(object sender, RoutedEventArgs e)
    {
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("登录后才能评论");
            return;
        }
        if (_composerOpen) CloseComposer();
        else OpenComposer();
    }

    private void OpenComposer()
    {
        if (_composerOpen || CommentComposerPanel == null) return;
        _composerOpen = true;
        ++_composerAnimGen;
        CommentFabIcon.Text = "\uE70D";   // ChevronDown: 收起
        CommentFab.ToolTip = "收起评论框";

        var panel = CommentComposerPanel;
        panel.Visibility = Visibility.Visible;
        panel.Opacity = 0;
        var translate = new TranslateTransform(0, 24);
        panel.RenderTransform = translate;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (_composerOpen) CommentDraft.Focus();
        }));
    }

    private void CloseComposer()
    {
        if (!_composerOpen || CommentComposerPanel == null) return;
        _composerOpen = false;
        var gen = ++_composerAnimGen;
        CommentFabIcon.Text = "\uE70F";   // Edit: 笔
        CommentFab.ToolTip = "写评论";

        var panel = CommentComposerPanel;
        var anim = new DoubleAnimation(panel.Opacity, 0, TimeSpan.FromMilliseconds(140))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        anim.Completed += (_, _) =>
        {
            if (gen != _composerAnimGen || _composerOpen) return;
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;   // 复位基准值, 下次从 0 淡入
            panel.Visibility = Visibility.Collapsed;
        };
        panel.BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>Enter 发布, Shift+Enter 换行(与播放器/动态详情的评论框同一套键位)。</summary>
    private void OnCommentDraftKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
        e.Handled = true;
        if (Comments.CanPost) _ = PostCommentAsync();
    }

    private void OnPostCommentClick(object sender, RoutedEventArgs e) => _ = PostCommentAsync();

    private async System.Threading.Tasks.Task PostCommentAsync()
    {
        if (!Comments.CanPost) return;
        if (!Svc.Session.HasLogin)
        {
            Svc.Toast.Show("登录后才能评论");
            return;
        }
        await Comments.PostAsync();
        // 发布成功: 收起面板, 让用户直接看到刚发出去的那条。
        // 失败时保持展开 —— 输入的内容还在, 用户可以直接改或重试。
        if (string.IsNullOrWhiteSpace(CommentDraft.Text)) CloseComposer();
    }

    private void OnCancelReplyClick(object sender, RoutedEventArgs e) => Comments.CancelReply();

    private void OnCollectionClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Collection is not { Id: > 0 } collection) return;
        new NavigationDispatcher(Window.GetWindow(this))
            .OpenArticleCollection(collection.Id, collection.Name);
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.WebUrl)) return;
        try
        {
            Clipboard.SetText(_vm.WebUrl);
            Svc.Toast.Show("专栏链接已复制");
        }
        catch
        {
            Svc.Toast.Show("复制失败, 请重试");
        }
    }

    private void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.WebUrl)) return;
        new NavigationDispatcher(Window.GetWindow(this)).OpenWebViewWindow(_vm.WebUrl, "专栏");
    }
}
