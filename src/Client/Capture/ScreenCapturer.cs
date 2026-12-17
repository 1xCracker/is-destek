using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Client.Capture;

/// <summary>A desktop-attached monitor as reported by DXGI_OUTPUT_DESC.</summary>
/// <param name="Index">Flattened index across all adapters (the value passed to <see cref="ScreenCapturer"/>).</param>
/// <param name="DeviceName">GDI device name, e.g. \\.\DISPLAY1.</param>
/// <param name="Bounds">Physical-pixel bounds in virtual-desktop coordinates.</param>
public sealed record MonitorInfo(int Index, string DeviceName, Rectangle Bounds, ModeRotation Rotation);

/// <summary>
/// Captures one monitor with DXGI Desktop Duplication. Frames are 32bpp BGRA bitmaps in the
/// monitor's physical pixels; dirty rectangles are in the same frame-local coordinates.
/// When duplication is lost (DXGI_ERROR_ACCESS_LOST: mode change, secure desktop, UAC prompt,
/// fullscreen switch) the duplication is recreated on the next call.
/// </summary>
public sealed class ScreenCapturer : ICaptureSource
{
    private static readonly FeatureLevel[] FeatureLevels =
        { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };

    private IDXGIAdapter1? _adapter;
    private IDXGIOutput1? _output;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private int _width, _height;
    private bool _disposed;

    /// <summary>Monitor bounds in virtual-desktop physical pixels (from DXGI_OUTPUT_DESC).</summary>
    public Rectangle MonitorBounds { get; private set; }

    /// <summary>
    /// False after DXGI_ERROR_ACCESS_LOST or a failed recreation. Each <see cref="TryCaptureFrame"/>
    /// call then makes exactly one recreation attempt; callers back off between calls
    /// (see <see cref="CaptureLoop.UnavailableBackoff"/>).
    /// </summary>
    public bool IsDuplicationAvailable => _duplication is not null;

    /// <summary>Monitor rotation (from DXGI_OUTPUT_DESC). Frames are not de-rotated.</summary>
    public ModeRotation Rotation { get; private set; }

    public ScreenCapturer(int monitorIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(monitorIndex);
        try
        {
            (_adapter, _output) = FindOutput(monitorIndex)
                ?? throw new ArgumentOutOfRangeException(nameof(monitorIndex), "No desktop-attached monitor with this index.");
            D3D11.D3D11CreateDevice(_adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                FeatureLevels, out _device, out _context).CheckError();
            CreateDuplication();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Lists desktop-attached monitors in the order used by the constructor's index.</summary>
    public static IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var list = new List<MonitorInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var d = output.Description;
                        if (d.AttachedToDesktop)
                            list.Add(new MonitorInfo(list.Count, d.DeviceName, ToRectangle(d.DesktopCoordinates), d.Rotation));
                    }
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for a new desktop image. Returns true with a
    /// fresh bitmap (caller owns and disposes it) and the changed regions (dirty + move
    /// destinations). Returns false with a null frame on timeout, pointer-only updates, or
    /// when duplication was lost and is being recreated.
    /// </summary>
    public bool TryCaptureFrame(out Bitmap? frame, out Rectangle[] dirtyRects, int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        frame = null;
        dirtyRects = Array.Empty<Rectangle>();

        if (_duplication is null && !TryRecreateDuplication())
            return false;

        Result result = _duplication!.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
            return false;
        if (result == Vortice.DXGI.ResultCode.AccessLost)
        {
            resource?.Dispose();
            ReleaseDuplication(); // recreated by the next call, after the caller's back-off
            return false;
        }
        result.CheckError();

        try
        {
            if (info.LastPresentTime == 0)
                return false; // only the pointer moved; desktop image unchanged

            dirtyRects = ReadChangedRects(info.TotalMetadataBufferSize);
            using (var texture = resource!.QueryInterface<ID3D11Texture2D>())
                _context!.CopyResource(_staging!, texture);
            frame = CopyStagingToBitmap();
            return true;
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }
    }

    private Rectangle[] ReadChangedRects(uint metadataSize)
    {
        if (metadataSize == 0)
            return Array.Empty<Rectangle>();

        var rects = new List<Rectangle>();
        var moves = new OutduplMoveRect[metadataSize / Unsafe.SizeOf<OutduplMoveRect>() + 1];
        _duplication!.GetFrameMoveRects((uint)(moves.Length * Unsafe.SizeOf<OutduplMoveRect>()), moves, out uint moveBytes).CheckError();
        for (int i = 0; i < moveBytes / Unsafe.SizeOf<OutduplMoveRect>(); i++)
            rects.Add(ToRectangle(moves[i].DestinationRect));

        var dirty = new RawRect[metadataSize / Unsafe.SizeOf<RawRect>() + 1];
        _duplication.GetFrameDirtyRects((uint)(dirty.Length * Unsafe.SizeOf<RawRect>()), dirty, out uint dirtyBytes).CheckError();
        for (int i = 0; i < dirtyBytes / Unsafe.SizeOf<RawRect>(); i++)
            rects.Add(ToRectangle(dirty[i]));

        return rects.ToArray();
    }

    private unsafe Bitmap CopyStagingToBitmap()
    {
        var mapped = _context!.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var bmp = new Bitmap(_width, _height, PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, _width, _height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                long rowBytes = _width * 4L;
                for (int y = 0; y < _height; y++)
                {
                    Buffer.MemoryCopy(
                        (byte*)mapped.DataPointer + (long)y * mapped.RowPitch,
                        (byte*)data.Scan0 + (long)y * data.Stride,
                        data.Stride, rowBytes);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
        finally { _context.Unmap(_staging!, 0); }
    }

    private static (IDXGIAdapter1, IDXGIOutput1)? FindOutput(int monitorIndex)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        int seen = 0;
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                if (output.Description.AttachedToDesktop && seen++ == monitorIndex)
                {
                    var output1 = output.QueryInterface<IDXGIOutput1>();
                    output.Dispose();
                    return (adapter, output1);
                }
                output.Dispose();
            }
            adapter.Dispose();
        }
        return null;
    }

    private void CreateDuplication()
    {
        var desc = _output!.Description;
        MonitorBounds = ToRectangle(desc.DesktopCoordinates);
        Rotation = desc.Rotation;

        _duplication = _output.DuplicateOutput(_device!);
        var mode = _duplication.Description.ModeDescription;
        if (_staging is null || _width != (int)mode.Width || _height != (int)mode.Height)
        {
            _staging?.Dispose();
            _width = (int)mode.Width;
            _height = (int)mode.Height;
            _staging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = mode.Width,
                Height = mode.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
        }
    }

    /// <summary>
    /// DuplicateOutput fails with E_ACCESSDENIED while the secure desktop (UAC, lock screen)
    /// is shown; keep the duplication null and retry on the next capture call.
    /// </summary>
    private bool TryRecreateDuplication()
    {
        try
        {
            CreateDuplication();
            return true;
        }
        catch (SharpGenException)
        {
            ReleaseDuplication();
            return false;
        }
    }

    private void ReleaseDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
    }

    private static Rectangle ToRectangle(RawRect r) => Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDuplication();
        _staging?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _output?.Dispose();
        _adapter?.Dispose();
    }
}
