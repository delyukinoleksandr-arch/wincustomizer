using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace WindowsCustomizer.Core.Widgets;

/// <summary>
/// Event-driven Windows System Media Transport Controls (SMTC) client.
/// Automatically tracks Spotify, YouTube, Chrome/Edge/Firefox, VLC, Apple Music, etc.
/// Exposes conditional Spotify "Like" support (Alt+Shift+B) only when Spotify is active.
/// </summary>
public sealed class MediaSessionService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private bool _started;
    private bool _disposed;
    private string _lastTrackKey = string.Empty;
    private byte[]? _cachedThumbBgra;
    private int _cachedThumbW, _cachedThumbH;

    public MediaSnapshot Current { get; private set; } = MediaSnapshot.Empty;
    public event EventHandler<MediaSnapshot>? MediaChanged;

    public async Task StartAsync()
    {
        if (_started || _disposed) return;
        _started = true;
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed) return;
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _manager.SessionsChanged += OnSessionsChanged;
            AttachSession(_manager.GetCurrentSession() ?? _manager.GetSessions().FirstOrDefault());
            await RefreshAsync();
        }
        catch { }
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        DetachSession();
        if (_manager is not null)
        {
            try
            {
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                _manager.SessionsChanged -= OnSessionsChanged;
            }
            catch { }
            _manager = null;
        }
        Current = MediaSnapshot.Empty;
        _lastTrackKey = string.Empty;
        _cachedThumbBgra = null;
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        AttachSession(sender.GetCurrentSession() ?? sender.GetSessions().FirstOrDefault());
        _ = RefreshAsync();
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (_currentSession is null)
        {
            AttachSession(sender.GetCurrentSession() ?? sender.GetSessions().FirstOrDefault());
        }
        _ = RefreshAsync();
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(_currentSession, session)) return;
        DetachSession();
        _currentSession = session;
        if (_currentSession is not null)
        {
            try
            {
                _currentSession.MediaPropertiesChanged += OnSessionMediaChanged;
                _currentSession.PlaybackInfoChanged += OnSessionPlaybackChanged;
            }
            catch { }
        }
    }

    private void DetachSession()
    {
        if (_currentSession is null) return;
        try
        {
            _currentSession.MediaPropertiesChanged -= OnSessionMediaChanged;
            _currentSession.PlaybackInfoChanged -= OnSessionPlaybackChanged;
        }
        catch { }
        _currentSession = null;
    }

    private void OnSessionMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
        _ = RefreshAsync();

    private void OnSessionPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) =>
        _ = RefreshAsync();

    public async Task RefreshAsync()
    {
        if (_disposed || !await _refreshLock.WaitAsync(0)) return;
        try
        {
            var session = _currentSession;
            if (session is null)
            {
                Current = MediaSnapshot.Empty;
                _lastTrackKey = string.Empty;
                _cachedThumbBgra = null;
                MediaChanged?.Invoke(this, Current);
                return;
            }

            string sourceId = session.SourceAppUserModelId ?? string.Empty;
            var props = await session.TryGetMediaPropertiesAsync();
            var info = session.GetPlaybackInfo();

            string title = props?.Title ?? string.Empty;
            string artist = props?.Artist ?? string.Empty;
            string album = props?.AlbumTitle ?? string.Empty;

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
            {
                Current = MediaSnapshot.Empty;
                MediaChanged?.Invoke(this, Current);
                return;
            }

            string trackKey = $"{sourceId}|{title}|{artist}";
            if (!string.Equals(trackKey, _lastTrackKey, StringComparison.Ordinal))
            {
                _lastTrackKey = trackKey;
                _cachedThumbBgra = null;
                _cachedThumbW = _cachedThumbH = 0;
                if (props?.Thumbnail is not null)
                {
                    var decoded = await DecodeThumbnailAsync(props.Thumbnail, maxSide: 128);
                    if (decoded is not null)
                    {
                        _cachedThumbBgra = decoded.Value.Bgra;
                        _cachedThumbW = decoded.Value.W;
                        _cachedThumbH = decoded.Value.H;
                    }
                }
            }

            bool isSpotify = sourceId.Contains("spotify", StringComparison.OrdinalIgnoreCase);
            bool isPlaying = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var ctrls = info?.Controls;

            Current = new MediaSnapshot
            {
                HasSession = true,
                Title = title,
                Artist = artist,
                Album = album,
                SourceAppId = sourceId,
                IsPlaying = isPlaying,
                IsSpotify = isSpotify,
                CanPlayPause = ctrls?.IsPlayPauseToggleEnabled == true || ctrls?.IsPlayEnabled == true || ctrls?.IsPauseEnabled == true,
                CanNext = ctrls?.IsNextEnabled == true,
                CanPrevious = ctrls?.IsPreviousEnabled == true,
                ThumbnailBgra = _cachedThumbBgra,
                ThumbnailWidth = _cachedThumbW,
                ThumbnailHeight = _cachedThumbH
            };
            MediaChanged?.Invoke(this, Current);
        }
        catch { }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TryTogglePlayPauseAsync();
        }
        catch { }
    }

    public async Task NextAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TrySkipNextAsync();
        }
        catch { }
    }

    public async Task PreviousAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TrySkipPreviousAsync();
        }
        catch { }
    }

    /// <summary>
    /// Triggers Spotify Desktop's built-in "Add to Liked Songs" shortcut (Alt+Shift+B)
    /// when Spotify is the active media source. Returns false if unavailable.
    /// </summary>
    public bool TryToggleSpotifyLike()
    {
        if (!Current.IsSpotify) return false;
        try
        {
            var spotifyProc = Process.GetProcessesByName("Spotify")
                .FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
            if (spotifyProc is null) return false;

            IntPtr prevHwnd = GetForegroundWindow();
            IntPtr target = spotifyProc.MainWindowHandle;
            if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
            SetForegroundWindow(target);
            Thread.Sleep(60);

            // Alt + Shift + B = Save/Like current track in Spotify Desktop
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            keybd_event(VK_SHIFT, 0, 0, UIntPtr.Zero);
            keybd_event(VK_B, 0, 0, UIntPtr.Zero);
            keybd_event(VK_B, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);

            Thread.Sleep(40);
            if (prevHwnd != IntPtr.Zero && prevHwnd != target)
                SetForegroundWindow(prevHwnd);
            return true;
        }
        catch { return false; }
    }

    private static async Task<(byte[] Bgra, int W, int H)?> DecodeThumbnailAsync(IRandomAccessStreamReference thumbRef, int maxSide)
    {
        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbRef.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint srcW = decoder.PixelWidth;
            uint srcH = decoder.PixelHeight;
            if (srcW == 0 || srcH == 0) return null;

            double scale = Math.Min(1.0, (double)maxSide / Math.Max(srcW, srcH));
            uint dstW = Math.Max(1, (uint)Math.Round(srcW * scale));
            uint dstH = Math.Max(1, (uint)Math.Round(srcH * scale));

            var transform = new BitmapTransform { ScaledWidth = dstW, ScaledHeight = dstH, InterpolationMode = BitmapInterpolationMode.Linear };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            return (data.DetachPixelData(), (int)dstW, (int)dstH);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _refreshLock.Dispose();
    }

    private const byte VK_MENU = 0x12;
    private const byte VK_SHIFT = 0x10;
    private const byte VK_B = 0x42;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
}
