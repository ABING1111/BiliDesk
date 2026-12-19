namespace BiliDesk.Helpers;

/// <summary>
/// 所有出站 HTTP 请求共用的默认值。
///
/// 为什么 UA 必须收敛成一份:
/// B 站按 UA 判定请求是不是"浏览器客户端"。分散在多处各写一遍时, 只要有人只改了
/// 其中一处, 就会出现"封面能显示、评论却加载不出来"这种极难定位的现象。
/// </summary>
public static class HttpDefaults
{
    /// <summary>
    /// 纯 Chrome UA, 不要追加 `Edg/` / `OPR/` 之类的品牌后缀。
    ///
    /// `Chrome/126.0.0.0` 被 B 站拦(HTTP 412 / code `-412 request was banned`), 同族其他版本正常,
    /// 表现为游客态(未登录)完全打不开任何接口; 是 B 站拉黑了这个旧版本 UA, 升级版本号即可。
    /// 版本号要跟着主流走: 以后若再出现"游客态全量 412", 先排查 UA, 别去改别的代码。
    /// </summary>
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
}
