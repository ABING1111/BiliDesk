using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.ViewModels;

/// <summary>文集页: 文集信息 + 文章列表。</summary>
public sealed class ArticleCollectionViewModel : ObservableObject
{
    private readonly long _id;
    private ArticleCollection? _collection;
    private bool _loading;
    private string _error = "";

    public ArticleCollectionViewModel(long id)
    {
        _id = id;

        // 骨架屏(2026-12-13): 条目增删都要重算 ShowSkeleton
        Entries.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSkeleton));

        RetryCommand = new AsyncRelayCommand(() => LoadAsync());
    }

    /// <summary>首屏骨架(2026-12-13): 正在拉文集、而且一条专栏都没有。</summary>
    public bool ShowSkeleton => SkeletonPolicy.ShouldShow(Loading, Entries.Count);

    public ObservableCollection<ArticleCollectionEntry> Entries { get; } = new();

    public ArticleCollection? Collection
    {
        get => _collection;
        private set
        {
            if (!SetProperty(ref _collection, value)) return;
            OnPropertyChanged(nameof(HasCollection));
            OnPropertyChanged(nameof(TitleText));
            OnPropertyChanged(nameof(AuthorText));
            OnPropertyChanged(nameof(MetaText));
            OnPropertyChanged(nameof(AuthorMid));
            OnPropertyChanged(nameof(HasEntries));
        }
    }

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            OnPropertyChanged(nameof(ShowLoading));
            OnPropertyChanged(nameof(ShowSkeleton));
        }
    }

    public string Error
    {
        get => _error;
        private set
        {
            if (!SetProperty(ref _error, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool ShowLoading => Loading;
    public bool HasCollection => Collection != null;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasEntries => Entries.Count > 0;
    public string TitleText => Collection?.Name ?? "";
    public string AuthorText => Collection?.Author ?? "";
    public string MetaText => Collection?.MetaText ?? "";
    public long AuthorMid => Collection?.AuthorMid ?? 0;

    public ICommand RetryCommand { get; }

    public async Task LoadAsync()
    {
        if (Loading) return;
        Loading = true;
        Error = "";
        Entries.Clear();
        try
        {
            var (ok, err, collection) = await Svc.Api.GetArticleCollectionAsync(_id);
            if (!ok || collection == null)
            {
                Error = err ?? "文集加载失败";
                return;
            }

            Collection = collection;
            foreach (var entry in collection.Entries) Entries.Add(entry);
            OnPropertyChanged(nameof(HasEntries));
        }
        finally
        {
            Loading = false;
        }
    }
}
