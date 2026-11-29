using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 软件缩放提交模型里**纯逻辑**部分的测试(2026-11-29)。
/// 只覆盖不碰 WPF 的夹取/是否应用的判定 —— 与测试工程"被测对象全是纯逻辑类"的约定一致。
/// 拖动/松手的事件接线属于 UI 行为, 由手动验收覆盖(见本次改动说明)。
/// </summary>
public class UiScaleTests
{
    // ---------------- ClampPercent: 合法范围 ----------------

    [Theory]
    [InlineData(0, 80)]
    [InlineData(-50, 80)]
    [InlineData(79, 80)]
    [InlineData(80, 80)]
    [InlineData(100, 100)]
    [InlineData(150, 150)]
    [InlineData(151, 150)]
    [InlineData(999, 150)]
    public void ClampPercent_夹到合法范围(int input, int expected)
    {
        Assert.Equal(expected, UiScale.ClampPercent(input));
    }

    [Fact]
    public void 范围常量未被改动()
    {
        // 设置页滑杆的 Minimum/Maximum 直接绑这两个常量, 改动等于悄悄改可调范围 —— 用测试钉住。
        Assert.Equal(80, UiScale.MinPercent);
        Assert.Equal(150, UiScale.MaxPercent);
    }

    // ---------------- NeedsApply: 草稿是否需要真正应用 ----------------

    [Theory]
    [InlineData(100, 100, false)]   // 与已生效值相同 ⇒ 不落盘、不重排
    [InlineData(120, 100, true)]    // 不同 ⇒ 应用
    [InlineData(100, 120, true)]
    [InlineData(80, 80, false)]
    [InlineData(150, 150, false)]
    public void NeedsApply_相等不应用_不同应用(int draft, int applied, bool expected)
    {
        Assert.Equal(expected, UiScale.NeedsApply(draft, applied));
    }

    [Theory]
    [InlineData(0, 80, false)]      // 0 夹到 80, 与已生效 80 相同 ⇒ 不必应用
    [InlineData(999, 150, false)]   // 999 夹到 150, 与已生效 150 相同 ⇒ 不必应用
    [InlineData(999, 100, true)]    // 夹取后 150 ≠ 100 ⇒ 应用
    public void NeedsApply_越界值先夹取再比较(int draft, int applied, bool expected)
    {
        Assert.Equal(expected, UiScale.NeedsApply(draft, applied));
    }

    // ---------------- IsSliderValueChangeFromUser: 只认用户直接操作 ----------------
    //
    // 回归 2026-11-29「点任意 Tab 软件缩放变 80%」: 切 Tab 时模板卸载会把滑杆 Value
    // 强制归零(100→10→0), 若把这种非用户变化当成操作, 草稿 10 会被夹到 80 并提交。

    [Theory]
    [InlineData(false, true, false, true)]    // 点轨道: 鼠标在滑杆上
    [InlineData(false, false, true, true)]    // 键盘方向键: 焦点在滑杆内
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, false)]  // 模板卸载/初始化: 既无悬停也无焦点 ⇒ 不提交
    [InlineData(true, true, true, false)]     // 拖动中由 DragCompleted 单独提交 ⇒ 这里不提交
    [InlineData(true, false, false, false)]
    public void 滑杆值变化仅在用户直接操作时提交(bool dragging, bool mouseOver, bool focusWithin, bool expected)
    {
        Assert.Equal(expected, UiScale.IsSliderValueChangeFromUser(dragging, mouseOver, focusWithin));
    }
}
