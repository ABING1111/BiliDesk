using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>右栏操作栏: 100~125% 字号单行六列, 130% 起整条回退 3×2(位置稳定, 不按计数长度换行)。</summary>
public class PlayerInfoLayoutPolicyTests
{
    [Theory]
    [InlineData(85, 6, 1)]
    [InlineData(100, 6, 1)]
    [InlineData(110, 6, 1)]
    [InlineData(120, 6, 1)]
    [InlineData(125, 6, 1)]
    [InlineData(130, 3, 0)]
    [InlineData(140, 3, 0)]
    public void 字号档位决定列数与行数(int percent, int columns, int rows)
    {
        Assert.Equal(columns, PlayerInfoLayoutPolicy.Columns(percent));
        Assert.Equal(rows, PlayerInfoLayoutPolicy.Rows(percent));
    }

    [Fact]
    public void 越界档位按夹取后的百分比判定()
    {
        // 0 夹到 85(单行); 999 夹到 140(3×2)。
        Assert.True(PlayerInfoLayoutPolicy.UseSingleRow(0));
        Assert.Equal(PlayerInfoLayoutPolicy.SingleRowColumns, PlayerInfoLayoutPolicy.Columns(0));
        Assert.Equal(PlayerInfoLayoutPolicy.WrappedColumns, PlayerInfoLayoutPolicy.Columns(999));
    }
}
