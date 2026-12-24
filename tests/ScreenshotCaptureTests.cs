using System.IO;
using CropStage.Features.SizingFrame;
using Xunit;

namespace CropStage.Tests;

public class ScreenshotCaptureTests
{
    [Fact]
    public void ExtensionFollowsFormat()
    {
        Assert.Equal(".png", ScreenshotCapture.GetExtension(CaptureFormat.Png));
        Assert.Equal(".webp", ScreenshotCapture.GetExtension(CaptureFormat.Webp));
    }

    [Fact]
    public void TargetPathKeepsDotsInStem()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"crop-stage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            Assert.Equal(
                Path.Combine(tmp, "2026-12-24 10-00 Code README.md - crop-stage v1.2.mp4"),
                ScreenshotCapture.PrepareTargetPath(tmp, "2026-12-24 10-00 Code README.md - crop-stage v1.2", ".mp4"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void UntakenPathReturnedUnchanged()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"crop-stage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var path = Path.Combine(tmp, "frame.png");
            Assert.Equal(path, ScreenshotCapture.DisambiguatePath(path));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void TakenPathGetsSuffix()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"crop-stage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var taken = Path.Combine(tmp, "frame.png");
            File.WriteAllBytes(taken, Array.Empty<byte>());
            Assert.Equal(Path.Combine(tmp, "frame_1.png"), ScreenshotCapture.DisambiguatePath(taken));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void MultipleCollisionsIncrementSuffix()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"crop-stage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            File.WriteAllBytes(Path.Combine(tmp, "frame.png"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(tmp, "frame_1.png"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(tmp, "frame_2.png"), Array.Empty<byte>());
            Assert.Equal(Path.Combine(tmp, "frame_3.png"), ScreenshotCapture.DisambiguatePath(Path.Combine(tmp, "frame.png")));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
