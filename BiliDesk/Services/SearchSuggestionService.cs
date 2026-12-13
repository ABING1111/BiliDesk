using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 搜索联想词(2026-12-13)。
///
/// 两个搜索入口(首页搜索卡 / 搜索页搜索卡)共用这一份状态, 不各自维护防抖与请求代次 ——
/// 否则两个页面的加载态、错误态和旧响应丢弃规则迟早会不一致。
///
/// 规则:
///   · 输入变化后等 300ms 再请求: 逐字请求既浪费, 也更容易触发服务端限流;
///   · 每次输入递增代次, 旧响应回来时代次对不上就整包丢弃(与搜索页 _generation 同一思路);
///   · 失败时保留上一批结果并给一句统一提示, 「重试」由界面提供;
///   · 清空输入时立刻停掉在途请求并清空列表。
///
/// ★ 不缓存查询结果: 防抖之后每个新词只发一次, 回到旧词重新请求更简单, 也不会出现
///   "服务端推荐已经变了、界面还一直给旧词"的错觉。
/// ★ <see cref="Changed"/> 给页面重算搜索卡高度用(条数/加载态/错误态都会改变内容高度);
///   Loading/Error/HasItems/IsEmpty 走 INotifyPropertyChanged 直接绑到 XAML。
/// </summary>
public sealed class SearchSuggestionService : INotifyPropertyChanged
{
    public static SearchSuggestionService Instance { get; } = new();

    /// <summary>防抖窗口。短于它连续输入只算最后一次, 长于它又会让联想明显慢半拍。</summary>
    private const int DebounceMs = 300;

    private CancellationTokenSource? _pending;
    private int _generation;
    private string _query = "";
    private bool _loading;
    private string _error = "";

    private SearchSuggestionService() { }

    /// <summary>当前查询的联想词, 新的查询到了会整批替换。</summary>
    public ObservableCollection<string> Items { get; } = new();

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (_loading == value) return;
            _loading = value;
            NotifyState();
        }
    }

    /// <summary>空串表示没有错误; 有值时界面显示统一提示 + 重试入口。</summary>
    public string Error
    {
        get => _error;
        private set
        {
            value ??= "";
            if (_error == value) return;
            _error = value;
            NotifyState();
        }
    }

    public bool HasItems => Items.Count > 0;

    /// <summary>已经查完、没有错误、也没有候选词 —— 界面据此显示"可直接回车搜索"。</summary>
    public bool IsEmpty => !Loading && Error.Length == 0 && Items.Count == 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>内容或状态变化。可能在 UI 线程之外触发, 订阅方自己切线程。</summary>
    public event Action? Changed;

    /// <summary>输入变化时调用。相同查询重复调用不会重复请求。</summary>
    public void Update(string? raw)
    {
        var term = SearchSuggestionPolicy.TrimQuery(raw);
        if (term == _query) return;
        _query = term;

        _generation++;
        CancelPending();

        if (!SearchSuggestionPolicy.ShouldQuery(term))
        {
            ResetItems();
            SetIdle();
            return;
        }

        var cts = new CancellationTokenSource();
        _pending = cts;
        Error = "";
        Loading = true;
        _ = FetchAsync(term, _generation, cts.Token);
    }

    /// <summary>用当前查询强制重发一次(失败提示旁的「重试」)。</summary>
    public void Retry()
    {
        var term = _query;
        if (!SearchSuggestionPolicy.ShouldQuery(term)) return;

        _generation++;
        CancelPending();
        var cts = new CancellationTokenSource();
        _pending = cts;
        Error = "";
        Loading = true;
        _ = FetchAsync(term, _generation, cts.Token);
    }

    /// <summary>清空: 选中词条、离开输入状态或跳页时调用。</summary>
    public void Clear()
    {
        _query = "";
        _generation++;
        CancelPending();
        ResetItems();
        SetIdle();
    }

    private async Task FetchAsync(string term, int generation, CancellationToken token)
    {
        try
        {
            await Task.Delay(DebounceMs, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        (bool ok, string? err, List<string>? items) result;
        try
        {
            result = await Svc.Api.GetSearchSuggestionsAsync(term).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = (false, ex.Message, null);
        }

        RunOnUi(() => Apply(term, generation, result));
    }

    private void Apply(string term, int generation, (bool ok, string? err, List<string>? items) result)
    {
        // 代次与查询双重校验: 只认"发起时那个词", 旧响应绝不落到新输入上。
        if (generation != _generation || !string.Equals(term, _query, StringComparison.Ordinal)) return;

        Loading = false;
        if (!result.ok)
        {
            Error = "搜索联想暂时无法加载";
            return;
        }

        var items = result.items ?? new List<string>();
        // 只在真的变了的时候重建: 同一批结果重复刷新会让列表闪一下。
        if (!Items.SequenceEqual(items))
        {
            Items.Clear();
            foreach (var item in items) Items.Add(item);
        }
        Error = "";
        NotifyState();   // 条数可能没变, IsEmpty/HasItems 仍需刷新
    }

    private void ResetItems()
    {
        if (Items.Count == 0) return;
        Items.Clear();
        NotifyState();
    }

    private void SetIdle()
    {
        Loading = false;
        Error = "";
    }

    private void CancelPending()
    {
        var pending = _pending;
        _pending = null;
        if (pending == null) return;
        pending.Cancel();
        pending.Dispose();
    }

    /// <summary>
    /// 切回 UI 线程再改绑定状态。网络续体默认在线程池上跑, 直接改 ObservableCollection
    /// 会抛"调用线程无法访问此对象"; 没有 Application(单测/探针宿主)时直接执行。
    /// </summary>
    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.InvokeAsync(action);
    }

    private void NotifyState()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Loading)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Error)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasItems)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEmpty)));
        Changed?.Invoke();
    }
}
