using System.Diagnostics;
using System.Text.Json;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Worker;

public sealed record WorkerCapture(
    bool Ok, string Method, int Width, int Height, string? Failure, string[] Warnings,
    string? TargetHwnd = null, int TargetPid = 0, long FrameId = 0,
    string? FrameTimestamp = null, long FrameAgeMs = 0, long CaptureGeneration = 0,
    string? ContentSize = null, int Dpi = 96, bool IsStale = false, string? FailureCode = null);

/// <summary>
/// CLI 侧的 Worker 客户端。
///
/// 行为约定：
///   - 每次操作先尝试连上常驻 Worker（超时很短，连不上就当场回落本地执行）。
///   - 连接前失败允许调用方回落。连接后丢失的回执保留为未知结果，避免重复写文件。
/// </summary>
public static class WorkerClient
{
    /// <summary>按当前用户名隔离管道，避免多用户会话互相串。</summary>
    public static string PipeName => WorkerPipe.Name;

    private static readonly object Gate = new();
    private static long _lastStartAttemptMs;

    /// <summary>Worker 是否活着（用 ping 探测，2 秒缓存由调用方控制）。</summary>
    public static bool IsAlive(int timeoutMs = 40)
    {
        using var reply = SendRaw(new { op = "ping" }, timeoutMs, timeoutMs).Reply;
        return reply is not null && IsOk(reply.RootElement);
    }

    /// <summary>确保 Worker 在跑。首次调用会拉起后台进程；后续只是探测。</summary>
    public static bool Ensure(int timeoutMs = 40)
    {
        if (IsAlive(timeoutMs)) return true;

        // 避免高并发下同时拉多个 worker
        lock (Gate)
        {
            if (Environment.TickCount64 - _lastStartAttemptMs < 1500) return false;
            _lastStartAttemptMs = Environment.TickCount64;

            try
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;

                using var startup = new Mutex(false, @"Local\wbcu-worker-start-" + PipeName);
                var acquired = false;
                try
                {
                    try { acquired = startup.WaitOne(4000); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return IsAlive(timeoutMs);
                    if (IsAlive(timeoutMs)) return true;

                    if (DetachedProcess.Start("__worker", "--pipe", PipeName) is null) return false;

                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 3500)
                    {
                        if (IsAlive(250)) return true;
                        Thread.Sleep(50);
                    }
                    return false;
                }
                finally
                {
                    if (acquired) startup.ReleaseMutex();
                }
            }
            catch
            {
                return false;
            }
        }
    }

    public static WorkerCapture? Capture(IntPtr hwnd, string? outPath, int timeoutMs = 150,
        int? expectedPid = null)
    {
        const int responseMs = 3000;
        var (reply, connected) = SendRaw(new
        {
            op = "capture",
            hwnd = "0x" + hwnd.ToInt64().ToString("X"),
            @out = outPath,
            expectedPid,
            deadlineUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + timeoutMs + responseMs,
        }, timeoutMs, responseMs);

        if (reply is not { } doc)
            return connected
                ? new WorkerCapture(false, "worker", 0, 0, "请求已连接，未收到有效回执", [], FailureCode: "worker_request_failed")
                : null;

        try
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var verdict)
                || verdict.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid worker reply");
            var ok = verdict.GetBoolean();
            var method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "worker" : "worker";
            var data = root.TryGetProperty("data", out var d) ? d : default;

            var w = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("width", out var we) ? we.GetInt32() : 0;
            var h = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("height", out var he) ? he.GetInt32() : 0;

            string? failure = root.TryGetProperty("failureReason", out var fr) ? fr.GetString() : null;

            var warnings = new List<string>();
            if (root.TryGetProperty("warnings", out var wa) && wa.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in wa.EnumerateArray())
                {
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) warnings.Add("[worker] " + s);
                }
            }

            string? Str(string name) =>
                data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString() : null;
            long Num(string name) =>
                data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number
                    ? (e.TryGetInt64(out var l) ? l : (long)e.GetDouble()) : 0;
            bool Bool(string name) =>
                data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.True;

            var failureCode = root.TryGetProperty("errorCode", out var fc) ? fc.GetString() : null;
            if (ok && !string.IsNullOrEmpty(outPath)
                && (Str("out") is null || Num("bytes") <= 0 || Str("writeError") is not null))
            {
                ok = false;
                failure = Str("writeError") ?? "Worker 未确认 PNG 已写入";
                failureCode = "worker_output_failed";
            }

            return new WorkerCapture(
                ok, method, w, h, failure, warnings.ToArray(),
                TargetHwnd: Str("targetHwnd"),
                TargetPid: (int)Num("targetPid"),
                FrameId: Num("frameId"),
                FrameTimestamp: Str("frameTimestamp"),
                FrameAgeMs: Num("frameAgeMs"),
                CaptureGeneration: Num("captureGeneration"),
                ContentSize: Str("contentSize"),
                Dpi: (int)(Num("dpi") is 0 ? 96 : Num("dpi")),
                IsStale: Bool("isStale"), FailureCode: failureCode);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or FormatException)
        {
            return new WorkerCapture(false, "worker", 0, 0, "Worker 回执无效", [], FailureCode: "worker_request_failed");
        }
        finally
        {
            doc.Dispose();
        }
    }

    public static bool Shutdown(int timeoutMs = 200)
    {
        using var reply = SendRaw(new { op = "shutdown" }, timeoutMs, 2000).Reply;
        return reply is not null && IsOk(reply.RootElement);
    }

    private static bool IsOk(JsonElement root) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    private static (JsonDocument? Reply, bool Connected) SendRaw(object op, int connectMs, int responseMs) =>
        WorkerPipe.RequestAsync(PipeName, op, connectMs, responseMs).GetAwaiter().GetResult();
}
