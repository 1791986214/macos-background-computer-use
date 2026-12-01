using System.Runtime.InteropServices;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Input;

/// <summary>
/// 「这次操作有没有打扰用户」的客观取证。
///
/// 这是本项目的核心承诺之一，所以它必须是**测量**出来的，不是声明出来的：
///   前台窗口变了吗？（GetForegroundWindow 前后对比）
///   真实鼠标动了吗？（GetCursorPos 前后对比）
///   期间有没有真实硬件输入？（GetLastInputInfo 的年龄）
/// 三个字段都允许是 null —— 表示「没测到」，绝不用 true 填充未知。
/// </summary>
public sealed class SafetySnapshot
{
    private IntPtr Foreground { get; init; }
    private Native.POINT? Cursor { get; init; }
    private long LastInputAgeMs { get; init; }

    public static SafetySnapshot Take() => new()
    {
        Foreground = Native.GetForegroundWindow(),
        Cursor = Native.GetCursorPos(out var point) ? point : null,
        LastInputAgeMs = Native.LastInputAgeMs(),
    };

    public Dictionary<string, object?> Compare(SafetySnapshot after, Wbcu.Contract.ResultEnvelope result)
    {
        result.FrontAppPreserved = Foreground == IntPtr.Zero || after.Foreground == IntPtr.Zero
            ? null : Foreground == after.Foreground;
        result.PhysicalCursorPreserved = Cursor is { } a && after.Cursor is { } b
            ? a.X == b.X && a.Y == b.Y : null;

        return new()
        {
            ["foregroundBefore"] = Handle(Foreground),
            ["foregroundAfter"] = Handle(after.Foreground),
            ["cursorBefore"] = Coordinates(Cursor),
            ["cursorAfter"] = Coordinates(after.Cursor),
            ["lastInputAgeMs"] = LastInputAgeMs < 0 ? null : LastInputAgeMs,
            ["frontAppPreserved"] = result.FrontAppPreserved,
            ["physicalCursorPreserved"] = result.PhysicalCursorPreserved,
        };
    }

    private static string? Handle(IntPtr hwnd) => hwnd == IntPtr.Zero ? null : $"0x{hwnd:X}";
    private static int[]? Coordinates(Native.POINT? pt) => pt is { } p ? new[] { p.X, p.Y } : null;

}

/// <summary>
/// 一次投递的结果。字段口径与 macOS 的 ActionOutcome 一一对应：
///   delivered  事件有没有真的进到目标
///   changed    UI 有没有真的变（null = 没验证）
///   ok         最终裁决：验证优先，未验证时退化为 delivered
///   method     uia_invoke / uia_setvalue / wm_message / global_input
/// </summary>
public sealed class ActionOutcome
{
    public bool Ok { get; set; }
    public bool Delivered { get; set; }
    public bool? Changed { get; set; }
    public string Method { get; set; } = "none";
    public string FailureReason { get; set; } = "";
    public bool Escalated { get; set; }
    public string UiaError { get; set; } = "";
    public double DispatchMs { get; set; }
    public List<string> Notes { get; } = new();

    public static ActionOutcome Fail(string reason, string method = "none") => new()
    {
        Ok = false,
        Delivered = false,
        Method = method,
        FailureReason = reason,
    };
}

/// <summary>
/// Win32 全局输入注入（SendInput）。
///
/// 只在 `--allow-global` 显式授权时使用。理由：
/// SendInput 把事件写进**系统全局输入队列**，它会真的移动/点击用户的鼠标，
/// 也会进入用户当前正在用的任何窗口。它不是「虚拟鼠标」，
/// 把它当作后台操作的默认手段，就是在拿用户的输入当赌注。
/// </summary>
public static class GlobalInput
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    /// <summary>
    /// 用 SendInput 逐字符注入 Unicode 文本。走 KEYEVENTF_UNICODE，不经过输入法，
    /// 因此中文可以直接送达（不需要切换 IME）。
    ///
    /// 前提：目标控件已经有键盘焦点。调用方必须先点进那个输入框——本方法不做聚焦，
    /// 也不会替调用方去点，避免"以为在输入框里打字、实际敲到了别的窗口"。
    /// 会占用用户的键盘输入流，只能在显式授权（--allow-global）下使用。
    /// </summary>
    public static bool TypeText(IntPtr windowHwnd, string text)
    {
        foreach (var ch in text)
        {
            if (Native.GetForegroundWindow() != windowHwnd) return false;
            var inputs = new INPUT[2];

            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].U.ki = new KEYBDINPUT
            {
                wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE, time = 0, dwExtraInfo = IntPtr.Zero,
            };

            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].U.ki = new KEYBDINPUT
            {
                wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, time = 0, dwExtraInfo = IntPtr.Zero,
            };

            if (SendInput(2, inputs, Marshal.SizeOf<INPUT>()) != 2) return false;
            Thread.Sleep(8);
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    /// <summary>把真实光标移到屏幕坐标并点击。会挪动用户的鼠标——调用方必须已经拿到显式授权。</summary>
    public static bool Click(int screenX, int screenY)
    {
        var vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        var vy = GetSystemMetrics(77);
        var vw = GetSystemMetrics(78);
        var vh = GetSystemMetrics(79);
        if (vw <= 0 || vh <= 0) return false;

        var nx = (int)Math.Round((screenX - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((screenY - vy) * 65535.0 / Math.Max(1, vh - 1));

        var inputs = new[]
        {
            Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny, 0),
            Mouse(MOUSEEVENTF_LEFTDOWN, 0, 0, 0),
            Mouse(MOUSEEVENTF_LEFTUP, 0, 0, 0),
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    public static bool Key(ushort vk, bool up)
    {
        var inputs = new[] { KeyInput(vk, up) };
        return SendInput(1, inputs, Marshal.SizeOf<INPUT>()) == 1;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static INPUT Mouse(uint flags, int dx, int dy, uint data) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
    };

    private static INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } },
    };
}
