namespace BiliDesk.Models;

/// <summary>
/// 多账号切换里的一个已保存账号(只含 UI 需要的信息, 凭据在各自的账号文件里)。
///
/// ★ 为什么单独一个模型而不是直接用 <see cref="Session"/>: 账号列表要显示昵称/头像,
///   而 Session 里没有这两项(它们是 nav 接口的字段, 不是 Cookie)。把显示信息和凭据分开,
///   列表就不需要为了画头像去解密/加载整份会话。
/// </summary>
public sealed class AccountEntry
{
    /// <summary>B 站 UID(DedeUserID)。账号文件的文件名就是它。</summary>
    public long Mid { get; set; }

    /// <summary>昵称。首次登录时从 nav 接口拿; 拿不到时退回"账号 {mid}"。</summary>
    public string Name { get; set; } = "";

    /// <summary>头像地址。同上, 可能为空。</summary>
    public string Face { get; set; } = "";

    /// <summary>最近一次切换/登录到它的时刻(Unix 秒), 列表按它倒序。</summary>
    public long LastUsedAt { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"账号 {Mid}" : Name;
}

/// <summary>
/// <c>accounts.json</c> 的落盘结构(索引)。
///
/// ★ 与 <see cref="AccountEntry"/> 分开是因为索引要多一层 schema 版本号:
///   以后若给账号加字段, 老索引能被识别出来(而不是当成空列表把账号全丢了)。
/// </summary>
public sealed class AccountIndex
{
    /// <summary>索引格式版本。当前为 1。</summary>
    public int Schema { get; set; } = 1;

    /// <summary>已保存的账号(按 LastUsedAt 倒序由读写方维护)。</summary>
    public System.Collections.Generic.List<AccountEntry> Accounts { get; set; } = new();
}
