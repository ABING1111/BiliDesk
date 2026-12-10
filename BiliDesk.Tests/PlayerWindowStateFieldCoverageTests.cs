using System.Reflection;
using BiliDesk.Views;

namespace BiliDesk.Tests;

/// <summary>
/// PlayerWindow 的 DEBUG 自检(<c>VerifyResetCoverage</c>)只在真机打开播放器时才会跑,
/// 漏登记字段的表现是 errors.txt 里多一条 —— 开发时很容易看不见。
/// 这里用反射跑同一份清单, 把"新增状态字段忘了登记"提前到单测阶段拦住。
/// </summary>
public class PlayerWindowStateFieldCoverageTests
{
    [Fact]
    public void 所有简单状态字段都已登记为每片或跨片()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var type = typeof(PlayerWindow);

        var perMedia = (string[])type.GetField("PerMediaStateFields", flags)!.GetValue(null)!;
        var persistent = (string[])type.GetField("PersistentFields", flags)!.GetValue(null)!;
        var stateFields = (IEnumerable<string>)type
            .GetMethod("StateFieldNames", flags)!
            .Invoke(null, null)!;

        var known = new HashSet<string>(perMedia.Concat(persistent), StringComparer.Ordinal);
        var unlisted = stateFields.Where(n => !known.Contains(n)).ToArray();

        Assert.True(unlisted.Length == 0,
            "以下字段既不在 PerMediaStateFields 也不在 PersistentFields: "
            + string.Join(", ", unlisted));
    }
}
