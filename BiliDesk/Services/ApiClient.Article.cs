using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 哔哩哔哩 API 客户端: 专栏阅读/统计/收藏/历史/文集。
///
/// 与动态详情里的 <c>GetArticleContentAsync</c> 共用同一份解析器;
/// 那个方法只取"文字 + 图片"投影, 这里是完整阅读数据。
/// </summary>
public partial class ApiClient
{
    private readonly Dictionary<string, ArticleDocument> _articleDocCache = new();
    private readonly object _articleDocCacheLock = new();
    private const int ArticleDocCacheMax = 20;

    /// <summary>
    /// 专栏完整内容。接口: GET /x/article/view?id=...
    /// 结果按 id 缓存(接口有 -509 频率限制, 反复打开同一条不该重复请求)。
    /// </summary>
    public async Task<(bool ok, string? err, ArticleDocument? article)>
        GetArticleAsync(string articleId)
    {
        if (string.IsNullOrEmpty(articleId)) return (false, "缺少专栏 id", null);

        lock (_articleDocCacheLock)
        {
            if (_articleDocCache.TryGetValue(articleId, out var cached))
                return (true, null, cached);
        }

        try
        {
            await EnsureBuvidAsync();
            // 实测(与 curl 对照):
            // 同一个 id, 裸请求(不带 WBI 签名)返回 code=0, 而带签名请求反而稳定 -352。
            // /x/article/view 的风控口径与 search/type 不同 —— 它对签名参数更敏感。
            // 所以这里先走裸请求; 真被限流(-352/-509)再退避后用签名重试一次。
            var (code, msg, data) = await RequestArticleAsync(articleId, sign: false);

            if (code is -352 or -509)
            {
                await Task.Delay(1200);
                (code, msg, data) = await RequestArticleAsync(articleId, sign: true);
            }

            if (code != 0 || data == null)
            {
                var detail = code switch
                {
                    -352 => "专栏请求过于频繁(B站限流), 请稍后再试",
                    -509 => "专栏正文加载过于频繁, 请稍后再试",
                    -404 => "专栏不存在或已被删除",
                    _ => msg ?? $"获取专栏失败 (code {code})",
                };
                return (false, detail, null);
            }

            var article = ArticleParser.ParseDocument(data.Value);
            if (article == null) return (false, "专栏正文结构异常", null);

            lock (_articleDocCacheLock)
            {
                if (_articleDocCache.Count >= ArticleDocCacheMax) _articleDocCache.Clear();
                _articleDocCache[articleId] = article;
            }
            return (true, null, article);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
            return (false, ex.Message, null);
        }
    }

    private Task<(int code, string? msg, JsonElement? data)> RequestArticleAsync(string articleId, bool sign)
        => GetJsonAsync(
            "https://api.bilibili.com/x/article/view",
            new Dictionary<string, string> { ["id"] = articleId },
            sign: sign,
            allowRetry: false,
            referer: "https://www.bilibili.com/read/cv" + articleId + "/");

    /// <summary>专栏统计: 点赞/收藏/转发/评论数与当前账号状态。</summary>
    public async Task<(bool ok, string? err, ArticleStats? stats)> GetArticleStatsAsync(string cvId)
    {
        if (string.IsNullOrEmpty(cvId)) return (false, "缺少专栏 id", null);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/article/viewinfo",
                new Dictionary<string, string>
                {
                    ["id"] = cvId,
                    ["mobi_app"] = "pc",
                    ["from"] = "web",
                    ["gaia_source"] = "main_web"
                },
                referer: "https://www.bilibili.com/read/cv" + cvId + "/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取专栏统计失败 (code {code})", null);
            return (true, null, ArticleParser.ParseStats(data.Value));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>收藏 / 取消收藏专栏。接口: /x/article/favorites/add|del。</summary>
    public async Task<(bool ok, string? err)> SetArticleFavoriteAsync(string cvId, bool favorite)
    {
        if (string.IsNullOrEmpty(cvId)) return (false, "缺少专栏 id");
        return await PostFormAsync(
            favorite
                ? "https://api.bilibili.com/x/article/favorites/add"
                : "https://api.bilibili.com/x/article/favorites/del",
            new Dictionary<string, string> { ["id"] = cvId },
            referer: "https://www.bilibili.com/read/cv" + cvId + "/");
    }

    /// <summary>上报专栏阅读历史(type=5, aid=cv id)。失败不影响阅读。</summary>
    public async Task<(bool ok, string? err)> ReportArticleHistoryAsync(string cvId)
    {
        if (IncognitoService.Instance.IsActive) return (false, "无痕模式不上报阅读记录");
        if (!SessionManager.Instance.HasLogin) return (false, "未登录");
        if (string.IsNullOrEmpty(cvId)) return (false, "缺少专栏 id");
        try
        {
            await EnsureBuvidAsync();
            return await PostFormAsync(
                "https://api.bilibili.com/x/v2/history/report",
                new Dictionary<string, string>
                {
                    ["aid"] = cvId,
                    ["type"] = "5",
                    ["csrf"] = SessionManager.Instance.Current.BiliJct ?? ""
                },
                referer: "https://www.bilibili.com/");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>文集(专栏合集)。接口: /x/article/list/web/articles?id=...</summary>
    public async Task<(bool ok, string? err, ArticleCollection? collection)>
        GetArticleCollectionAsync(long collectionId)
    {
        if (collectionId <= 0) return (false, "缺少文集 id", null);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/article/list/web/articles",
                new Dictionary<string, string>
                {
                    ["id"] = collectionId.ToString(),
                    ["web_location"] = "333.1400"
                },
                referer: "https://www.bilibili.com/read/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取文集失败 (code {code})", null);
            var collection = ArticleParser.ParseCollection(data.Value, collectionId);
            return collection == null
                ? (false, "文集结构异常", null)
                : (true, null, collection);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }
}
