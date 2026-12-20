using System;
using System.Collections.Generic;
using System.Globalization;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 首页问候语的纯逻辑策略(Helpers/GreetingPolicy): 时段归属、昵称拼入/截断、未登录文案、
/// 同池不连续重复。界面上的宽度兜底(不压搜索卡)由 HomePage code-behind 负责, 不在单测范围。
/// </summary>
public sealed class GreetingPolicyTests
{
    private static GreetingPick LineAt(GreetingSlot slot, int index, string? name = null)
        => GreetingPolicy.Render(new GreetingPick("", "(・ω・)", slot, index), name);

    // ---------------- 时段边界 ----------------

    [Theory]
    [InlineData(0, GreetingSlot.LateNight)]
    [InlineData(4, GreetingSlot.LateNight)]
    [InlineData(5, GreetingSlot.Morning)]
    [InlineData(10, GreetingSlot.Morning)]
    [InlineData(11, GreetingSlot.Noon)]
    [InlineData(12, GreetingSlot.Noon)]
    [InlineData(13, GreetingSlot.Afternoon)]
    [InlineData(17, GreetingSlot.Afternoon)]
    [InlineData(18, GreetingSlot.Evening)]
    [InlineData(22, GreetingSlot.Evening)]
    [InlineData(23, GreetingSlot.LateNight)]
    public void SlotOf_按小时落到原有时段(int hour, GreetingSlot expected)
        => Assert.Equal(expected, GreetingPolicy.SlotOf(hour));

    [Theory]
    [InlineData(10, 59, GreetingSlot.Morning)]
    [InlineData(11, 0, GreetingSlot.Noon)]
    [InlineData(12, 59, GreetingSlot.Noon)]
    [InlineData(13, 0, GreetingSlot.Afternoon)]
    [InlineData(17, 59, GreetingSlot.Afternoon)]
    [InlineData(18, 0, GreetingSlot.Evening)]
    [InlineData(22, 59, GreetingSlot.Evening)]
    [InlineData(23, 0, GreetingSlot.LateNight)]
    [InlineData(4, 59, GreetingSlot.LateNight)]
    [InlineData(5, 0, GreetingSlot.Morning)]
    public void Pick_时段边界精确到分钟(int hour, int minute, GreetingSlot expected)
    {
        var pick = GreetingPolicy.Pick(new DateTime(2026, 12, 20, hour, minute, 0), "小明", null, new Random(1));
        Assert.Equal(expected, pick.Slot);
    }

    // ---------------- 基础问候 + 昵称 ----------------

    [Theory]
    [InlineData(GreetingSlot.Morning, "早上好，小明")]
    [InlineData(GreetingSlot.Noon, "中午好，小明")]
    [InlineData(GreetingSlot.Afternoon, "下午好，小明")]
    [InlineData(GreetingSlot.Evening, "晚上好，小明")]
    [InlineData(GreetingSlot.LateNight, "夜深了，小明")]
    public void 基础问候把名字加在时段问候后面(GreetingSlot slot, string expected)
        => Assert.Equal(expected, LineAt(slot, 0, "小明").Text);

    [Fact]
    public void 未登录或空白昵称用不带名字的文案且不留空称呼()
    {
        foreach (var slot in Enum.GetValues<GreetingSlot>())
        {
            var lines = GreetingPolicy.LinesOf(slot);
            for (var i = 0; i < lines.Count; i++)
            {
                var noName = LineAt(slot, i, null);
                var blank = LineAt(slot, i, "   ");
                Assert.Equal(lines[i].Guest, noName.Text);
                Assert.Equal(lines[i].Guest, blank.Text);
                Assert.DoesNotContain("{name}", noName.Text);
                Assert.DoesNotContain("{name}", blank.Text);
                // 无名字版本不能以逗号/句读开头或结尾(模板里名字前后的标点不能残留)
                Assert.False(noName.Text.StartsWith("，"), noName.Text);
                Assert.False(noName.Text.EndsWith("，"), noName.Text);
                Assert.False(string.IsNullOrWhiteSpace(noName.Text));
            }
        }
    }

    [Fact]
    public void 带名字时每条文案都包含昵称且不残留占位符()
    {
        foreach (var slot in Enum.GetValues<GreetingSlot>())
        {
            var lines = GreetingPolicy.LinesOf(slot);
            for (var i = 0; i < lines.Count; i++)
            {
                var pick = LineAt(slot, i, "小明");
                Assert.Contains("小明", pick.Text);
                Assert.DoesNotContain("{name}", pick.Text);
            }
        }
    }

    [Fact]
    public void 昵称前后空白会被去掉()
        => Assert.Equal("小明", GreetingPolicy.NormalizeName("  小明 \t"));

    [Fact]
    public void 超长昵称按文本元素截断并加省略号()
    {
        var longName = new string('名', GreetingPolicy.MaxNameElements + 5);

        var normalized = GreetingPolicy.NormalizeName(longName);

        Assert.Equal(new string('名', GreetingPolicy.MaxNameElements) + "…", normalized);
    }

    [Fact]
    public void 超长emoji昵称不会把代理对劈成乱码()
    {
        var emojiName = string.Concat(System.Linq.Enumerable.Repeat("😀", GreetingPolicy.MaxNameElements + 3));

        var normalized = GreetingPolicy.NormalizeName(emojiName);

        Assert.EndsWith("…", normalized);
        Assert.Equal(GreetingPolicy.MaxNameElements + 1, new StringInfo(normalized).LengthInTextElements);
        Assert.DoesNotContain("\uFFFD", normalized);
        // 省略号前最后一个字符仍是完整的 emoji(低代理项, 说明没被按 char 截断)
        Assert.True(char.IsLowSurrogate(normalized[^2]));
    }

    [Fact]
    public void 昵称里的换行被压成空格保持单行()
        => Assert.Equal("小 明", GreetingPolicy.NormalizeName("小\r\n明"));

    // ---------------- 随机与不连续重复 ----------------

    [Fact]
    public void 同一时段连续抽取不会连续出现同一条()
    {
        var rng = new Random(20261220);
        var now = new DateTime(2026, 12, 20, 9, 30, 0);
        GreetingPick? previous = null;
        var seen = new HashSet<int>();

        for (var i = 0; i < 200; i++)
        {
            var pick = GreetingPolicy.Pick(now, "小明", previous, rng);
            Assert.Equal(GreetingSlot.Morning, pick.Slot);
            Assert.Contains("小明", pick.Text);
            if (previous is { } prev)
            {
                Assert.NotEqual(prev.LineIndex, pick.LineIndex);
                Assert.NotEqual(prev.Text, pick.Text);
            }
            seen.Add(pick.LineIndex);
            previous = pick;
        }

        // 200 次足够覆盖整个池子(7 条), 说明没有哪条永远抽不到
        Assert.Equal(GreetingPolicy.LinesOf(GreetingSlot.Morning).Count, seen.Count);
    }

    [Fact]
    public void 跨时段后不会沿用上一时段的避让序号()
    {
        var rng = new Random(7);
        var prev = new GreetingPick("", "(・ω・)", GreetingSlot.Morning, 6);

        var pick = GreetingPolicy.Pick(new DateTime(2026, 12, 20, 20, 0, 0), null, prev, rng);

        Assert.Equal(GreetingSlot.Evening, pick.Slot);
        Assert.InRange(pick.LineIndex, 0, GreetingPolicy.LinesOf(GreetingSlot.Evening).Count - 1);
    }

    [Fact]
    public void 名字晚到重绘只改文案不换句不换表情()
    {
        var rng = new Random(3);
        var first = GreetingPolicy.Pick(new DateTime(2026, 12, 20, 12, 0, 0), null, null, rng);
        var guestText = first.Text;

        var withName = GreetingPolicy.Render(first, "小明");

        Assert.Equal(first.Slot, withName.Slot);
        Assert.Equal(first.LineIndex, withName.LineIndex);
        Assert.Equal(first.Face, withName.Face);
        Assert.NotEqual(guestText, withName.Text);
        Assert.Contains("小明", withName.Text);
        // 再渲染回无名字也还是同一句
        Assert.Equal(guestText, GreetingPolicy.Render(withName, null).Text);
    }

    [Fact]
    public void 抽到的表情来自当前时段的池子()
    {
        var rng = new Random(11);
        foreach (var slot in Enum.GetValues<GreetingSlot>())
        {
            var hour = slot switch
            {
                GreetingSlot.Morning => 8,
                GreetingSlot.Noon => 12,
                GreetingSlot.Afternoon => 15,
                GreetingSlot.Evening => 20,
                _ => 2,
            };
            var pick = GreetingPolicy.Pick(new DateTime(2026, 12, 20, hour, 0, 0), null, null, rng);
            Assert.Contains(pick.Face, GreetingPolicy.FacesOf(slot));
        }
    }

    // ---------------- 文案池完整性 ----------------

    [Fact]
    public void 每个时段都有基础问候加多条趣味文案且模板完整()
    {
        foreach (var slot in Enum.GetValues<GreetingSlot>())
        {
            var lines = GreetingPolicy.LinesOf(slot);
            Assert.True(lines.Count >= 5, $"{slot} 只有 {lines.Count} 条文案");

            for (var i = 0; i < lines.Count; i++)
            {
                Assert.Contains("{name}", lines[i].Template);
                Assert.DoesNotContain("{name}", lines[i].Guest);
                Assert.False(string.IsNullOrWhiteSpace(lines[i].Guest));
                Assert.False(string.IsNullOrWhiteSpace(GreetingPolicy.Render(new GreetingPick("", "", slot, i), "小明").Text));
            }

            Assert.NotEmpty(GreetingPolicy.FacesOf(slot));
        }
    }
}
