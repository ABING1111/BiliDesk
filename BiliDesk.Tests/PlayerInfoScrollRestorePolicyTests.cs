using BiliDesk.Helpers;

namespace BiliDesk.Tests;

public class PlayerInfoScrollRestorePolicyTests
{
    [Fact]
    public void CanRestore_RequiresOriginalOffsetAndViewport()
    {
        Assert.False(PlayerInfoScrollRestorePolicy.CanRestore(699, 300, 400));
        Assert.True(PlayerInfoScrollRestorePolicy.CanRestore(700, 300, 400));
        Assert.True(PlayerInfoScrollRestorePolicy.CanRestore(900, 300, 400));
    }

    [Fact]
    public void CanRestore_AllowsHalfPixelLayoutRounding()
    {
        Assert.True(PlayerInfoScrollRestorePolicy.CanRestore(699.5, 300, 400));
        Assert.False(PlayerInfoScrollRestorePolicy.CanRestore(699.49, 300, 400));
    }

    [Fact]
    public void ClampOffset_PreservesValidDeepOffset()
    {
        Assert.Equal(1250, PlayerInfoScrollRestorePolicy.ClampOffset(1250, 2000, 500));
    }

    [Fact]
    public void ClampOffset_ShortNewContentStopsAtBottom()
    {
        Assert.Equal(300, PlayerInfoScrollRestorePolicy.ClampOffset(1250, 800, 500));
        Assert.Equal(0, PlayerInfoScrollRestorePolicy.ClampOffset(1250, 100, 500));
    }

    [Fact]
    public void RequiredExtentHeight_NormalizesInvalidInputs()
    {
        Assert.Equal(0, PlayerInfoScrollRestorePolicy.RequiredExtentHeight(-1, -2));
        Assert.Equal(400, PlayerInfoScrollRestorePolicy.RequiredExtentHeight(0, 400));
    }
}
