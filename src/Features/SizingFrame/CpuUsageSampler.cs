using System.Diagnostics;

namespace CropStage.Features.SizingFrame;

/// <summary>
/// Samples this process's CPU load once a second on a background thread, as a share of all logical
/// processors: the figure Task Manager's CPU column shows for a process.
/// </summary>
internal sealed class CpuUsageSampler : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly Action<double> _onSample;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;

    /// <param name="onSample">Receives the load over the last interval, in percent.</param>
    public CpuUsageSampler(Action<double> onSample)
    {
        _onSample = onSample;
        _ = Task.Run(RunAsync);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
    }

    internal static double CpuPercent(TimeSpan cpuTime, TimeSpan wallTime, int processorCount) =>
        cpuTime.TotalMilliseconds / (wallTime.TotalMilliseconds * processorCount) * 100;

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            using var process = Process.GetCurrentProcess();
            var lastCpu = process.TotalProcessorTime;
            var lastWall = Stopwatch.GetTimestamp();
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var wall = Stopwatch.GetTimestamp();
                var percent = CpuPercent(cpu - lastCpu, Stopwatch.GetElapsedTime(lastWall, wall), Environment.ProcessorCount);
                lastCpu = cpu;
                lastWall = wall;
                if (!_stop.IsCancellationRequested) _onSample(percent);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Error($"CPU usage sampling stopped: {ex}");
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
