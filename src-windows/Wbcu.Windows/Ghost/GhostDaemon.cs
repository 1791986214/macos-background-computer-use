using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Wbcu.Contract;
using Wbcu.Windows.Discovery;
using Wbcu.Windows.Session;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Ghost;

/// <summary>
/// Ghost Cursor 覆盖层进程。
///
/// 窗口样式组合（每一条都是必需的，少一条就出问题）：
///   WS_EX_LAYERED     —— 逐像素 alpha（UpdateLayeredWindow 的前提）
///   WS_EX_TRANSPARENT —— 鼠标命中穿透，用户点不到它
///   WS_EX_NOACTIVATE  —— 点击不激活，绝不抢前台
///   WS_EX_TOOLWINDOW  —— 不出现在 Alt+Tab / 任务栏
///   WS_EX_TOPMOST     —— 浮在常规窗口之上（但不会激活任何东西）
///
/// 它只是"显示"。真实点击由引擎的 TargetedInput 负责，
/// 这里的动画永远不会影响一次操作的成功判定。
/// </summary>
public sealed class GhostDaemon
{
    private const uint WM_APP_OP = 0x8001;
    private const uint WM_APP_QUIT = 0x8002;
    private const uint TimerId = 1;
    /// <summary>无活动多少毫秒后自动隐藏（兜底，非正常清理路径）。</summary>
    private const long IdleHideMs = 45_000;
    /// <summary>无活动多少毫秒后自动退出进程。</summary>
    private const long IdleQuitMs = 60_000;
    /// <summary>帧间隔由 GhostTokens.TargetFps（60）推导，不再写死 33ms（30fps）。</summary>
    private static readonly int TickMs = GhostTokens.TickMs;

    private long _lastActivityTicks = Environment.TickCount64;

    private readonly string _pipeName;
    private readonly string _sessionId;
    private readonly IntPtr _targetHwnd;
    private readonly int _targetPid;

    private readonly ConcurrentQueue<string> _ops = new();
    private readonly GhostState _state = new();

    private LayeredOverlay? _overlay;

    private GhostDaemon(string pipeName, IntPtr hwnd, int targetPid, string sessionId)
    {
        _pipeName = pipeName;
        _sessionId = sessionId;
        _targetHwnd = hwnd;
        _targetPid = targetPid;
    }

    public static int Run(string pipeName, string hwndHex, string sessionId)
    {
        if (!Paths.IsSessionId(sessionId) || pipeName != GhostClient.PipeName(sessionId)) return 2;
        using var lifetime = new Mutex(false, GhostClient.DaemonMutexName(pipeName));
        var target = SessionStore.WithLock(sessionId, () =>
        {
            var rec = SessionStore.Load(sessionId);
            return rec is { Ghost: true } && rec.GhostPipe == pipeName && rec.WindowHandle == hwndHex
                && WindowEnumerator.TryParseHwnd(hwndHex, out var hwnd)
                && Native.GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == rec.Pid
                && GhostClient.TryAcquire(lifetime, 0)
                ? (Hwnd: hwnd, Pid: rec.Pid)
                : default;
        }, busy: (Hwnd: IntPtr.Zero, Pid: 0));
        if (target.Hwnd == IntPtr.Zero) return 3;

        var daemon = new GhostDaemon(pipeName, target.Hwnd, target.Pid, sessionId);
        try { return daemon.Loop(); }
        finally { lifetime.ReleaseMutex(); }
    }

    private int Loop()
    {
        // 按目标窗口的 DPI 决定位图边长：126pt 在 200% 缩放下应渲染成 252px，
        // 否则高 DPI 屏幕上这枚光标只有半个指甲盖大。
        _state.Scale = ScaleOf(_targetHwnd);

        _overlay = new LayeredOverlay();
        if (!_overlay.Create(_state.SizePx))
        {
            Console.Error.WriteLine("ghost daemon: 创建覆盖层窗口失败");
            return 3;
        }
        _overlay.GhostTick = OnTick;

        // 管道服务只负责收行、验证会话身份并唤醒 UI 线程。
        _ = Task.Run(PipeLoop);

        Native.SetTimer(_overlay.Hwnd, (UIntPtr)TimerId, (uint)TickMs, IntPtr.Zero);
        Render(); // 先把光标画出来（默认在窗口左上角附近）

        while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
            if (msg.message == WM_APP_QUIT) break;
        }

        _overlay.Dispose();
        return 0;
    }

    private static double ScaleOf(IntPtr hwnd)
    {
        try
        {
            if (hwnd != IntPtr.Zero && Native.IsWindow(hwnd))
            {
                var dpi = (int)Native.GetDpiForWindow(hwnd);
                if (dpi > 0) return dpi / 96.0;
            }
        }
        catch { }
        return 1.0;
    }

    private async Task PipeLoop()
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync().ConfigureAwait(false);

                using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);

                while (server.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(900);
                    var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (line == null) break;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var op = root.GetProperty("op").GetString();
                    if (op == "status")
                    {
                        await GhostClient.WriteLineAsync(server,
                            new { ok = true, sessionId = _sessionId, pid = Environment.ProcessId }, timeout.Token)
                            .ConfigureAwait(false);
                        continue;
                    }

                    var authorized = root.TryGetProperty("sessionId", out var owner) && owner.GetString() == _sessionId;
                    var queued = authorized && op is "move" or "click" or "hide" or "stop";
                    await GhostClient.WriteLineAsync(server, new { ok = queued, queued }, timeout.Token)
                        .ConfigureAwait(false);
                    if (!queued) continue;
                    _ops.Enqueue(line);
                    if (_overlay != null) Native.PostMessageW(_overlay.Hwnd, WM_APP_OP, IntPtr.Zero, IntPtr.Zero);
                    break;
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
            catch (KeyNotFoundException) { }
            catch
            {
                await Task.Delay(120).ConfigureAwait(false);
            }
        }
    }

    private void DrainOps()
    {
        while (_ops.TryDequeue(out var line))
        {
            HandleOp(line);
        }
    }

    private void HandleOp(string line)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var opEl) ? opEl.GetString() ?? "" : "";

            switch (op)
            {
                case "move":
                    _lastActivityTicks = Environment.TickCount64;
                    _state.RelX = GetDouble(root, "x", _state.RelX);
                    _state.RelY = GetDouble(root, "y", _state.RelY);
                    _state.Visible = true;
                    Render();
                    break;

                case "click":
                    _lastActivityTicks = Environment.TickCount64;
                    _state.ClickStart = Environment.TickCount64;
                    _state.Visible = true;
                    Render();
                    break;

                case "hide":
                    _state.Visible = false;
                    _overlay?.Hide();
                    break;

                case "stop":
                    if (_overlay != null) Native.PostMessageW(_overlay.Hwnd, WM_APP_QUIT, IntPtr.Zero, IntPtr.Zero);
                    Native.PostQuitMessage(0);
                    break;

            }
        }
        catch
        {
            // 坏消息不致命：覆盖层是纯显示，不该因为一行坏 JSON 就崩
        }
    }

    private static double GetDouble(System.Text.Json.JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var el) && el.TryGetDouble(out var v) ? v : fallback;

    private void OnTick()
    {
        if (!TargetExists())
        {
            _overlay?.Hide();
            Native.PostQuitMessage(0);
            return;
        }
        SyncDpi();
        DrainOps();

        // TTL 兜底：覆盖层只该在任务活跃时存在。
        // 正常退出由 session end 发 stop 触发；这里是兜底——CLI 崩溃、Worker 被强杀、
        // Agent 任务异常结束而没人发 stop 时，光标不能永远留在屏幕上。
        // 45 秒无任何 move/click 活动就隐藏，60 秒后直接退出进程。
        var idle = Environment.TickCount64 - _lastActivityTicks;
        if (idle > IdleQuitMs)
        {
            Native.PostQuitMessage(0);
            return;
        }
        if (idle > IdleHideMs && _state.Visible)
        {
            _state.Visible = false;
            _overlay?.Hide();
        }

        if (!_state.Visible) return;

        // 点击动画：GhostTokens.ClickAnimationMs（120ms）内显示扩散环
        var clicking = _state.ClickStart > 0
                       && Environment.TickCount64 - _state.ClickStart < GhostTokens.ClickAnimationMs;
        Render(clicking ? (_state.ClickStart) : 0);
    }

    /// <summary>
    /// 跟随目标窗口的 DPI 变化（用户把窗口拖到另一块不同缩放率的显示器上，
    /// 或者中途改了系统缩放）。以前只在启动时算一次 Scale，跨屏后光标就会
    /// 因为 DPI 二次变化而尺寸失真——这里每帧做一次极轻量的比对，变了才重建位图。
    /// </summary>
    private void SyncDpi()
    {
        var s = ScaleOf(_targetHwnd);
        if (Math.Abs(s - _state.Scale) < 0.001) return;

        _state.Scale = s;
        // 位图与窗口尺寸都由 SizePx 推导；下一帧 SetPixels/Present 会自动按新尺寸重建。
        Render();
    }

    private void Render(long clickStart = 0)
    {
        if (_overlay == null || !TargetExists()) return;

        var size = _state.SizePx;

        // 目标窗口还在就跟随（窗口移动/缩放时光标一起动）
        int sx = (int)Math.Round(_state.RelX), sy = (int)Math.Round(_state.RelY);
        if (_targetHwnd != IntPtr.Zero && Native.IsWindow(_targetHwnd))
        {
            var frame = WindowEnumerator.FrameOf(_targetHwnd);
            sx = frame.Left + (int)Math.Round(_state.RelX);
            sy = frame.Top + (int)Math.Round(_state.RelY);

            // 被别的窗口压住时变淡（不是隐藏，用户仍能看到"AI 在哪儿"，但不会误以为是自己的鼠标）
            var onTop = WindowEnumerator.IsPointOnWindow(_targetHwnd, sx, sy);
            _state.Alpha = onTop ? 235 : 70;
        }

        var cursor = CursorRaster.RenderCursor(size);
        if (clickStart > 0)
        {
            var progress = Math.Clamp(
                (Environment.TickCount64 - clickStart) / (double)GhostTokens.ClickAnimationMs, 0, 1);
            var ring = CursorRaster.RenderClickRing(size, progress);
            cursor = Composite(cursor, ring, size);
        }

        // 热点对齐：箭头尖端在覆盖层内偏移 (TipX, TipY)，所以窗口原点要往左上退这么多，
        // 才能让尖端正好落在 (sx, sy)——也就是真实点击坐标上。
        var hotX = (int)Math.Round(GhostTokens.TipXDip * _state.Scale);
        var hotY = (int)Math.Round(GhostTokens.TipYDip * _state.Scale);

        // Z 序绑定：把覆盖层插到目标窗口正上方一层（SWP_NOACTIVATE 不抢焦点）。
        // 目标窗口在后台时，覆盖层也待在后台，不会浮到用户前台软件上面。
        if (_targetHwnd != IntPtr.Zero && Native.IsWindow(_targetHwnd))
        {
            Native.SetWindowPos(_overlay.Hwnd, _targetHwnd, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        _overlay.SetPixels(cursor, size, size);
        _overlay.Present(sx - hotX, sy - hotY, size, size, (byte)Math.Clamp(_state.Alpha, 0, 255));
    }

    private bool TargetExists() =>
        Native.GetWindowThreadProcessId(_targetHwnd, out var pid) != 0 && pid == _targetPid;

    private static byte[] Composite(byte[] bottom, byte[] top, int size)
    {
        var outBuf = new byte[bottom.Length];
        for (var i = 0; i < bottom.Length; i += 4)
        {
            var ta = top[i + 3] / 255.0;
            var ba = bottom[i + 3] / 255.0;
            var oa = ta + ba * (1 - ta);
            if (oa <= 0) continue;
            for (var c = 0; c < 3; c++)
            {
                var tv = top[i + c] / 255.0;
                var bv = bottom[i + c] / 255.0;
                outBuf[i + c] = (byte)Math.Clamp((tv + bv * (1 - ta)) / oa * 255.0, 0, 255);
            }
            outBuf[i + 3] = (byte)Math.Clamp(oa * 255.0, 0, 255);
        }
        return outBuf;
    }

    private sealed class GhostState
    {
        public double RelX { get; set; } = 40;
        public double RelY { get; set; } = 40;
        public bool Visible { get; set; } = true;
        public long ClickStart { get; set; }
        public int Alpha { get; set; } = 235;
        /// <summary>DPI 缩放系数（96 DPI = 1.0）。</summary>
        public double Scale { get; set; } = 1.0;
        /// <summary>
        /// 承载窗口边长（物理像素）= OverlayWidthDip × DPI 缩放。
        /// 注意：这只是**窗口**大小，箭头和光晕各自按 GhostTokens 的 DIP 值独立绘制，
        /// 不再跟着窗口一起放大。
        /// </summary>
        public int SizePx => Math.Clamp(
            (int)Math.Round(GhostTokens.OverlayWidthDip * Scale), 64, 512);
    }
}

/// <summary>
/// 分层窗口（UpdateLayeredWindow）的最小实现。
/// 不用 WPF / WinForms：一个覆盖层不需要整套 UI 框架，直接用 GDI DIB 更快、更可控。
/// </summary>
public sealed class LayeredOverlay : IDisposable
{
    private const string ClassName = "wbcu-ghost-overlay";

    private IntPtr _hwnd;
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _bits;
    private int _w, _h;
    private GhostDaemonWndProc? _proc;

    private delegate IntPtr GhostDaemonWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public IntPtr Hwnd => _hwnd;

    public bool Create(int sizePx)
    {
        _proc = WndProcImpl;
        var fnPtr = Marshal.GetFunctionPointerForDelegate(_proc);
        var hInstance = Native.GetModuleHandleW(null);

        var wc = new Native.WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<Native.WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = fnPtr,
            hInstance = hInstance,
            lpszClassName = ClassName,
        };

        var atom = Native.RegisterClassExW(ref wc);
        if (atom == 0)
        {
            // 已注册（第二次启动）不是错误
            var err = Marshal.GetLastWin32Error();
            if (err != 1410) return false;
        }

        // 注意：不再用 WS_EX_TOPMOST。TOPMOST 会让光标无条件浮在所有窗口之上，
        // 目标窗口被用户前台软件盖住时光标也会盖在用户正在用的软件上面（视觉干扰）。
        // 改为在 Render 里用 SetWindowPos 把覆盖层插到目标窗口正上方一层：
        // 目标窗口在后台 → 光标也在后台，不会浮到用户前台软件上。
        var exStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE
                      | Native.WS_EX_TOOLWINDOW;

        _hwnd = Native.CreateWindowExW(exStyle, ClassName, "wbcu-ghost", Native.WS_POPUP,
                                       0, 0, sizePx, sizePx,
                                       IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return false;

        if (!CreateDib(sizePx)) return false;

        Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
        return true;
    }

    private bool CreateDib(int sizePx)
    {
        _memDc = Native.CreateCompatibleDC(IntPtr.Zero);
        if (_memDc == IntPtr.Zero) return false;

        var bmi = new Native.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = sizePx,
            biHeight = -sizePx,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = (int)Native.BI_RGB,
        };

        _dib = Native.CreateDIBSection(_memDc, ref bmi, Native.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero) return false;

        Native.SelectObject(_memDc, _dib);
        _w = _h = sizePx;
        return true;
    }

    public void SetPixels(byte[] bgra, int w, int h)
    {
        if (_bits == IntPtr.Zero) return;
        if (w != _w || h != _h)
        {
            try { Native.DeleteObject(_dib); } catch { }
            Native.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
            CreateDib(Math.Max(w, h));
        }
        var copy = Math.Min(bgra.Length, w * h * 4);
        Marshal.Copy(bgra, 0, _bits, copy);
    }

    public void Present(int screenX, int screenY, int w, int h, byte alpha)
    {
        if (_hwnd == IntPtr.Zero) return;

        var dst = new Native.POINT(screenX, screenY);
        var size = new Native.SIZE(w, h);
        var src = new Native.POINT(0, 0);
        var blend = new Native.BLENDFUNCTION
        {
            BlendOp = 0,               // AC_SRC_OVER
            BlendFlags = 0,
            SourceConstantAlpha = alpha,
            AlphaFormat = Native.AC_SRC_ALPHA,
        };

        Native.UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
    }

    public void Hide()
    {
        if (_hwnd != IntPtr.Zero) Native.ShowWindow(_hwnd, Native.SW_HIDE);
    }

    private IntPtr WndProcImpl(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const uint WM_TIMER = 0x0113;

        if (msg == WM_TIMER)
        {
            GhostTick?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == 0x8001) // WM_APP_OP
        {
            GhostTick?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == 0x0010) // WM_CLOSE
        {
            Native.PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>由 GhostDaemon 挂上的每帧回调（GhostTokens.TickMs，60fps 下约 16ms）。</summary>
    public Action? GhostTick { get; set; }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Native.KillTimer(_hwnd, (UIntPtr)1);
            Native.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_dib != IntPtr.Zero) { Native.DeleteObject(_dib); _dib = IntPtr.Zero; }
        if (_memDc != IntPtr.Zero) { Native.DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }
}
