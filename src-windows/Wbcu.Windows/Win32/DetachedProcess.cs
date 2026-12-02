using System.Runtime.InteropServices;
using System.Text;

namespace Wbcu.Windows.Win32;

/// <summary>Start an engine-owned helper without retaining the caller's redirected pipe handles.</summary>
internal static class DetachedProcess
{
    // Only our own executable and the internal helper entry points can be launched here.
    internal static int? Start(params string[] arguments)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || arguments.Length < 2 ||
            arguments[0] is not ("__worker" or "ghost" or "trace")) return null;
        // All helper arguments are fixed tokens or validated IDs. No shell parses this command line.
        if (arguments.Any(value => value.Length == 0 || value.Any(ch =>
            !char.IsLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))) return null;
        var command = new StringBuilder().Append('"').Append(executable).Append('"');
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.Append(" \"").Append(typeof(DetachedProcess).Assembly.Location).Append('"');
        foreach (var argument in arguments) command.Append(' ').Append(argument);
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        const uint createNoWindow = 0x08000000;
        if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false, createNoWindow,
                IntPtr.Zero, null, ref startup, out var process)) return null;
        CloseHandle(process.Thread);
        CloseHandle(process.Process);
        return process.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedLength;
        public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder command,
        IntPtr processSecurity, IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
