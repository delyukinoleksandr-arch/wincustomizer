using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WindowsCustomizer.App.Widgets;

/// <summary>
/// Decodes PNG/JPG/WEBP/BMP/GIF images into premultiplied BGRA byte buffers capped for tiny RAM usage.
/// Supports multi-frame animated GIFs smoothly.
/// </summary>
public sealed class ImageFrameProvider : IDisposable
{
    public sealed record Frame(byte[] Bgra, int Width, int Height, int DelayMs);

    private readonly List<Frame> _frames = new();
    private int _frameIndex;
    private long _lastSwitchMs;
    private string? _loadedPath;

    public bool HasImage => _frames.Count > 0;
    public bool IsAnimated => _frames.Count > 1;
    public Frame? CurrentFrame => _frames.Count > 0 ? _frames[_frameIndex % _frames.Count] : null;

    public async Task LoadAsync(string? path, int maxSide = 320)
    {
        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) && _frames.Count > 0)
            return;

        Clear();
        _loadedPath = path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using IRandomAccessStream stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);

            uint count = Math.Min(decoder.FrameCount, 48u);
            for (uint i = 0; i < count; i++)
            {
                var frame = count == 1 ? null : await decoder.GetFrameAsync(i);
                uint srcW = frame?.PixelWidth ?? decoder.PixelWidth;
                uint srcH = frame?.PixelHeight ?? decoder.PixelHeight;
                if (srcW == 0 || srcH == 0) continue;

                double scale = Math.Min(1.0, (double)maxSide / Math.Max(srcW, srcH));
                uint dstW = Math.Max(1, (uint)Math.Round(srcW * scale));
                uint dstH = Math.Max(1, (uint)Math.Round(srcH * scale));

                var transform = new BitmapTransform
                {
                    ScaledWidth = dstW,
                    ScaledHeight = dstH,
                    InterpolationMode = BitmapInterpolationMode.Linear
                };

                PixelDataProvider data = frame is not null
                    ? await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage)
                    : await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);

                int delayMs = 90;
                if (count > 1 && frame is not null)
                {
                    try
                    {
                        var props = await frame.BitmapProperties.GetPropertiesAsync(["/grctlext/Delay"]);
                        if (props.TryGetValue("/grctlext/Delay", out var dv) && dv.Value is ushort ds && ds > 0)
                            delayMs = Math.Clamp(ds * 10, 30, 1000);
                    }
                    catch { }
                }

                _frames.Add(new Frame(data.DetachPixelData(), (int)dstW, (int)dstH, delayMs));
            }
            _frameIndex = 0;
            _lastSwitchMs = Environment.TickCount64;
        }
        catch { Clear(); }
    }

    public bool AdvanceIfNeeded()
    {
        if (_frames.Count <= 1) return false;
        long now = Environment.TickCount64;
        if (now - _lastSwitchMs >= _frames[_frameIndex].DelayMs)
        {
            _frameIndex = (_frameIndex + 1) % _frames.Count;
            _lastSwitchMs = now;
            return true;
        }
        return false;
    }

    public void Clear()
    {
        _frames.Clear();
        _frameIndex = 0;
        _loadedPath = null;
    }

    public void Dispose() => Clear();
}

/// <summary>
/// Muted looping video frame provider using native WinRT MediaPlayer FrameServer +
/// a compact D3D11 staging texture for zero-allocation BGRA readback.
/// Supports MP4/WMV/MOV/WEBM/AVI with rounded corners and glass overlays.
/// </summary>
public sealed class VideoFrameProvider : IDisposable
{
    private MediaPlayer? _player;
    private IDirect3DSurface? _winrtSurface;
    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IntPtr _renderTex;
    private IntPtr _stagingTex;
    private int _texW, _texH;

    private readonly object _lock = new();
    private byte[]? _frameBgra;
    private int _frameW, _frameH;
    private string? _loadedPath;
    private bool _dirty;
    private bool _disposed;
    private long _lastCopyMs;
    private int _copyBusy;

    public bool HasVideo => _frameBgra is not null && _frameW > 0 && _frameH > 0;
    public event EventHandler? FrameReady;

    public void Load(string? path, int targetW = 304, int targetH = 172)
    {
        if (_disposed) return;
        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) && _player is not null)
            return;

        Stop();
        _loadedPath = path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        try
        {
            _texW = Math.Clamp(targetW, 64, 320);
            _texH = Math.Clamp(targetH, 64, 240);

            if (!CreateD3DResources(_texW, _texH))
            {
                Stop();
                return;
            }

            _player = new MediaPlayer
            {
                IsMuted = true,
                IsLoopingEnabled = true,
                AutoPlay = true,
                IsVideoFrameServerEnabled = true
            };
            _player.VideoFrameAvailable += OnVideoFrameAvailable;
            _player.Source = MediaSource.CreateFromUri(new Uri(path));
            _player.Play();
        }
        catch { Stop(); }
    }

    private unsafe bool CreateD3DResources(int w, int h)
    {
        // D3D_DRIVER_TYPE_HARDWARE = 1, D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20, D3D11_SDK_VERSION = 7
        int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out _d3dDevice, out _, out _d3dContext);
        if (hr < 0 || _d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero) return false;

        // ID3D11Device::CreateTexture2D is vtable slot 5
        var createTex = Marshal.GetDelegateForFunctionPointer<CreateTexture2DDelegate>((*(IntPtr**) _d3dDevice)[5]);

        var rtDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
            SampleDescCount = 1, SampleDescQuality = 0,
            Usage = 0, // D3D11_USAGE_DEFAULT
            BindFlags = 0x28, // SHADER_RESOURCE (0x08) | RENDER_TARGET (0x20)
            CPUAccessFlags = 0, MiscFlags = 0
        };
        hr = createTex(_d3dDevice, ref rtDesc, IntPtr.Zero, out _renderTex);
        if (hr < 0 || _renderTex == IntPtr.Zero) return false;

        var stDesc = rtDesc;
        stDesc.Usage = 3; // D3D11_USAGE_STAGING
        stDesc.BindFlags = 0;
        stDesc.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
        hr = createTex(_d3dDevice, ref stDesc, IntPtr.Zero, out _stagingTex);
        if (hr < 0 || _stagingTex == IntPtr.Zero) return false;

        Guid dxgiSurfGuid = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
        hr = Marshal.QueryInterface(_renderTex, ref dxgiSurfGuid, out IntPtr dxgiSurfPtr);
        if (hr < 0 || dxgiSurfPtr == IntPtr.Zero) return false;

        try
        {
            hr = CreateDirect3D11SurfaceFromDXGISurface(dxgiSurfPtr, out IntPtr inspectablePtr);
            if (hr < 0 || inspectablePtr == IntPtr.Zero) return false;
            try
            {
                _winrtSurface = WinRT.MarshalInterface<IDirect3DSurface>.FromAbi(inspectablePtr);
            }
            finally
            {
                Marshal.Release(inspectablePtr);
            }
        }
        finally
        {
            Marshal.Release(dxgiSurfPtr);
        }

        return _winrtSurface is not null;
    }

    private unsafe void OnVideoFrameAvailable(MediaPlayer sender, object args)
    {
        if (_disposed || _winrtSurface is null || _d3dContext == IntPtr.Zero || _stagingTex == IntPtr.Zero || _renderTex == IntPtr.Zero) return;
        long now = Environment.TickCount64;
        if (now - _lastCopyMs < 48) return; // ~20 fps cap
        if (Interlocked.CompareExchange(ref _copyBusy, 1, 0) != 0) return;

        try
        {
            _lastCopyMs = now;
            sender.CopyFrameToVideoSurface(_winrtSurface);

            IntPtr* ctxVtbl = *(IntPtr**)_d3dContext;
            var copyResource = Marshal.GetDelegateForFunctionPointer<CopyResourceDelegate>(ctxVtbl[47]);
            var map = Marshal.GetDelegateForFunctionPointer<MapDelegate>(ctxVtbl[14]);
            var unmap = Marshal.GetDelegateForFunctionPointer<UnmapDelegate>(ctxVtbl[15]);

            copyResource(_d3dContext, _stagingTex, _renderTex);

            if (map(_d3dContext, _stagingTex, 0, 1 /* D3D11_MAP_READ */, 0, out var mapped) >= 0 && mapped.pData != IntPtr.Zero)
            {
                try
                {
                    int w = _texW, h = _texH;
                    int rowBytes = w * 4;
                    int needed = rowBytes * h;
                    lock (_lock)
                    {
                        if (_frameBgra is null || _frameBgra.Length != needed)
                            _frameBgra = new byte[needed];
                        for (int y = 0; y < h; y++)
                        {
                            Marshal.Copy(IntPtr.Add(mapped.pData, y * (int)mapped.RowPitch), _frameBgra, y * rowBytes, rowBytes);
                            // Ensure opaque alpha for premultiplied GDI+ composition
                            int baseIdx = y * rowBytes;
                            for (int x = 3; x < rowBytes; x += 4) _frameBgra[baseIdx + x] = 255;
                        }
                        _frameW = w;
                        _frameH = h;
                        _dirty = true;
                    }
                    FrameReady?.Invoke(this, EventArgs.Empty);
                }
                finally
                {
                    unmap(_d3dContext, _stagingTex, 0);
                }
            }
        }
        catch { }
        finally
        {
            Volatile.Write(ref _copyBusy, 0);
        }
    }

    public (byte[]? Bgra, int W, int H, bool IsNew) GetLatestFrame()
    {
        lock (_lock)
        {
            bool wasNew = _dirty;
            _dirty = false;
            return (_frameBgra, _frameW, _frameH, wasNew);
        }
    }

    public void Stop()
    {
        if (_player is not null)
        {
            try
            {
                _player.VideoFrameAvailable -= OnVideoFrameAvailable;
                _player.Pause();
                _player.Source = null;
                _player.Dispose();
            }
            catch { }
            _player = null;
        }
        _winrtSurface = null;
        if (_stagingTex != IntPtr.Zero) { Marshal.Release(_stagingTex); _stagingTex = IntPtr.Zero; }
        if (_renderTex != IntPtr.Zero) { Marshal.Release(_renderTex); _renderTex = IntPtr.Zero; }
        if (_d3dContext != IntPtr.Zero) { Marshal.Release(_d3dContext); _d3dContext = IntPtr.Zero; }
        if (_d3dDevice != IntPtr.Zero) { Marshal.Release(_d3dDevice); _d3dDevice = IntPtr.Zero; }
        lock (_lock)
        {
            _frameBgra = null;
            _frameW = _frameH = 0;
            _dirty = false;
        }
        _loadedPath = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleDescCount, SampleDescQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch, DepthPitch;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(IntPtr device, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr texture);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDelegate(IntPtr context, IntPtr dst, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(IntPtr context, IntPtr resource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(IntPtr context, IntPtr resource, uint subresource);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr pAdapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint featureLevelsCount, uint sdkVersion, out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);
}
