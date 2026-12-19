using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>
/// 「评论记录」页 ViewModel: 展示本机保存的自己发表的评论, 支持打开来源与删除记录。
/// 数据直接来自 <see cref="CommentRecordService.Items"/>, 增删即时反映到界面。
/// </summary>
public class CommentRecordsViewModel : ObservableObject
{
    public ObservableCollection<CommentRecord> Items => Svc.CommentRecords.Items;

    public string CountText => Items.Count > 0 ? "· " + Items.Count : "";
    public bool IsEmpty => Items.Count == 0;

    public ICommand OpenSourceCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearCommand { get; }

    public CommentRecordsViewModel()
    {
        OpenSourceCommand = new RelayCommand(p => { if (p is CommentRecord r) OpenSource(r); });
        RemoveCommand = new RelayCommand(p => { if (p is CommentRecord r) Svc.CommentRecords.Remove(r.Rpid); });
        ClearCommand = new RelayCommand(() => Svc.CommentRecords.Clear());

        Items.CollectionChanged += OnItemsChanged;
        Svc.CommentRecords.Changed += Refresh;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    /// <summary>重新通知计数与空态 (页面 Loaded 时也调一次)。</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void OpenSource(CommentRecord r)
    {
        if (r == null) return;
        if (r.Type == 1)
        {
            if (!string.IsNullOrWhiteSpace(r.Bvid))
            {
                OpenVideo(r, r.Bvid, r.Title);
                return;
            }
            // 记录缺少 BV 号时(例如旧数据), 打开前先用 view 接口按 aid 换出 BV 号/标题
            if (r.Oid > 0)
            {
                _ = OpenVideoByAidAsync(r);
                return;
            }
        }
        if (r.Type == 12 && r.Oid > 0)
        {
            Svc.Navigate?.OpenArticle(r.Oid.ToString(), r.Title);
            return;
        }
        if ((r.Type is 11 or 17) && r.Oid > 0)
        {
            _ = OpenDynamicAsync(r.Oid);
            return;
        }
        Svc.Toast.Show("没有可打开的来源");
    }

    /// <summary>
    /// 打开视频来源并直接进入评论区: 定位到这条评论 (回复类以线程根为定位锚点),
    /// 而不是只把视频打开停在简介页。
    /// </summary>
    private static void OpenVideo(CommentRecord r, string bvid, string? title)
    {
        var root = r.RootRpid > 0 ? r.RootRpid : r.Rpid;
        if (r.Rpid > 0 && root > 0)
            Svc.Player.PlayVideoAndFocusComment(bvid, r.Rpid, root, title);
        else
            Svc.Player.PlayVideo(bvid, title);
    }

    private static async System.Threading.Tasks.Task OpenVideoByAidAsync(CommentRecord r)
    {
        try
        {
            var (ok, _, detail) = await Svc.Api.GetVideoByAidAsync(r.Oid);
            if (ok && detail != null && !string.IsNullOrWhiteSpace(detail.Bvid))
            {
                OpenVideo(r, detail.Bvid,
                    string.IsNullOrWhiteSpace(detail.Title) ? r.Title : detail.Title);
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        Svc.Toast.Show("打开来源失败");
    }

    private static async System.Threading.Tasks.Task OpenDynamicAsync(long dynamicId)
    {
        try
        {
            var (ok, _, dyn) = await Svc.Api.GetDynamicDetailAsync(dynamicId.ToString());
            if (ok && dyn != null && SvcWindow.Main is { } main)
            {
                main.ShowDynamicDetail(dyn, focusComments: true);
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
        Svc.Toast.Show("打开来源失败");
    }
}
