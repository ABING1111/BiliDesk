namespace BiliDesk.Helpers;

/// <summary>
/// 直播间清晰度请求的默认档。
///
/// 直播 qn 与点播不是同一套(直播: 80/150/250/400/10000/20000…)。
/// 实测登录态下把 qn=0 交给服务端默认, 返回的是 400(蓝光), 而不是 10000(原画);
/// 原画必须显式请求。所以自动档直接请求原画: 清晰度从默认的蓝光/超清提高到原画,
/// 4K/2K 等更高档仍由用户在清晰度菜单里手动选择(避免默认就吃满带宽反而影响流畅度)。
///
/// 纯逻辑, 单测可直接断言。
/// </summary>
public static class LiveQualityPreference
{
    /// <summary>自动档哨兵值: 调用方没有指定直播清晰度。</summary>
    public const int AutoQn = 0;

    /// <summary>直播「原画」档的 qn。</summary>
    public const int OriginalQn = 10000;

    /// <summary>落盘/界面上的选择 → 实际发给取流接口的 qn(自动档换算成原画)。</summary>
    public static int RequestQn(int qn) => qn <= 0 ? OriginalQn : qn;
}
