using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Wbcu.TestApp.Win32;

/// <summary>
/// 受控测试目标（原生 Win32 / comctl32 控件）。
///
/// 为什么要有这个应用：
///   Third Hand 的每一次「点击成功」都必须能在**真实的 UI 状态变化**上被证实，
///   而不是靠 API 返回值。这个窗口提供一组可读、可验证的状态：
///     - 点击计数器（Button / 自绘画布各一个）
///     - 结果文本（Static，UIA 可读）
///     - 输入框、复选框、下拉框（覆盖 ValuePattern / TogglePattern / SelectionPattern）
///     - 滚动列表（覆盖 ScrollPattern）
///     - 操作日志（只读 Edit，能看到每一次真实收到的消息）
///
/// 它还是「窗口消息投递」这条降级路径的**唯一可信靶子**：
///   原生 BUTTON 既响应 UIA InvokePattern，也响应 WM_LBUTTONDOWN；
///   自绘画布窗口完全没有 UIA 语义，只能靠消息投递 —— 正好用来验证降级是否真的生效。
/// </summary>
internal static class Program
{
    private const string MainClass = "wbcu-testapp-main";
    private const string CanvasClass = "wbcu-testapp-canvas";

    private const int ID_BUTTON = 101;
    private const int ID_EDIT = 102;
    private const int ID_CHECK = 103;
    private const int ID_COMBO = 104;
    private const int ID_LIST = 105;
    private const int ID_RESULT = 106;
    private const int ID_LOG = 107;
    private const int ID_CANVAS = 108;

    private static IntPtr _hwndMain, _hwndCanvas, _hwndResult, _hwndLog;
    private const uint FocusProbeMessage = 0x8120; // Private, read-only fixture telemetry.
    private const int FocusProbeCookie = 0x574246;
    private static int _activated, _deactivated, _focusGained;
    private static bool _focusInstrumentationReady = true;
    private static readonly SubclassProc FocusSubclass = CountChildFocus;
    private static int _buttonClicks;
    private static int _canvasClicks;
    private static readonly List<string> LogLines = new();
    private static readonly uint[] AnimationColors =
    [
        0x005F3A1E, 0x003D5A2D, 0x003A1E5F, 0x001E3F4A,
        0x005F4F1E, 0x005F1E3F, 0x004C8068, 0x00834D26,
    ];
    private const uint CoverColor = 0x0028E0E0;
    private const int AnimationIntervalMs = 240;
    private static bool _animate;
    private static bool _cover;
    private static bool _activatedAtShow;
    private static string? _statusPath;
    private static long _sequence = 1;
    private static WndProcDelegate? _mainProc;
    private static WndProcDelegate? _canvasProc;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam,
                                         UIntPtr subclassId, UIntPtr referenceData);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static IntPtr CountChildFocus(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam,
                                         UIntPtr subclassId, UIntPtr referenceData)
    {
        if (message == 0x0007) _focusGained++; // WM_SETFOCUS
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        _animate = args.Contains("--animate", StringComparer.Ordinal);
        _cover = _animate && args.Contains("--cover", StringComparer.Ordinal);
        var statusArg = Array.IndexOf(args, "--status-file");
        if (_animate && statusArg >= 0 && statusArg + 1 < args.Length)
            _statusPath = Path.GetFullPath(args[statusArg + 1]);

        var hInstance = GetModuleHandle(null);
        _mainProc = MainWndProc;
        _canvasProc = CanvasWndProc;

        Register(MainClass, _mainProc, hInstance);
        Register(CanvasClass, _canvasProc, hInstance);

        // Target uses the same ordinary unowned top-level style as the default
        // Win32 fixture. Only the occluder uses persistent nonactivating styles.
        // The legacy target bit is available solely for a controlled A/B run.
        var legacyStyle = _animate && args.Contains("--legacy-target-style", StringComparer.Ordinal);
        var ex = _cover ? WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW
            : legacyStyle ? WS_EX_NOACTIVATE : 0;
        _hwndMain = CreateWindowExW(ex, MainClass, _animate ? AnimationTitle() : "wbcu 测试目标 (Win32)",
                                    WS_OVERLAPPEDWINDOW, _cover ? 106 : 120, _cover ? 106 : 120,
                                    _cover ? 748 : 720, _cover ? 588 : 560,
                                    IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwndMain == IntPtr.Zero) return;

        ShowWindow(_hwndMain, _animate ? SW_SHOWNOACTIVATE : SW_SHOW);
        if (_animate)
        {
            _activatedAtShow = GetForegroundWindow() == _hwndMain;
            // ShowWindow can inherit the launcher's first-show setting. Make
            // visibility explicit with a second call that cannot activate.
            if (!SetWindowPos(_hwndMain, _cover ? new IntPtr(-1) : IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW))
            {
                DestroyWindow(_hwndMain);
                return;
            }
            _activatedAtShow |= GetForegroundWindow() == _hwndMain;
        }
        UpdateWindow(_hwndMain);
        if (_animate)
        {
            PublishAnimationStatus();
            if (SetTimer(_hwndMain, new UIntPtr(1), AnimationIntervalMs, IntPtr.Zero) == UIntPtr.Zero)
            {
                DestroyWindow(_hwndMain);
                return;
            }
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static void Register(string cls, WndProcDelegate proc, IntPtr hInstance)
    {
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = hInstance,
            hCursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512),
            hbrBackground = (IntPtr)6, // COLOR_WINDOW+1
            lpszClassName = cls,
        };
        RegisterClassExW(ref wc);
    }

    private static IntPtr MainWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_animate) return AnimationWndProc(hWnd, msg, wParam, lParam);
        if (msg == FocusProbeMessage)
            return new IntPtr(wParam.ToInt64() switch
            {
                0 => _focusInstrumentationReady ? FocusProbeCookie : 0,
                1 => _activated,
                2 => _deactivated,
                3 => _focusGained,
                _ => -1,
            });
        if (msg == 0x0006) // WM_ACTIVATE
        {
            if ((wParam.ToInt64() & 0xffff) == 0) _deactivated++;
            else _activated++;
        }
        if (msg == 0x0007) _focusGained++; // WM_SETFOCUS on the top-level window.
        switch (msg)
        {
            case WM_CREATE:
                BuildChildren(hWnd);
                AppendLog("窗口已创建");
                return IntPtr.Zero;

            case WM_COMMAND:
            {
                var id = wParam.ToInt32() & 0xFFFF;
                var code = (wParam.ToInt32() >> 16) & 0xFFFF;

                if (id == ID_BUTTON && code == 0 /* BN_CLICKED */)
                {
                    _buttonClicks++;
                    Refresh();
                    AppendLog($"按钮被点击 #{_buttonClicks}（真实 UI 事件）");
                }
                else if (id == ID_CHECK && code == 0)
                {
                    var state = SendMessageW((IntPtr)lParam, (uint)BM_GETCHECK, IntPtr.Zero, IntPtr.Zero);
                    AppendLog($"复选框状态 → {(state.ToInt64() == 1 ? "勾选" : "未勾选")}");
                }
                else if (id == ID_COMBO && code == 1 /* CBN_SELCHANGE */)
                {
                    var sel = SendMessageW((IntPtr)lParam, (uint)CB_GETCURSEL, IntPtr.Zero, IntPtr.Zero).ToInt64();
                    AppendLog($"下拉框选择 → 索引 {sel}");
                }
                else if (id == ID_EDIT && code == 0x0300 /* EN_CHANGE */)
                {
                    var len = GetWindowTextLengthW((IntPtr)lParam);
                    AppendLog($"输入框长度 → {len}");
                }
                return IntPtr.Zero;
            }

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static string AnimationTitle() => _cover
        ? "wbcu synthetic WGC cover"
        : $"wbcu synthetic WGC #{_sequence}";

    private static uint AnimationColor() => _cover ? CoverColor : AnimationColors[(_sequence - 1) % AnimationColors.Length];

    private static IntPtr AnimationWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0113: // WM_TIMER
                if (!_cover)
                {
                    _sequence++;
                    SetWindowTextW(hwnd, AnimationTitle());
                    InvalidateRect(hwnd, IntPtr.Zero, false);
                    UpdateWindow(hwnd);
                }
                PublishAnimationStatus();
                return IntPtr.Zero;
            case WM_PAINT:
                var ps = new PAINTSTRUCT();
                var hdc = BeginPaint(hwnd, ref ps);
                GetClientRect(hwnd, out var rect);
                var brush = CreateSolidBrush((int)AnimationColor());
                FillRect(hdc, ref rect, brush);
                DeleteObject(brush);
                SetBkMode(hdc, 1);
                SetTextColor(hdc, 0x00FFFFFF);
                var label = AnimationTitle();
                TextOutW(hdc, 16, 16, label, label.Length);
                EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            case WM_ERASEBKGND:
                return new IntPtr(1);
            case WM_DESTROY:
                KillTimer(hwnd, new UIntPtr(1));
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private static void PublishAnimationStatus()
    {
        if (_statusPath is null || _hwndMain == IntPtr.Zero) return;
        GetClientRect(_hwndMain, out var rect);
        var point = new POINT { X = (rect.Right + rect.Left) / 2, Y = (rect.Bottom + rect.Top) / 2 };
        if (!ClientToScreen(_hwndMain, ref point)) return;
        var hit = WindowFromPoint(point);
        GetWindowThreadProcessId(hit, out var hitPid);
        var caption = new StringBuilder(80);
        GetWindowTextW(_hwndMain, caption, caption.Capacity);
        if (!GetWindowRect(_hwndMain, out var outer)) return;
        var state = new
        {
            pid = Environment.ProcessId,
            hwnd = $"0x{_hwndMain.ToInt64():X}",
            role = _cover ? "cover" : "target",
            sequence = _sequence,
            title = caption.ToString(),
            observedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            coveredByPid = hitPid,
            coveredByHwnd = $"0x{hit.ToInt64():X}",
            window = new
            {
                style = $"0x{unchecked((uint)GetWindowLongW(_hwndMain, -16)):X8}",
                extendedStyle = $"0x{unchecked((uint)GetWindowLongW(_hwndMain, -20)):X8}",
                rootHwnd = $"0x{GetAncestor(_hwndMain, 2).ToInt64():X}",
                ownerHwnd = $"0x{GetWindow(_hwndMain, 4).ToInt64():X}",
                visible = IsWindowVisible(_hwndMain),
                minimized = IsIconic(_hwndMain),
                foreground = GetForegroundWindow() == _hwndMain,
                activatedAtShow = _activatedAtShow,
                bounds = new { outer.Left, outer.Top, width = outer.Right - outer.Left, height = outer.Bottom - outer.Top },
            },
        };
        var temp = _statusPath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, _statusPath, overwrite: true);
        }
        catch (IOException) { /* A poll may briefly hold the previous file. The next tick republishes. */ }
    }

    private static IntPtr CanvasWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_LBUTTONDOWN:
            {
                // 自绘画布：没有任何 UIA 语义，只能靠窗口消息命中。
                _canvasClicks++;
                Refresh();
                AppendLog($"画布收到 WM_LBUTTONDOWN #{_canvasClicks}");
                InvalidateRect(hWnd, IntPtr.Zero, true);
                return IntPtr.Zero;
            }
            case WM_PAINT:
            {
                var ps = new PAINTSTRUCT();
                var hdc = BeginPaint(hWnd, ref ps);
                var text = $"画布点击: {_canvasClicks}";
                TextOutW(hdc, 12, 12, text, text.Length);
                EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            case WM_ERASEBKGND:
            {
                var hdc = (IntPtr)wParam;
                GetClientRect(hWnd, out var rc);
                var brush = CreateSolidBrush(0x00F0E8E0);
                FillRect(hdc, ref rc, brush);
                DeleteObject(brush);
                return (IntPtr)1;
            }
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void BuildChildren(IntPtr parent)
    {
        var hInstance = GetModuleHandle(null);
        var font = GetStockObject(DEFAULT_GUI_FONT);

        IntPtr Child(string cls, string text, int id, int x, int y, int w, int h, int style, int exStyle = 0)
        {
            var hwnd = CreateWindowExW(exStyle, cls, text, WS_CHILD | WS_VISIBLE | style,
                                       x, y, w, h, parent, (IntPtr)id, hInstance, IntPtr.Zero);
            SendMessageW(hwnd, (uint)WM_SETFONT, font, (IntPtr)1);
            if (!SetWindowSubclass(hwnd, FocusSubclass, new UIntPtr(1), UIntPtr.Zero))
                _focusInstrumentationReady = false;
            return hwnd;
        }

        // 原生 BUTTON：既支持 UIA InvokePattern，也响应 WM_LBUTTONDOWN
        Child("BUTTON", "点我 (+1)", ID_BUTTON, 20, 20, 140, 34, BS_PUSHBUTTON);

        // 输入框：UIA ValuePattern 可后台写值
        Child("EDIT", "", ID_EDIT, 20, 70, 260, 30, ES_AUTOHSCROLL | ES_LEFT | WS_BORDER);

        // 复选框：UIA TogglePattern
        Child("BUTTON", "启用选项", ID_CHECK, 20, 115, 180, 28, BS_AUTOCHECKBOX);

        // 下拉框：UIA ExpandCollapse/Selection
        var combo = Child("COMBOBOX", "", ID_COMBO, 20, 155, 260, 220, CBS_DROPDOWNLIST | WS_VSCROLL);
        foreach (var item in new[] { "选项 A", "选项 B", "选项 C" })
        {
            SendMessageW(combo, (uint)CB_ADDSTRING, IntPtr.Zero, Marshal.StringToHGlobalUni(item));
        }
        SendMessageW(combo, (uint)CB_SETCURSEL, IntPtr.Zero, IntPtr.Zero);

        // 滚动列表：UIA ScrollPattern / 消息滚轮
        var list = Child("LISTBOX", "", ID_LIST, 310, 20, 360, 180, WS_BORDER | WS_VSCROLL | LBS_NOTIFY);
        for (var i = 1; i <= 40; i++)
        {
            SendMessageW(list, (uint)LB_ADDSTRING, IntPtr.Zero, Marshal.StringToHGlobalUni($"列表项 {i:00}"));
        }

        // 自绘画布：没有 UIA 语义，只能用消息投递验证
        _hwndCanvas = CreateWindowExW(WS_EX_CLIENTEDGE, CanvasClass, "", WS_CHILD | WS_VISIBLE,
                                      310, 215, 360, 80, parent, (IntPtr)ID_CANVAS, hInstance, IntPtr.Zero);
        SendMessageW(_hwndCanvas, (uint)WM_SETFONT, font, (IntPtr)1);

        // 结果区：验证读取的就是这个元素
        _hwndResult = Child("STATIC", "", ID_RESULT, 20, 215, 270, 28, SS_LEFT);

        // 日志区（只读多行 Edit）
        _hwndLog = CreateWindowExW(WS_EX_CLIENTEDGE, "EDIT", "",
                                   WS_CHILD | WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_READONLY | ES_AUTOVSCROLL,
                                   20, 310, 650, 190, parent, (IntPtr)ID_LOG, hInstance, IntPtr.Zero);
        SendMessageW(_hwndLog, (uint)WM_SETFONT, font, (IntPtr)1);

        if (!SetWindowSubclass(_hwndCanvas, FocusSubclass, new UIntPtr(1), UIntPtr.Zero) ||
            !SetWindowSubclass(_hwndLog, FocusSubclass, new UIntPtr(1), UIntPtr.Zero))
            _focusInstrumentationReady = false;
        Refresh();
    }

    /// <summary>把可验证状态写到 Static 上（UIA Name 会读到这段文字）。</summary>
    private static void Refresh()
    {
        var text = $"结果: 按钮={_buttonClicks} 画布={_canvasClicks}";
        SetWindowTextW(_hwndResult, text);
        SetWindowTextW(_hwndMain, $"wbcu 测试目标 (Win32) — 按钮={_buttonClicks} 画布={_canvasClicks}");
    }

    private static void AppendLog(string line)
    {
        if (LogLines.Count > 200) LogLines.RemoveAt(0);
        LogLines.Add($"{DateTime.Now:HH:mm:ss.fff} {line}");
        if (_hwndLog != IntPtr.Zero)
        {
            SetWindowTextW(_hwndLog, string.Join("\r\n", LogLines));
            var len = GetWindowTextLengthW(_hwndLog);
            SendMessageW(_hwndLog, (uint)EM_SETSEL, (IntPtr)len, (IntPtr)len);
        }
    }

    // ---------------- P/Invoke ----------------

    private const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_BORDER = 0x00800000;
    private const int WS_VSCROLL = 0x00200000;
    private const int WS_EX_CLIENTEDGE = 0x00000200;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int ES_MULTILINE = 0x0004;
    private const int ES_READONLY = 0x0800;
    private const int ES_AUTOVSCROLL = 0x0040;
    private const int ES_AUTOHSCROLL = 0x0080;
    private const int ES_LEFT = 0x0000;
    private const int BS_PUSHBUTTON = 0x00000000;
    private const int BS_AUTOCHECKBOX = 0x00000003;
    private const int CBS_DROPDOWNLIST = 0x0003;
    private const int LBS_NOTIFY = 0x0001;
    private const int SS_LEFT = 0x00000000;
    private const int SW_SHOW = 5;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_CREATE = 0x0001;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_SETFONT = 0x0030;
    private const int DEFAULT_GUI_FONT = 17;
    private const int CB_ADDSTRING = 0x0143;
    private const int CB_SETCURSEL = 0x014E;
    private const int CB_GETCURSEL = 0x0147;
    private const int LB_ADDSTRING = 0x0180;
    private const int BM_GETCHECK = 0x00F0;
    private const int EM_SETSEL = 0x00B1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        public IntPtr rgbReserved0, rgbReserved1, rgbReserved2, rgbReserved3;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint relation);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint interval, IntPtr callback);
    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder buffer, int length);
    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string cls, string name, int style,
                                                 int x, int y, int w, int h,
                                                 IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(IntPtr hWnd, string text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr inst, IntPtr name);

    // GetStockObject 在 gdi32.dll，不是 user32.dll。
    // 声明错 DLL 不会编译报错，只会在启动时抛 EntryPointNotFoundException（真机回执里就是这么崩的）。
    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int id);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, ref PAINTSTRUCT ps);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT ps);

    // TextOutW 也在 gdi32.dll。与上面的 GetStockObject 同一类错误：
    // 声明错 DLL 编译期无感，运行时才抛 EntryPointNotFoundException。
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool TextOutW(IntPtr hdc, int x, int y, string s, int len);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rc);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr rc, bool erase);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref RECT rc, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
}
