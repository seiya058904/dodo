using System.Buffers;
using System.Runtime.Intrinsics;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PaperTodo;

/// <summary>
/// One-shot local desktop capture for layered material surfaces. A capture exists only long enough
/// to publish one immutable frame; there is no polling loop, motion wake-up, or change detection.
/// </summary>
internal sealed class DesktopBackgroundCapture : IDisposable
{
    internal const uint CaptureRasterOperation = 0x00CC0020; // SRCCOPY, never CAPTUREBLT.
    internal sealed record Region(int OffsetX, int OffsetY, int Width, int Height, int Padding);

    internal sealed class Frame
    {
        internal BackgroundCaptureLayout.Scene Layout { get; }
        internal BitmapSource Bitmap { get; }
        internal bool PreBlurred { get; }

        internal Frame(BackgroundCaptureLayout.Scene layout, BitmapSource bitmap, bool preBlurred = false)
        {
            Layout = layout;
            Bitmap = bitmap;
            PreBlurred = preBlurred;
        }

        // Kept for focused raster tests; BitmapSource copies the supplied pixels immediately.
        internal Frame(BackgroundCaptureLayout.Scene layout, byte[] pixels)
            : this(layout, CreateBitmap(layout.PixelWidth, layout.PixelHeight, pixels), false)
        {
        }

    }

    internal sealed record Snapshot(BackgroundCaptureLayout.Scene Layout, BitmapSource Bitmap, bool PreBlurred);

    private readonly IntPtr _hwnd;
    private readonly WindowExclusion _exclusion;
    private readonly Dispatcher _dispatcher;
    private readonly Action<Exception> _failed;
    private readonly Action? _frameReady;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Task _captureTask;
    private readonly object _gate = new();
    private Frame? _latest;
    private int _disposed;

    internal IntPtr WindowHandle => _hwnd;
    internal bool IsStopped => Volatile.Read(ref _disposed) != 0;
    internal Task Completion => _captureTask;

    internal DesktopBackgroundCapture(
        IntPtr hwnd,
        Region region,
        Dispatcher dispatcher,
        Action<Exception> failed,
        Action? frameReady = null)
    {
        _exclusion = new WindowExclusion(hwnd);
        _hwnd = hwnd;
        _dispatcher = dispatcher;
        _failed = failed;
        _frameReady = frameReady;
        _captureTask = Task.Run(() => CaptureOnce(region, _cancel.Token));
    }

    internal Frame? TakeLatest()
    {
        lock (_gate)
        {
            var frame = _latest;
            _latest = null;
            return frame;
        }
    }

    private void CaptureOnce(Region region, CancellationToken token)
    {
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        Exception? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            DwmFlush();
            if (!TryGetBounds(_hwnd, out var window) || IsIconic(_hwnd) || !IsWindowVisible(_hwnd))
                return;
            if (!GetWindowDisplayAffinity(_hwnd, out var affinity) || affinity != 0x11)
                throw new InvalidOperationException("Background exclusion changed before the static snapshot.");

            var layout = BackgroundCaptureLayout.Create(window, region, DesktopBounds);
            if (layout == null) return;
            using var surface = new CaptureSurface();
            surface.Capture(layout.Bounds, layout.PixelWidth, layout.PixelHeight);
            GdiFlush();
            token.ThrowIfCancellationRequested();
            Publish(new Frame(layout, surface.CreateBitmap()));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException or ArgumentException)
        {
            failure = ex;
        }
        finally
        {
            if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
            NotifyCompleted(failure);
        }
    }

    private void Publish(Frame frame)
    {
        lock (_gate)
        {
            if (IsStopped) return;
            _latest = frame;
        }
    }

    private void NotifyCompleted(Exception? failure)
    {
        if ((failure == null && _frameReady == null) || IsStopped || _dispatcher.HasShutdownStarted) return;
        try
        {
            _dispatcher.BeginInvoke(
                DispatcherPriority.Render,
                new Action(() =>
                {
                    if (IsStopped) return;
                    // One terminal result owns delivery. A separate lower-priority failure can
                    // otherwise be overtaken by ready -> Dispose and silently disappear.
                    if (failure != null) _failed(failure);
                    else _frameReady?.Invoke();
                }));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher shutdown won.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cancel.Cancel();
        lock (_gate) _latest = null;
        _exclusion.Dispose();
        _ = _captureTask.ContinueWith(
            _ => _cancel.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal static Task<Frame?> PreparePopupAsync(Int32Rect requested, CancellationToken token) =>
        Task.Run(() =>
        {
            var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                token.ThrowIfCancellationRequested();
                var geometry = new Region(0, 0, requested.Width, requested.Height, 0);
                var layout = BackgroundCaptureLayout.Create(requested, geometry, DesktopBounds);
                if (layout == null) return null;
                using var surface = new CaptureSurface();
                surface.Capture(layout.Bounds, layout.PixelWidth, layout.PixelHeight);
                GdiFlush();
                token.ThrowIfCancellationRequested();
                return new Frame(layout, surface.CreateBitmap());
            }
            finally
            {
                if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
            }
        }, token);

    // One drag snapshot covers the entire virtual desktop at half width/height. The blur is baked
    // into this immutable texture once; movement only changes the screen-space crop.
    internal static async Task<Snapshot?> PrepareDragAsync(IntPtr excludeHwnd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        WindowExclusion? exclusion = null;
        if (excludeHwnd != IntPtr.Zero)
        {
            try { exclusion = new WindowExclusion(excludeHwnd); }
            catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException)
            {
                return null;
            }
        }

        // Acquire on the caller's lifecycle boundary, before the worker can be delayed. Cancel
        // must restore this HWND synchronously before its owner starts a final local capture or
        // returns a pooled drag window. A late worker only releases this same idempotent owner.
        // Restore the HWND exclusion before unregistering cancellation: cancellation must not
        // return while a completed worker still has a pending native restore.
        using (token.Register(() => exclusion?.Dispose()))
        using (exclusion)
        return await Task.Run(() =>
        {
            var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                token.ThrowIfCancellationRequested();
                if (exclusion != null) DwmFlush();

                var desktop = DesktopBounds;
                if (desktop.Width <= 0 || desktop.Height <= 0) return null;
                var width = Math.Max(1, (desktop.Width + 1) / 2);
                var height = Math.Max(1, (desktop.Height + 1) / 2);
                using var surface = new CaptureSurface();
                surface.Capture(desktop, width, height);
                GdiFlush();
                token.ThrowIfCancellationRequested();

                surface.Blur(token);
                token.ThrowIfCancellationRequested();
                return new Snapshot(
                    new BackgroundCaptureLayout.Scene(desktop, width, height),
                    surface.CreateBitmap(),
                    PreBlurred: true);
            }
            finally
            {
                if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
            }
        }, token).ConfigureAwait(false);
    }

    // Local and drag capture share only native exclusion cleanup. Their surface owner serializes
    // acquisition; this is not a second capture registry or a reference-counted HWND lifetime.
    private sealed class WindowExclusion : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly uint _previous;
        private readonly object _gate = new();
        private bool _disposed;

        internal WindowExclusion(IntPtr hwnd)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                throw new PlatformNotSupportedException("Background exclusion requires Windows 10 2004 or later.");
            if (!GetWindowDisplayAffinity(hwnd, out _previous) || !SetWindowDisplayAffinity(hwnd, 0x11))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot exclude the surface from its own background.");
            _hwnd = hwnd;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                // Keep the native restore inside the lock: cancellation cannot return while an
                // earlier worker release still has permission to change a newly reused HWND.
                if (GetWindowDisplayAffinity(_hwnd, out var current) && current == 0x11)
                    SetWindowDisplayAffinity(_hwnd, _previous);
            }
        }
    }

    // Radius 2, sigma 1.1. Round after each pass as in the original separable kernel.
    private static readonly float Outer = (float)Math.Exp(-4 / (2 * 1.1 * 1.1));
    private static readonly float Inner = (float)Math.Exp(-1 / (2 * 1.1 * 1.1));
    private static readonly float CenterWeight = 1 / (1 + 2 * (Inner + Outer));
    private static readonly float NearWeight = Inner * CenterWeight;
    private static readonly float FarWeight = Outer * CenterWeight;

    // Caller owns a top-down Bgr32 DIB. Both synchronous passes join before the pin is released.
    internal static unsafe void ApplyLightGaussianBlur(IntPtr pixels, int width, int height, CancellationToken token)
    {
        if (width < 3 || height < 3) return;
        token.ThrowIfCancellationRequested();
        int length = checked(width * height * 4);
        var scratch = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            fixed (byte* buffer = scratch)
            {
                Pass(pixels, (IntPtr)buffer, true);
                Pass((IntPtr)buffer, pixels, false);
            }
        }
        finally
        {
            scratch.AsSpan(0, length).Clear();
            ArrayPool<byte>.Shared.Return(scratch);
        }

        void Pass(IntPtr input, IntPtr output, bool horizontal)
        {
            const int rows = 32;
            void Stripe(int index)
            {
                token.ThrowIfCancellationRequested();
                var source = (uint*)input;
                var target = (uint*)output;
                int end = Math.Min(height, (index + 1) * rows);
                for (int y = index * rows; y < end; y++)
                {
                    int row = y * width;
                    if (horizontal)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int i = row + x;
                            target[i] = Filter(source[Math.Max(row, i - 2)], source[Math.Max(row, i - 1)],
                                source[i], source[Math.Min(row + width - 1, i + 1)], source[Math.Min(row + width - 1, i + 2)]);
                        }
                    }
                    else
                    {
                        int a = Math.Max(0, y - 2) * width, b = Math.Max(0, y - 1) * width;
                        int d = Math.Min(height - 1, y + 1) * width, e = Math.Min(height - 1, y + 2) * width;
                        for (int x = 0; x < width; x++)
                            target[row + x] = Filter(source[a + x], source[b + x], source[row + x], source[d + x], source[e + x]);
                    }
                }
            }
            int count = (height + rows - 1) / rows;
            if (length < 512 * 1024 || count == 1)
                for (int i = 0; i < count; i++) Stripe(i);
            else
                Parallel.For(0, count, new ParallelOptions { CancellationToken = token }, Stripe);
        }
    }

    private static uint Filter(uint a, uint b, uint c, uint d, uint e)
    {
        static Vector128<float> Unpack(uint pixel) => Vector128.ConvertToSingle(
            Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(pixel).AsByte())).AsInt32());

        if (Vector128.IsHardwareAccelerated)
        {
            var rgb = (Unpack(a) + Unpack(e)) * FarWeight + (Unpack(b) + Unpack(d)) * NearWeight + Unpack(c) * CenterWeight;
            var rounded = Vector128.ConvertToInt32(Vector128.Round(rgb)).AsUInt32();
            var shorts = Vector128.Narrow(rounded, rounded);
            return (Vector128.Narrow(shorts, shorts).AsUInt32()[0] & 0xffffff) | (c & 0xff000000);
        }

        uint result = c & 0xff000000;
        for (int bit = 0; bit < 24; bit += 8)
        {
            float value = ((byte)(a >> bit) + (byte)(e >> bit)) * FarWeight +
                ((byte)(b >> bit) + (byte)(d >> bit)) * NearWeight + (byte)(c >> bit) * CenterWeight;
            result |= (uint)MathF.Round(value) << bit;
        }
        return result;
    }

    private static BitmapSource CreateBitmap(int width, int height, byte[] pixels)
    {
        var bitmap = BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Bgr32, null, pixels, checked(width * 4));
        bitmap.Freeze();
        return bitmap;
    }

    internal static Int32Rect DesktopBounds =>
        new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    internal static bool TryGetBounds(IntPtr hwnd, out Int32Rect bounds)
    {
        if (GetWindowRect(hwnd, out var r))
        {
            bounds = new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return true;
        }
        bounds = default;
        return false;
    }

    internal static bool IsVisible(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !IsIconic(hwnd);

    internal static uint ReadAffinity(IntPtr hwnd) =>
        GetWindowDisplayAffinity(hwnd, out var value) ? value : uint.MaxValue;

    private sealed class CaptureSurface : IDisposable
    {
        private IntPtr _screen;
        private IntPtr _dc;
        private IntPtr _bitmap;
        private IntPtr _previous;
        private IntPtr _bits;
        private int _width;
        private int _height;

        internal CaptureSurface()
        {
            _screen = GetDC(IntPtr.Zero);
            if (_screen != IntPtr.Zero) _dc = CreateCompatibleDC(_screen);
            if (_dc == IntPtr.Zero)
            {
                Dispose();
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        internal unsafe void Capture(Int32Rect source, int targetWidth, int targetHeight)
        {
            EnsureBitmap(targetWidth, targetHeight);
            var desktop = DesktopBounds;
            if (source.X < desktop.X || source.Y < desktop.Y ||
                source.X + source.Width > desktop.X + desktop.Width ||
                source.Y + source.Height > desktop.Y + desktop.Height)
            {
                NativeMemory.Clear((void*)_bits, checked((nuint)(_width * _height * 4)));
            }

            var ok = source.Width == _width && source.Height == _height
                ? BitBlt(_dc, 0, 0, _width, _height, _screen, source.X, source.Y, CaptureRasterOperation)
                : StretchBlt(_dc, 0, 0, _width, _height, _screen,
                    source.X, source.Y, source.Width, source.Height, CaptureRasterOperation);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal void Blur(CancellationToken token) => ApplyLightGaussianBlur(_bits, _width, _height, token);

        internal BitmapSource CreateBitmap()
        {
            int stride = checked(_width * 4);
            var bitmap = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Bgr32, null,
                _bits, checked(stride * _height), stride);
            bitmap.Freeze();
            return bitmap;
        }

        private void EnsureBitmap(int width, int height)
        {
            if (_bitmap != IntPtr.Zero && _width == width && _height == height) return;
            ReleaseBitmap();
            var info = new BitmapInfo
            {
                Size = 40,
                Width = width,
                Height = -height,
                Planes = 1,
                Bits = 32
            };
            _bitmap = CreateDIBSection(_screen, ref info, 0, out _bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            _previous = SelectObject(_dc, _bitmap);
            if (_previous == IntPtr.Zero || _previous == new IntPtr(-1))
            {
                DeleteObject(_bitmap);
                _bitmap = _bits = IntPtr.Zero;
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            _width = width;
            _height = height;
            SetStretchBltMode(_dc, 4 /* HALFTONE */);
            SetBrushOrgEx(_dc, 0, 0, IntPtr.Zero);
        }

        private void ReleaseBitmap()
        {
            if (_bitmap == IntPtr.Zero) return;
            SelectObject(_dc, _previous);
            DeleteObject(_bitmap);
            _bitmap = _previous = _bits = IntPtr.Zero;
            _width = _height = 0;
        }

        public void Dispose()
        {
            ReleaseBitmap();
            if (_dc != IntPtr.Zero)
            {
                DeleteDC(_dc);
                _dc = IntPtr.Zero;
            }
            if (_screen != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, _screen);
                _screen = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectI
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal uint Size;
        internal int Width;
        internal int Height;
        internal ushort Planes;
        internal ushort Bits;
        internal uint Compression;
        internal uint ImageSize;
        internal int XPels;
        internal int YPels;
        internal uint ColorsUsed;
        internal uint ColorsImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectI rect);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr target, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr target, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
