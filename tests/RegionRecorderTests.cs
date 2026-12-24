using CropStage.Features.SizingFrame;
using Xunit;

namespace CropStage.Tests;

public class RegionRecorderTests
{
    [Fact]
    public void CropIsRelativeToTheMonitor()
    {
        var (box, width, height) = RegionRecorder.ComputeCrop(2000, 150, 400, 300, monitorLeftPx: 1920, monitorTopPx: 0);
        Assert.Equal((80, 150, 480, 450), (box.Left, box.Top, box.Right, box.Bottom));
        Assert.Equal((400, 300), (width, height));
    }

    [Fact]
    public void CropHandlesMonitorsLeftOfThePrimary()
    {
        var (box, _, _) = RegionRecorder.ComputeCrop(-1500, -200, 400, 300, monitorLeftPx: -1920, monitorTopPx: -300);
        Assert.Equal((420, 100), (box.Left, box.Top));
    }

    [Fact]
    public void OddDimensionsAreTrimmedToEven()
    {
        var (box, width, height) = RegionRecorder.ComputeCrop(10, 20, 401, 301, 0, 0);
        Assert.Equal((400, 300), (width, height));
        Assert.Equal((410, 320), (box.Right, box.Bottom));
    }

    [Fact]
    public void RegionTooSmallToEncodeIsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => RegionRecorder.ComputeCrop(0, 0, 1, 300, 0, 0));
    }

    [Fact]
    public void BitrateScalesWithAreaWithinLimits()
    {
        Assert.Equal(1_000_000u, RegionRecorder.ComputeBitrate(200, 200));
        Assert.Equal(6_144_000u, RegionRecorder.ComputeBitrate(1280, 800));
        Assert.Equal(20_000_000u, RegionRecorder.ComputeBitrate(3840, 2160));
    }
}
