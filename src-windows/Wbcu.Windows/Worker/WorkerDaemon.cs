using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Wbcu.Windows.Capture;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Worker;

/// <summary>Current-user capture worker. UIA and input actions stay in the caller process.</summary>
public static class WorkerDaemon
{
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();
    private static readonly HashSet<IntPtr> InFlight = new();
    private static readonly object TargetGate = new();

    public static int Run(string pipeName, CancellationToken ct)
    {
        if (!WorkerPipe.IsValidName(pipeName)) return 1;

        using var singleton = new Mutex(false, @"Local\wbcu-worker-" + pipeName);
        try
        {
            if (!singleton.WaitOne(0)) return 0;
        }
        catch (AbandonedMutexException) { }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        const int listeners = 4;
        var servers = new List<NamedPipeServerStream>();
        Task[] loops = [];
        var pidFile = PidFile(pipeName);
        var published = false;
        try
        {
            for (var slot = 0; slot < listeners; slot++)
            {
                var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
                if (slot == 0) options |= PipeOptions.FirstPipeInstance;
                servers.Add(new NamedPipeServerStream(pipeName, PipeDirection.InOut, listeners,
                    PipeTransmissionMode.Byte, options));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(pidFile)!);
            File.WriteAllText(pidFile, Environment.ProcessId.ToString());
            published = true;
            Log(pipeName, $"start pid={Environment.ProcessId} listeners={listeners}");

            loops = servers.Select(server => Task.Run(() => ListenLoop(server, pipeName, lifetime))).ToArray();
            using var sweep = new Timer(_ => LiveCaptureRegistry.SweepIdle(), null, 5000, 5000);
            lifetime.Token.WaitHandle.WaitOne();
            return 0;
        }
        catch (Exception ex)
        {
            Log(pipeName, "start: " + ex.Message);
            return 1;
        }
        finally
        {
            lifetime.Cancel();
            foreach (var server in servers) server.Dispose();
            // PrintWindow and some GPU drivers can block in unmanaged code. Do
            // not wait indefinitely or dispose a context still in a request.
            try
            {
                if (Task.WaitAll(loops, 1000)) LiveCaptureRegistry.DropAll();
            }
            catch (AggregateException) { }
            if (published)
            {
                try { File.Delete(pidFile); } catch { }
                Log(pipeName, "stopped");
            }
            singleton.ReleaseMutex();
        }
    }

    private static async Task ListenLoop(NamedPipeServerStream server, string pipeName, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                connected = true;
                await ServeConnection(server, lifetime).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or ObjectDisposedException)
            {
                if (!ct.IsCancellationRequested && ex is not OperationCanceledException)
                    Log(pipeName, "connection: " + ex.GetType().Name);
            }
            finally
            {
                if (connected && !ct.IsCancellationRequested)
                {
                    try { server.Disconnect(); }
                    catch (IOException) { }
                    catch (InvalidOperationException) { }
                }
            }
        }
    }

    private static async Task ServeConnection(NamedPipeServerStream server, CancellationTokenSource lifetime)
    {
        var reader = new WorkerPipe.Reader(server);
        while (!lifetime.IsCancellationRequested)
        {
            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            readBudget.CancelAfter(2000);
            using var doc = await reader.ReadAsync(readBudget.Token).ConfigureAwait(false);
            if (doc is null) return;
            var root = doc.RootElement;
            var shutdown = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("op", out var op) && op.ValueKind == JsonValueKind.String
                && op.GetString() == "shutdown";

            Dictionary<string, object?> reply;
            try
            {
                reply = Dispatch(root);
            }
            catch (Exception ex)
            {
                reply = Fail("worker_dispatch_failed", ex.GetType().Name + ": " + ex.Message);
            }

            using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            writeBudget.CancelAfter(1500);
            await WorkerPipe.WriteAsync(server, reply, writeBudget.Token).ConfigureAwait(false);
            if (shutdown)
            {
                lifetime.Cancel();
                return;
            }
        }
    }

    private static bool TryEnter(IntPtr hwnd)
    {
        lock (TargetGate) return InFlight.Add(hwnd);
    }

    private static void Leave(IntPtr hwnd)
    {
        lock (TargetGate) InFlight.Remove(hwnd);
    }

    private static void Log(string pipeName, string msg)
    {
        try
        {
            var path = PidFile(pipeName).Replace(".pid", ".log");
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private static Dictionary<string, object?> Dispatch(JsonElement req)
    {
        var op = req.TryGetProperty("op", out var o) ? o.GetString() ?? "" : "";

        switch (op)
        {
            case "ping":
                return Ok(new()
                {
                    ["version"] = typeof(WorkerDaemon).Assembly.GetName().Version?.ToString() ?? "0",
                    ["pid"] = Environment.ProcessId,
                    ["uptimeMs"] = (long)Uptime.Elapsed.TotalMilliseconds,
                    ["sessions"] = LiveCaptureRegistry.ActiveCount,
                });

            case "status":
                return Ok(new()
                {
                    ["pid"] = Environment.ProcessId,
                    ["uptimeMs"] = (long)Uptime.Elapsed.TotalMilliseconds,
                    ["captureSessions"] = LiveCaptureRegistry.ActiveCount,
                    ["workingSetMB"] = Math.Round(Environment.WorkingSet / 1048576.0, 1),
                });

            case "capture":
            {
                var hwnd = ParseHwnd(req.TryGetProperty("hwnd", out var h) ? h.GetString() : null);
                if (hwnd == IntPtr.Zero)
                    return Fail("bad_args", "需要 hwnd");

                if (!TryEnter(hwnd)) return Fail("worker_target_busy", "该窗口已有捕获操作");
                try { return Capture(hwnd, req); }
                finally { Leave(hwnd); }
            }

            case "drop":
            {
                var hwnd = ParseHwnd(req.TryGetProperty("hwnd", out var h2) ? h2.GetString() : null);
                if (hwnd == IntPtr.Zero) return Ok(new() { ["dropped"] = false });
                if (!TryEnter(hwnd)) return Fail("worker_target_busy", "该窗口已有捕获操作");
                try { LiveCaptureRegistry.Drop(hwnd); }
                finally { Leave(hwnd); }
                return Ok(new() { ["dropped"] = true });
            }

            case "shutdown":
                return new Dictionary<string, object?> { ["ok"] = true };

            default:
                return Fail("bad_op", $"未知 op：{op}");
        }
    }

    private static Dictionary<string, object?> Capture(IntPtr hwnd, JsonElement request)
    {
        var path = request.TryGetProperty("out", out var output) && output.ValueKind != JsonValueKind.Null
            ? output.GetString() : null;
        var expectedPid = request.TryGetProperty("expectedPid", out var pidField) && pidField.ValueKind != JsonValueKind.Null
            ? pidField.GetInt32() : 0;
        long deadline = request.TryGetProperty("deadlineUnixMs", out var deadlineField) ? deadlineField.GetInt64() : 0;
        bool Expired() => deadline != 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline;

        if (Expired()) return Fail("worker_request_failed", "捕获请求已超时");
        var thread = Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (thread == 0 || (expectedPid > 0 && expectedPid != pid))
            return Fail("target_mismatch", "窗口已失效或已改变所属进程");

        var dpi = Native.GetDpiForWindow(hwnd);
        var sw = Stopwatch.StartNew();
        // The named-pipe continuation can run on any ThreadPool thread.
        // Initialize WinRT on the thread that actually calls WGC.
        using var runtime = new CaptureRuntimeScope();
        var result = WindowCapture.Capture(hwnd);
        var captureMs = sw.Elapsed.TotalMilliseconds;
        if (Expired()) return Fail("worker_request_failed", "捕获请求已超时");
        if (Native.GetWindowThreadProcessId(hwnd, out var afterPid) != thread || afterPid != pid
            || (result.TargetPid > 0 && result.TargetPid != pid)
            || Native.GetDpiForWindow(hwnd) != dpi)
            return Fail("target_mismatch", "捕获期间窗口所属进程、线程或 DPI 发生变化");

        var data = new Dictionary<string, object?>
        {
            ["width"] = result.Width,
            ["height"] = result.Height,
            ["method"] = result.Method,
            ["captureMs"] = Math.Round(captureMs, 2),
            ["targetHwnd"] = result.TargetHwnd,
            ["targetPid"] = result.TargetPid,
            ["frameId"] = result.FrameId,
            ["frameTimestamp"] = result.FrameTimestamp,
            ["frameAgeMs"] = result.FrameAgeMs,
            ["captureGeneration"] = result.CaptureGeneration,
            ["contentSize"] = $"{result.Width}x{result.Height}",
            ["dpi"] = dpi == 0 ? result.Dpi : (int)dpi,
            ["isStale"] = result.IsStale,
        };

        if (result.FrameClock is not null) data["frameClock"] = result.FrameClock;

        if (result.Ok && !string.IsNullOrEmpty(path))
        {
            string? temp = null;
            try
            {
                var png = result.ToPng();
                var full = Path.GetFullPath(path);
                var dir = Path.GetDirectoryName(full)!;
                Directory.CreateDirectory(dir);
                temp = Path.Combine(dir, ".wbcu-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(temp, png);
                if (Expired()) return Fail("worker_request_failed", "输出期间捕获请求已超时");
                File.Move(temp, full, overwrite: true);
                data["out"] = path;
                data["bytes"] = png.Length;
            }
            catch (Exception ex)
            {
                var reason = ex.GetType().Name + ": " + ex.Message;
                data["writeError"] = reason;
                var failed = Fail("worker_output_failed", reason);
                failed["data"] = data;
                return failed;
            }
            finally
            {
                if (temp != null)
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        var reply = new Dictionary<string, object?> { ["ok"] = result.Ok, ["method"] = result.Method, ["data"] = data };
        if (result.Warnings.Count > 0) reply["warnings"] = result.Warnings.ToArray();
        if (!result.Ok) reply["failureReason"] = result.Failure;
        return reply;
    }

    private static IntPtr ParseHwnd(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return IntPtr.Zero;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out var v)
                ? new IntPtr(v) : IntPtr.Zero;
        }
        return long.TryParse(s, out var n) ? new IntPtr(n) : IntPtr.Zero;
    }

    private static Dictionary<string, object?> Ok(Dictionary<string, object?> data) =>
        new() { ["ok"] = true, ["data"] = data };

    private static Dictionary<string, object?> Fail(string code, string reason) =>
        new() { ["ok"] = false, ["errorCode"] = code, ["failureReason"] = reason };

    public static string PidFile(string pipeName)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wbcu", "worker");
        return Path.Combine(dir, pipeName + ".pid");
    }
}
