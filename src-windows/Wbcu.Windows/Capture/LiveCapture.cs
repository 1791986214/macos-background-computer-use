using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Capture;

/// <summary>
/// **持久窗口捕获会话**（Persistent Capture Session）。
///
/// 和 <see cref="WindowCapture.GraphicsCaptureBackend.Once"/> 的区别：
///
///   旧路径：每调一次 capture → 建 D3D 设备 + 帧池 + 会话 → 同步忙等最多 1500ms 拿一帧 → 全部销毁。
///           连续截图时每秒重建十几次会话，既慢又容易让目标窗口闪烁。
///
///   本类：绑定 HWND 建一次会话，之后由 DWM 持续推帧；<c>Snapshot()</c> 直接返回内存里的最新帧
///         （Latest Frame Wins），不做任何 D3D 往返。只有首帧需要等。
///
/// 关键约束（都是踩过坑的）：
///   - 用 <c>CreateFreeThreaded</c>：帧回调不在 UI 线程，绝不能碰 UI 线程的消息循环。
///   - 读回降采样到 30fps：DWM 可能推 60fps，每帧都 Map 一次 staging 纹理纯属浪费。
///   - 读回串行化：D3D11 immediate context 不是线程安全的，多线程回调必须加锁。
///   - 尺寸变化要 Recreate 帧池，否则拿到的是旧尺寸画面。
///   - 会话与前台窗口完全无关：用户切窗口、遮挡、最小化都不改变捕获对象（最小化时 DWM 无合成表面，会如实报无帧）。
/// </summary>
internal sealed class LiveCapture : IDisposable
{
    /// <summary>读回节流：最多 30fps。DWM 40/60fps 推帧时不必每帧都读。</summary>
    private const int MinReadbackIntervalMs = 33;

    private sealed record Frame(byte[] Bgra, int Width, int Height, long Number,
                                long CompositorRaw, WgcClockBasis ClockBasis, long ArrivalQpc, long PublishedQpc,
                                DateTimeOffset Timestamp, int Dpi,
                                int OuterWidth, int OuterHeight);

    private readonly IntPtr _hwnd;
    private readonly uint _pid;
    private readonly uint _thread;
    private readonly GraphicsCaptureItem _item;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;

    private Frame? _latest;
    private SizeInt32 _poolSize;
    private long _lastReadbackMs;
    private long _lastAccessMs = Environment.TickCount64;
    private long _frameCount;
    private long _receivedFrames;
    private long _lastPublishedCompositorRaw;
    private readonly WgcFrameClock _frameClock = new();
    private string? _lastError;
    private volatile bool _disposed;
    private volatile bool _closed;

    /// <summary>会话代号：每新建一个捕获流就 +1，用于区分「仍在同一路流」和「重建过」。</summary>
    private static long _generationSeed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1024;
    public long Generation { get; }

    private LiveCapture(IntPtr hwnd, uint pid, uint thread, GraphicsCaptureItem item, SizeInt32 size,
                        ID3D11Device device, ID3D11DeviceContext context,
                        IDirect3DDevice winrtDevice, Direct3D11CaptureFramePool pool,
                        GraphicsCaptureSession session)
    {
        _hwnd = hwnd;
        _pid = pid;
        _thread = thread;
        _item = item;
        _poolSize = size;
        _device = device;
        _context = context;
        _winrtDevice = winrtDevice;
        _pool = pool;
        _session = session;
        Generation = Interlocked.Increment(ref _generationSeed);
    }

    public long FrameCount => Volatile.Read(ref _latest)?.Number ?? 0;
    public string Diagnostic =>
        $"received={Interlocked.Read(ref _receivedFrames)}, published={Interlocked.Read(ref _frameCount)}, "
        + $"last={Volatile.Read(ref _lastError) ?? "none"}";
    public long IdleMs => Environment.TickCount64 - Interlocked.Read(ref _lastAccessMs);

    public bool MatchesWindow => !_closed && !_disposed
        && Native.GetWindowThreadProcessId(_hwnd, out var pid) == _thread && pid == _pid;

    private void OnClosed(GraphicsCaptureItem _, object args) => _closed = true;

    /// <summary>为目标 HWND 建立会话并等首帧。失败时抛异常，由调用方决定是否降级。</summary>
    public static LiveCapture Start(IntPtr hwnd, int firstFrameTimeoutMs = 800)
    {
        var thread = Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (thread == 0) throw new InvalidOperationException("捕获窗口已失效");
        var item = WindowCapture.GraphicsCaptureBackend.CreateItem(hwnd);

        D3D11.D3D11CreateDevice(
            null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 },
            out ID3D11Device device, out ID3D11DeviceContext context);

        if (device == null || context == null)
        {
            context?.Dispose();
            device?.Dispose();
            throw new InvalidOperationException("D3D11 设备创建失败");
        }

        IDirect3DDevice? winrtDevice = null;
        Direct3D11CaptureFramePool? pool = null;
        GraphicsCaptureSession? session = null;
        LiveCapture? live = null;
        var pumpStarted = false;

        try
        {
            winrtDevice = WindowCapture.GraphicsCaptureBackend.CreateWinRtDevice(device);
            var size = item.Size;
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            session = pool.CreateCaptureSession(item);

            // 关掉捕获边框（Win11 22H2+ 才有，属性不存在就算了）
            try
            {
                var prop = session.GetType().GetProperty("IsBorderRequired");
                prop?.SetValue(session, false);
            }
            catch { }
            try { session.IsCursorCaptureEnabled = false; } catch { }

            live = new LiveCapture(hwnd, pid, thread, item, size, device, context, winrtDevice, pool, session);
            item.Closed += live.OnClosed;
            session.StartCapture();
            live.StartPump();
            pumpStarted = true;

            // 等首帧（只有第一次需要）
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < firstFrameTimeoutMs)
            {
                if (!live.MatchesWindow) throw new InvalidOperationException("等候首帧时捕获窗口已失效");
                if (live.FrameCount > 0) return live;
                Thread.Sleep(8);
            }

            throw new TimeoutException($"首帧超时（{firstFrameTimeoutMs}ms）；{live.Diagnostic}");
        }
        catch
        {
            if (pumpStarted)
            {
                live!.Dispose();
            }
            else
            {
                if (live is not null)
                {
                    try { item.Closed -= live.OnClosed; } catch { }
                }
                ReleaseResources(session, pool, winrtDevice, context, device);
            }
            throw;
        }
    }

    /// <summary>
    /// 独立泵线程：持续 TryGetNextFrame → 降采样读回 → 覆盖最新帧。
    /// 用泵线程而不是 FrameArrived 事件，理由：
    ///   - 事件参数类型在 CsWinRT 投影下名字不稳定，跨 SDK 版本容易编不过；
    ///   - 泵线程可以精确控制节奏（不需要的帧直接丢），也不会把回调线程卡住。
    /// FreeThreaded 帧池本来就允许跨线程 TryGetNextFrame。
    /// </summary>
    private void StartPump()
    {
        var pump = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "wbcu-live-capture",
            Priority = ThreadPriority.BelowNormal,
        };
        pump.Start();
    }

    private void PumpLoop()
    {
        CaptureRuntimeScope runtime = default;
        try
        {
            runtime = new CaptureRuntimeScope();
            while (!_disposed && !_closed)
            {
                try
                {
                    SizeInt32 resize;
                    using (var frame = _pool.TryGetNextFrame())
                    {
                        if (frame is null)
                        {
                            Thread.Sleep(12);
                            continue;
                        }

                        Interlocked.Increment(ref _receivedFrames);
                        var content = frame.ContentSize;
                        if (content.Width <= 0 || content.Height <= 0)
                        {
                            Volatile.Write(ref _lastError, "invalid_content_size");
                            continue;
                        }
                        if (content.Width == _poolSize.Width && content.Height == _poolSize.Height)
                        {
                            ReadFrame(frame);
                            continue;
                        }
                        // The old frame still refers to the old pool surface. Never
                        // publish it under the new size or recreate while it is held.
                        Volatile.Write(ref _latest, null);
                        resize = content;
                    }
                    _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, resize);
                    _poolSize = resize;
                    _lastReadbackMs = 0;
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _lastError, $"{ex.GetType().Name}(0x{ex.HResult:X8})");
                    Thread.Sleep(12);
                }
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, $"pump_init_{ex.GetType().Name}(0x{ex.HResult:X8})");
        }
        finally
        {
            try { _item.Closed -= OnClosed; } catch { }
            ReleaseResources(_session, _pool, _winrtDevice, _context, _device);
            runtime.Dispose();
        }
    }

    private void ReadFrame(Direct3D11CaptureFrame frame)
    {
        var now = Environment.TickCount64;
        if (now - _lastReadbackMs < MinReadbackIntervalMs || !MatchesWindow) return;
        _lastReadbackMs = now;
        if (!Native.GetWindowRect(_hwnd, out var outer))
        {
            Volatile.Write(ref _lastError, "window_rect_unavailable");
            return;
        }
        var dpi = Native.GetDpiForWindow(_hwnd);
        var compositorRaw = frame.SystemRelativeTime.Ticks;
        var arrived = ReadClock(compositorRaw);
        if (!_frameClock.Observe(arrived, out var rejection))
        {
            Volatile.Write(ref _lastError, $"{rejection}, {arrived.Diagnostic}");
            return;
        }
        if (compositorRaw <= _lastPublishedCompositorRaw)
        {
            Volatile.Write(ref _lastError, $"compositor_timestamp_not_advancing, {arrived.Diagnostic}");
            return;
        }

        // Only this pump touches the D3D immediate context. Publishing an
        // immutable frame never blocks another thread on GPU read-back.
        var read = WindowCapture.GraphicsCaptureBackend.ReadbackFrame(frame, _device, _context);
        if (!read.Ok || read.Bgra.Length == 0)
        {
            Volatile.Write(ref _lastError, "readback_no_pixels");
            return;
        }
        var basis = _frameClock.Basis;
        var afterCopy = ReadClock(compositorRaw);
        if (afterCopy.QpcRaw < arrived.QpcRaw)
        {
            Volatile.Write(ref _lastError, $"qpc_regressed_after_readback, {afterCopy.Diagnostic}");
            return;
        }
        if (!WgcFrameClock.WaitUntilDue(afterCopy, basis, ReadClock, Thread.Sleep, out var due))
        {
            Volatile.Write(ref _lastError, $"compositor_timestamp_not_due, {due.Diagnostic}");
            return;
        }

        // Window identity and geometry may change while this pump holds the
        // copied pixels. Validate again after the bounded wait.
        if (dpi == 0 || !MatchesWindow || Native.IsIconic(_hwnd) || dpi != Native.GetDpiForWindow(_hwnd)
            || !Native.GetWindowRect(_hwnd, out var after) || outer.Width != after.Width || outer.Height != after.Height)
        {
            Volatile.Write(ref _lastError, "window_identity_or_geometry_changed");
            return;
        }
        if (read.Width != _poolSize.Width || read.Height != _poolSize.Height)
        {
            Volatile.Write(ref _lastError, "surface_size_mismatch");
            return;
        }
        var utcAtReadback = DateTimeOffset.UtcNow;
        var readback = ReadClock(compositorRaw);
        if (readback.QpcRaw < due.QpcRaw || !readback.TryAge(basis, WgcFrameClock.DefaultMaxAgeMs, out var age100ns))
        {
            Volatile.Write(ref _lastError, $"compositor_timestamp_after_readback_outside_age_window, {readback.Diagnostic}");
            return;
        }
        Volatile.Write(ref _lastError, null);

        var timestamp = utcAtReadback.AddTicks(-age100ns);
        var number = Interlocked.Increment(ref _frameCount);
        _lastPublishedCompositorRaw = compositorRaw;
        Volatile.Write(ref _latest, new Frame(read.Bgra, read.Width, read.Height, number, compositorRaw, basis,
                                              arrived.QpcRaw, readback.QpcRaw, timestamp, (int)dpi, outer.Width, outer.Height));
    }

    private static readonly long QpcFrequency = QueryPerformanceFrequency(out var frequency) ? frequency : 0;

    private static WgcClockReading ReadClock(long compositorRaw) => new(compositorRaw,
        QueryPerformanceCounter(out var value) ? value : 0, QpcFrequency);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool QueryPerformanceCounter(out long value);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool QueryPerformanceFrequency(out long frequency);

    /// <summary>
    /// 取最新帧。新鲜（age ≤ maxAgeMs）直接返回，0 等待；否则最多等 waitMs 等新帧。
    /// 拿不到就返回 null——**绝不回退去截前台窗口**。
    /// </summary>
    public CaptureResult? Snapshot(int maxAgeMs = 800, int waitMs = 250)
    {
        Interlocked.Exchange(ref _lastAccessMs, Environment.TickCount64);
        if (!MatchesWindow) return null;

        if (TryTakeFresh(maxAgeMs, out var hit)) return hit;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            Thread.Sleep(10);
            if (TryTakeFresh(maxAgeMs, out hit)) return hit;
        }

        return null;
    }

    private bool TryTakeFresh(int maxAgeMs, out CaptureResult result)
    {
        result = null!;
        var frame = Volatile.Read(ref _latest);
        if (frame is null || !MatchesWindow || Native.IsIconic(_hwnd)
            || Native.GetDpiForWindow(_hwnd) != frame.Dpi || !Native.GetWindowRect(_hwnd, out var outer)
            || outer.Width != frame.OuterWidth || outer.Height != frame.OuterHeight)
            return false;
        var clock = ReadClock(frame.CompositorRaw);
        if (clock.QpcRaw < frame.PublishedQpc || !clock.TryAge(frame.ClockBasis, maxAgeMs, out var age100ns))
            return false;
        var clockEvidence = clock.ToEvidence(frame.ClockBasis, age100ns);
        clockEvidence["arrivalQpcRaw"] = frame.ArrivalQpc.ToString(System.Globalization.CultureInfo.InvariantCulture);
        clockEvidence["publishedQpcRaw"] = frame.PublishedQpc.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var ageMs = age100ns / TimeSpan.TicksPerMillisecond;

        result = new CaptureResult
        {
            Ok = true,
            Method = "graphics_capture_live",
            Bgra = frame.Bgra,
            Width = frame.Width,
            Height = frame.Height,
            TargetHwnd = $"0x{_hwnd.ToInt64():X}",
            TargetPid = (int)_pid,
            FrameId = frame.Number,
            FrameTimestamp = frame.Timestamp.ToString("o"),
            FrameClock = clockEvidence,
            FrameAgeMs = ageMs,
            CaptureGeneration = Generation,
            IsStale = false,
            Dpi = frame.Dpi,
        };
        result.Warnings.Add($"持久会话 #{frame.Number} 帧，帧龄 {ageMs}ms，generation={Generation}");
        return true;
    }

    // Let the pump release GPU resources after it has finished its in-flight call.
    public void Dispose() => _disposed = true;

    private static void ReleaseResources(GraphicsCaptureSession? session, Direct3D11CaptureFramePool? pool,
                                         IDirect3DDevice? winrtDevice, ID3D11DeviceContext? context, ID3D11Device? device)
    {
        try { session?.Dispose(); } catch { }
        try { pool?.Dispose(); } catch { }
        try { (winrtDevice as IDisposable)?.Dispose(); } catch { }
        try { context?.Dispose(); } catch { }
        try { device?.Dispose(); } catch { }
    }
}

// Every thread using WinRT needs an apartment. A successful nested call
// (including S_FALSE) owns a matching RoUninitialize on the same thread.
internal readonly struct CaptureRuntimeScope : IDisposable
{
    private readonly bool _initialized;

    public CaptureRuntimeScope()
    {
        var hr = RoInitialize(1); // RO_INIT_MULTITHREADED
        if (hr < 0) throw new ExternalException($"RoInitialize(RO_INIT_MULTITHREADED) failed 0x{hr:X8}", hr);
        _initialized = true;
    }

    public void Dispose()
    {
        if (_initialized) RoUninitialize();
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint initType);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();
}

/// <summary>
/// 会话注册表：一个 HWND 一个会话，跨命令复用。空闲过久自动回收，避免占着 GPU 资源。
/// </summary>
internal static class LiveCaptureRegistry
{
    private static readonly Dictionary<IntPtr, LiveCapture> Map = new();
    private static readonly object Gate = new();

    /// <summary>空闲超过该时长的会话会被回收（不影响任务：下次会自动重建）。</summary>
    public const int IdleTimeoutMs = 60_000;

    public static CaptureResult? TrySnapshot(IntPtr hwnd, int maxAgeMs, int waitMs, out string? error)
    {
        error = null;
        LiveCapture? live = null;

        lock (Gate)
        {
            SweepLocked();
            Map.TryGetValue(hwnd, out live);
        }

        if (live != null)
        {
            var hit = live.Snapshot(maxAgeMs, waitMs);
            if (hit != null) return hit;

            // 会话在但没帧（最小化/DRM/挂起）：拆掉，下次重建
            Drop(hwnd);
            error = "会话存在但在等待窗口内没有新帧；" + live.Diagnostic;
            return null;
        }

        try
        {
            live = LiveCapture.Start(hwnd);
            lock (Gate) { Map[hwnd] = live; }
            var first = live.Snapshot(maxAgeMs, 150);
            if (first != null) return first;
            Drop(hwnd);
            error = "新建会话后仍未取到帧；" + live.Diagnostic;
            return null;
        }
        catch (Exception ex)
        {
            // 诊断用：把首个非框架栈帧带出来，定位到底哪一步转换失败
            var frames = (ex.StackTrace ?? "").Split('\u000A');
            var hint = frames.FirstOrDefault(f => f.Contains("Wbcu."))?.Trim() ?? "";
            error = ex.GetType().Name + ": " + ex.Message + " @ " + hint;
            return null;
        }
    }

    public static void Drop(IntPtr hwnd)
    {
        LiveCapture? live;
        lock (Gate)
        {
            if (!Map.TryGetValue(hwnd, out live)) return;
            Map.Remove(hwnd);
        }
        live?.Dispose();
    }

    public static int DropAll()
    {
        LiveCapture[] all;
        lock (Gate)
        {
            all = Map.Values.ToArray();
            Map.Clear();
        }
        foreach (var l in all) l.Dispose();
        return all.Length;
    }

    public static int ActiveCount
    {
        get { lock (Gate) return Map.Count; }
    }

    public static void SweepIdle()
    {
        lock (Gate) SweepLocked();
    }

    private static void SweepLocked()
    {
        if (Map.Count == 0) return;
        foreach (var (hwnd, live) in Map.ToArray())
        {
            if (live.IdleMs > IdleTimeoutMs || !live.MatchesWindow)
            {
                Map.Remove(hwnd);
                live.Dispose();
            }
        }
    }
}
