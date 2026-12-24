using CropStage.Features.SizingFrame;
using Xunit;

namespace CropStage.Tests;

public class CpuUsageSamplerTests
{
    [Fact]
    public void CpuPercentIsAShareOfAllProcessors()
    {
        var percent = CpuUsageSampler.CpuPercent(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), processorCount: 4);
        Assert.Equal(12.5, percent, precision: 6);
    }
}
