using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage.Streams;

namespace CropStage.Features.SizingFrame;

/// <summary>
/// Records a screen rectangle to an H.264 MP4. Windows.Graphics.Capture streams the monitor that
/// holds the rectangle, each frame is cropped on the GPU into a texture of its own, and a
/// <see cref="MediaTranscoder"/> pulls those textures from a <see cref="MediaStreamSource"/>.
/// The capture delivers a frame only when the monitor's content changes, so the file has a
/// variable frame rate.
/// </summary>
internal sealed class RegionRecorder
{
    public const string Extension = ".mp4";

    private const int NominalFrameRate = 60;
    private const int QueueCapacity = 8;
    private const double BitsPerPixelPerFrame = 0.1;
    private const uint MinBitrate = 1_000_000;
    private const uint MaxBitrate = 20_000_000;

    // Frames closer together than this are dropped. It sits below a 60 Hz frame time, so a 60 Hz
    // display keeps every frame while a 120–240 Hz display is thinned to roughly 60–80 fps.
    private static readonly TimeSpan MinFrameInterval = TimeSpan.FromMilliseconds(12.5);

    // Guards every field below that both capture threads and Stop touch, and the D3D device's use
    // by the capture thread: ReleaseResources sets _stopRequested under it before disposing.
    private readonly object _gate = new();
    private readonly BlockingCollection<(ID3D11Texture2D Texture, TimeSpan Timestamp)> _frames = new(QueueCapacity);
    private readonly Box _cropBox;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private ID3D11Multithread _multithread = null!;
    private IDirect3DDevice _direct3DDevice = null!;
    private GraphicsCaptureItem _item = null!;
    private Direct3D11CaptureFramePool _framePool = null!;
    private GraphicsCaptureSession _session = null!;
    private FileStream _file = null!;
    private IRandomAccessStream _stream = null!;
    // Held for the transcode's lifetime so their event subscriptions stay alive.
    private MediaStreamSource _source = null!;
    private MediaTranscoder _transcoder = null!;

    private TimeSpan? _firstFrameTime;
    private TimeSpan _lastFrameTime;
    // The newest cropped frame, sent again at Stop so the clip runs until Stop was pressed even when
    // the screen stopped changing earlier.
    private ID3D11Texture2D? _lastTexture;
    private bool _stopRequested;
    private Exception? _fault;
    private int _frameCount;
    private int _droppedFrames;

    public string FilePath { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Completes once the MP4 is finalized; faults (and deletes the file) if recording failed.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    private RegionRecorder(Box cropBox, int width, int height, string filePath)
    {
        _cropBox = cropBox;
        Width = width;
        Height = height;
        FilePath = filePath;
    }

    /// <summary>
    /// Starts recording the given rectangle (physical virtual-screen pixels) into a new file at
    /// <paramref name="filePath"/>. Odd dimensions are trimmed by one pixel, since H.264 needs even ones.
    /// The rectangle must lie on a single monitor.
    /// </summary>
    public static async Task<RegionRecorder> StartAsync(int leftPx, int topPx, int widthPx, int heightPx, string filePath)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Screen capture isn't supported on this system");

        var (monitor, monitorBounds) = FindMonitor(leftPx, topPx, widthPx, heightPx);
        var (cropBox, width, height) = ComputeCrop(leftPx, topPx, widthPx, heightPx, monitorBounds.Left, monitorBounds.Top);

        var recorder = new RegionRecorder(cropBox, width, height, filePath);
        try
        {
            recorder.CreateCapture(monitor);
            var prepared = await recorder.PrepareTranscodeAsync();
            recorder.Completion = recorder.RunAsync(prepared);
        }
        catch
        {
            recorder.ReleaseResources();
            TryDelete(filePath);
            throw;
        }
        return recorder;
    }

    /// <summary>Ends the recording. The file is finalized asynchronously; await <see cref="Completion"/>.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopRequested) return;
            _stopRequested = true;
            if (_lastTexture != null && _firstFrameTime is { } first)
            {
                var stopTime = Stopwatch.GetElapsedTime(0);
                if (stopTime > _lastFrameTime && _frames.TryAdd((_lastTexture, stopTime - first)))
                    _lastTexture = null;
            }
            _frames.CompleteAdding();
        }
    }

    internal static uint ComputeBitrate(int width, int height) =>
        (uint)Math.Clamp(width * (double)height * NominalFrameRate * BitsPerPixelPerFrame, MinBitrate, MaxBitrate);

    /// <summary>
    /// Maps the rectangle into the monitor's capture texture and trims odd dimensions to even ones.
    /// </summary>
    internal static (Box CropBox, int Width, int Height) ComputeCrop(
        int leftPx, int topPx, int widthPx, int heightPx, int monitorLeftPx, int monitorTopPx)
    {
        var width = widthPx & ~1;
        var height = heightPx & ~1;
        if (width < 2 || height < 2)
            throw new InvalidOperationException($"The frame is too small to record ({widthPx}×{heightPx})");
        var x = leftPx - monitorLeftPx;
        var y = topPx - monitorTopPx;
        return (new Box(x, y, 0, x + width, y + height, 1), width, height);
    }

    private void CreateCapture(IntPtr monitor)
    {
        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels, out ID3D11Device device, out ID3D11DeviceContext context)
            .CheckError();
        _device = device;
        _context = context;
        // The encoder runs on Media Foundation's threads against the same device.
        _multithread = _device.QueryInterface<ID3D11Multithread>();
        _multithread.SetMultithreadProtected(true);
        _direct3DDevice = CaptureInterop.CreateDirect3DDevice(_device);

        _item = CaptureInterop.CreateItemForMonitor(monitor);
        _item.Closed += OnItemClosed;
        // Free-threaded: the tray app's UI thread has no DispatcherQueue for the regular pool.
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _direct3DDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
        _session = _framePool.CreateCaptureSession(_item);
        // Screenshots don't include the cursor either.
        _session.IsCursorCaptureEnabled = false;
        // Win32 apps may drop the yellow capture outline without asking for consent.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            _session.IsBorderRequired = false;
    }

    private async Task<PrepareTranscodeResult> PrepareTranscodeAsync()
    {
        _file = new FileStream(FilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        _stream = _file.AsRandomAccessStream();

        var input = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)Width, (uint)Height);
        _source = new MediaStreamSource(new VideoStreamDescriptor(input)) { BufferTime = TimeSpan.Zero };
        _source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        _source.SampleRequested += OnSampleRequested;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Audio = null;
        var video = profile.Video;
        video.Width = (uint)Width;
        video.Height = (uint)Height;
        video.Bitrate = ComputeBitrate(Width, Height);
        video.FrameRate.Numerator = NominalFrameRate;
        video.FrameRate.Denominator = 1;
        video.PixelAspectRatio.Numerator = 1;
        video.PixelAspectRatio.Denominator = 1;

        // Software encoding. On an RTX 3050 the hardware encoder stalled mid-recording: one 6 s clip
        // encoded 52 frames and dropped 243 because the encoder stopped taking samples. It also
        // rejects this profile with MF_E_TRANSFORM_TYPE_NOT_SET; one built from an empty
        // MediaEncodingProfile prepares.
        _transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
        var prepared = await _transcoder.PrepareMediaStreamSourceTranscodeAsync(_source, _stream, profile);
        if (!prepared.CanTranscode)
            throw new InvalidOperationException($"The video encoder can't record this region ({prepared.FailureReason})");

        _framePool.FrameArrived += OnFrameArrived;
        _session.StartCapture();
        return prepared;
    }

    private async Task RunAsync(PrepareTranscodeResult prepared)
    {
        Exception? error = null;
        try
        {
            await prepared.TranscodeAsync().AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        lock (_gate) error ??= _fault;
        ReleaseResources();

        if (error != null)
        {
            TryDelete(FilePath);
            ExceptionDispatchInfo.Throw(error);
        }
        Logger.Info($"Recording finalized: {_frameCount} frames encoded, {_droppedFrames} dropped while the encoder was busy");
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            lock (_gate)
            {
                if (_stopRequested) return;
                using var frame = sender.TryGetNextFrame();
                if (frame == null) return;

                var time = frame.SystemRelativeTime;
                if (_firstFrameTime is null)
                    _firstFrameTime = time;
                else if (time - _lastFrameTime < MinFrameInterval)
                    return;

                var size = frame.ContentSize;
                if (_cropBox.Right > size.Width || _cropBox.Bottom > size.Height)
                    throw new InvalidOperationException("The monitor's resolution changed during recording");

                ID3D11Texture2D cropped;
                using (var surface = frame.Surface)
                using (var source = CaptureInterop.GetTexture(surface))
                    cropped = Crop(source);

                _lastFrameTime = time;
                Enqueue(cropped, time - _firstFrameTime.Value);
            }
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
    }

    private ID3D11Texture2D Crop(ID3D11Texture2D source)
    {
        var description = new Texture2DDescription(
            Format.B8G8R8A8_UNorm, (uint)Width, (uint)Height, arraySize: 1, mipLevels: 1,
            BindFlags.ShaderResource | BindFlags.RenderTarget);
        var target = _device.CreateTexture2D(description);
        _multithread.Enter();
        try { _context.CopySubresourceRegion(target, 0, 0, 0, 0, source, 0, _cropBox); }
        finally { _multithread.Leave(); }
        return target;
    }

    private void Enqueue(ID3D11Texture2D texture, TimeSpan timestamp)
    {
        _lastTexture?.Dispose();
        texture.AddRef();
        _lastTexture = new ID3D11Texture2D(texture.NativePointer);

        if (_frames.TryAdd((texture, timestamp)))
        {
            _frameCount++;
        }
        else
        {
            texture.Dispose();
            _droppedFrames++;
        }
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        try
        {
            // Blocks until a frame arrives; returns false once Stop has run and the queue is drained,
            // and a null sample tells the transcoder the stream ended.
            if (!_frames.TryTake(out var frame, Timeout.Infinite))
            {
                args.Request.Sample = null;
                return;
            }
            using (frame.Texture)
            using (var surface = CaptureInterop.CreateDirect3DSurface(frame.Texture))
                args.Request.Sample = MediaStreamSample.CreateFromDirect3D11Surface(surface, frame.Timestamp);
        }
        catch (Exception ex)
        {
            Fault(ex);
            args.Request.Sample = null;
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args) =>
        Fault(new InvalidOperationException("The monitor being recorded was disconnected"));

    private void Fault(Exception ex)
    {
        lock (_gate)
        {
            _fault ??= ex;
            if (_stopRequested) return;
            _stopRequested = true;
            _frames.CompleteAdding();
        }
    }

    private void ReleaseResources()
    {
        lock (_gate)
        {
            _stopRequested = true;
            if (!_frames.IsAddingCompleted) _frames.CompleteAdding();
        }
        // Each native object holds its handler's delegate, which holds this recorder, which holds
        // the native object back: a cycle the GC can't collect. A handler left attached keeps the
        // recorder and its whole Media Foundation pipeline alive for the life of the process.
        if (_item != null) _item.Closed -= OnItemClosed;
        if (_source != null) _source.SampleRequested -= OnSampleRequested;
        if (_framePool != null) _framePool.FrameArrived -= OnFrameArrived;
        _session?.Dispose();
        _framePool?.Dispose();
        while (_frames.TryTake(out var frame)) frame.Texture.Dispose();
        _lastTexture?.Dispose();
        _lastTexture = null;
        _stream?.Dispose();
        _file?.Dispose();
        _direct3DDevice?.Dispose();
        _multithread?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not delete incomplete recording '{path}': {ex.Message}");
        }
    }

    private static (IntPtr Monitor, RECT Bounds) FindMonitor(int leftPx, int topPx, int widthPx, int heightPx)
    {
        var rect = new RECT { Left = leftPx, Top = topPx, Right = leftPx + widthPx, Bottom = topPx + heightPx };
        var monitor = MonitorFromRect(ref rect, MONITOR_DEFAULTTONULL);
        if (monitor == IntPtr.Zero)
            throw new InvalidOperationException("The frame isn't on any monitor");
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            throw new Win32Exception();
        var b = info.rcMonitor;
        if (rect.Left < b.Left || rect.Top < b.Top || rect.Right > b.Right || rect.Bottom > b.Bottom)
            throw new InvalidOperationException("The frame spans two monitors; move it onto one to record");
        return (monitor, b);
    }

    private const uint MONITOR_DEFAULTTONULL = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
