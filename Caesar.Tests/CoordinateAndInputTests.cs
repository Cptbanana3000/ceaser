using Caesar.App.Native;

namespace Caesar.Tests;

public class CoordinateAndInputTests
{
    [Fact]
    public void NormalizedToVirtualPixel_MapsSingleMonitorAccurately()
    {
        var bounds = new Win32Api.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var (cx, cy) = InputController.NormalizedToVirtualPixel(500, 500, bounds);
        Assert.InRange(cx, 959, 960);
        Assert.InRange(cy, 539, 540);

        var (lx, ly) = InputController.NormalizedToVirtualPixel(0, 0, bounds);
        Assert.Equal(0, lx);
        Assert.Equal(0, ly);

        var (rx, ry) = InputController.NormalizedToVirtualPixel(1000, 1000, bounds);
        Assert.Equal(1919, rx);
        Assert.Equal(1079, ry);
    }

    [Fact]
    public void NormalizedToVirtualPixel_HandlesNegativeMultiMonitorOffsets()
    {
        // Dual 1080p setup where left monitor spans -1920..0 and primary spans 0..1920.
        var bounds = new Win32Api.RECT { Left = -1920, Top = 0, Right = 1920, Bottom = 1080 };
        var (leftEdgeX, _) = InputController.NormalizedToVirtualPixel(0, 500, bounds);
        var (centerSeamX, _) = InputController.NormalizedToVirtualPixel(500, 500, bounds);
        var (rightEdgeX, _) = InputController.NormalizedToVirtualPixel(1000, 500, bounds);

        Assert.Equal(-1920, leftEdgeX);
        Assert.InRange(centerSeamX, -1, 0);
        Assert.Equal(1919, rightEdgeX);

        var (absLeft, _) = InputController.VirtualPixelToAbsolute65535(leftEdgeX, 540, bounds);
        var (absRight, _) = InputController.VirtualPixelToAbsolute65535(rightEdgeX, 540, bounds);
        Assert.Equal(0, absLeft);
        Assert.Equal(65535, absRight);
    }

    [Theory]
    [InlineData("ctrl", 0x11)]
    [InlineData("shift", 0x10)]
    [InlineData("alt", 0x12)]
    [InlineData("win", 0x5B)]
    [InlineData("enter", 0x0D)]
    [InlineData("esc", 0x1B)]
    [InlineData("a", 0x41)]
    [InlineData("f5", 0x74)]
    [InlineData("numpad1", 0x61)]
    [InlineData("numpad.", 0x6E)]
    public void TryParseVirtualKey_ParsesStandardAndBlenderShortcuts(string name, ushort expectedVk)
    {
        Assert.True(InputController.TryParseVirtualKey(name, out var vk));
        Assert.Equal(expectedVk, vk);
    }

    [Fact]
    public void TryParseVirtualKey_RejectsUnknownKeys()
    {
        Assert.False(InputController.TryParseVirtualKey("not_a_real_key_xyz", out _));
        Assert.False(InputController.TryParseVirtualKey("", out _));
    }
}
