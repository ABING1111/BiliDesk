using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 多账号补昵称/头像用的 <see cref="SessionManager.BuildCookieHeaderFor"/>。
/// ★ 它必须与当前会话的 Cookie 头同源(字段顺序/过滤规则一致), 否则"用指定账号查 nav"
///   会带错/漏字段, 结果就是那个账号的昵称头像补不上, 或混进别人的设备指纹。
/// </summary>
public sealed class SessionManagerCookieTests
{
    [Fact]
    public void 包含全部非空字段()
    {
        var s = new Session
        {
            SessData = "S", BiliJct = "J", DedeUserID = "42", DedeUserIDCkMd5 = "M",
            Buvid3 = "b3", Buvid4 = "b4", BNut = "n", Sid = "sid", BuvidFp = "fp", Blsid = "ls"
        };

        var cookie = SessionManager.BuildCookieHeaderFor(s);

        foreach (var part in new[]
                 {
                     "SESSDATA=S", "bili_jct=J", "DedeUserID=42", "DedeUserID__ckMd5=M",
                     "buvid3=b3", "buvid4=b4", "b_nut=n", "sid=sid", "buvid_fp=fp", "b_lsid=ls"
                 })
            Assert.Contains(part, cookie);
    }

    [Fact]
    public void 跳过空值且保持顺序()
    {
        var s = new Session { SessData = "S", BiliJct = null, DedeUserID = "42" };

        Assert.Equal("SESSDATA=S; DedeUserID=42", SessionManager.BuildCookieHeaderFor(s));
    }
}
