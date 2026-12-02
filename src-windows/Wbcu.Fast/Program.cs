using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wbcu.Windows.Worker;

namespace Wbcu.Fast;

/// <summary>
/// 热路径客户端：只做「解析参数 → 连 Worker → 发一条 JSON → 打印结果」。
///
/// 刻意不引用任何 COM / WinRT / UIA 程序集 —— 那正是 wbcu 冷启动 750–1180ms 的来源。
///
/// 用法：
///   wbcuf capture --id s2611xxxx --out shot.png [--json]
///   wbcuf capture --hwnd 0x1A2B3C --out shot.png
///   wbcuf ping
///   wbcuf status
///
/// 退出码：
///   0  成功
///   2  Worker 不可用（调用方应回退到 wbcu）—— 输出里带 fallbackReason
///   1  其它失败
/// </summary>
public static class Program
{
    private static string PipeName => WorkerPipe.Name;

    private sealed record Target(string Hwnd, int? Pid);

    public static int Main(string[] argv)
    {
        var t0 = Stopwatch.GetTimestamp();

        if (argv.Length == 0 || argv[0] is "-h" or "--help")
        {
            Console.WriteLine("wbcuf capture --id <session>|--hwnd <0x..> --out <path>");
            Console.WriteLine("wbcuf version | ping | status");
            return 0;
        }

        var cmd = argv[0];
        if (cmd == "version")
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown");
            return 0;
        }
        var opt = ParseOptions(argv.Skip(1));

        try
        {
            return cmd switch
            {
                "ping" => Send(new { op = "ping" }),
                "status" => Send(new { op = "status" }),
                "capture" => Capture(opt, t0),
                "bench" => Bench(opt),
                _ => Error("unknown_command", $"未知命令：{cmd}"),
            };
        }
        catch (Exception ex)
        {
            return Error("client_error", ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Measure the same read-only request with a new or persistent pipe connection.</summary>
    private static int Bench(Dictionary<string, string> opt)
    {
        if (!int.TryParse(opt.GetValueOrDefault("n", "1000"), out var n) || n is < 1 or > 10000)
            return Error("bad_args", "--n 需要 1 到 10000 的整数");
        var op = opt.GetValueOrDefault("op", "ping");
        var mode = opt.GetValueOrDefault("connection", "reconnect");
        if (op is not ("ping" or "status" or "capture") || mode is not ("reuse" or "reconnect"))
            return Error("bad_args", "仅支持 ping/status/capture 和 reuse/reconnect");

        var target = op == "capture" ? ResolveTarget(opt) : null;
        if (op == "capture" && target is null) return Error("bad_args", "需要有效的 --id 或 --hwnd");

        object payload = target is null ? new { op } : new { op, hwnd = target.Hwnd, expectedPid = target.Pid };
        var times = new List<double>(n);
        var backendTimes = new List<double>(n);
        var methods = new Dictionary<string, int>();
        var fails = 0;
        var staleFrames = 0;
        var maxFrameAge = 0L;
        var liveGeneration = 0L;
        var liveFrame = 0L;
        var generations = new HashSet<long>();
        var swAll = Stopwatch.StartNew();
        NamedPipeClientStream? pipe = null;
        WorkerPipe.Reader? reader = null;

        try
        {
            for (var i = 0; i < n; i++)
            {
                var t = Stopwatch.GetTimestamp();
                JsonDocument? reply = null;
                if (mode == "reconnect")
                {
                    reply = SendRaw(payload, 300, 3500).Reply;
                }
                else
                {
                    try
                    {
                        if (pipe is null)
                        {
                            pipe = WorkerPipe.Client(PipeName);
                            pipe.Connect(300);
                            reader = new WorkerPipe.Reader(pipe);
                        }
                        reply = WorkerPipe.ExchangeAsync(pipe, reader!, payload, 3500).GetAwaiter().GetResult();
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException
                                               or JsonException or UnauthorizedAccessException)
                    {
                        // The next sample is independent. Never reissue a lost request.
                    }
                    if (reply is null)
                    {
                        pipe?.Dispose();
                        pipe = null;
                    }
                }

                times.Add(Elapsed(t));
                using (reply)
                {
                    if (reply is null || !IsOk(reply.RootElement))
                    {
                        fails++;
                        continue;
                    }
                    var root = reply.RootElement;
                    if (op == "capture" && root.TryGetProperty("data", out var data))
                    {
                        var method = root.GetProperty("method").GetString() ?? "unknown";
                        methods[method] = methods.GetValueOrDefault(method) + 1;
                        backendTimes.Add(data.GetProperty("captureMs").GetDouble());
                        maxFrameAge = Math.Max(maxFrameAge, data.GetProperty("frameAgeMs").GetInt64());
                        if (data.GetProperty("isStale").GetBoolean()) staleFrames++;
                        var identityOk = data.GetProperty("targetHwnd").GetString() == target!.Hwnd
                            && data.GetProperty("targetPid").GetInt32() > 0
                            && data.GetProperty("dpi").GetInt32() > 0;
                        if (method == "graphics_capture_live")
                        {
                            var generation = data.GetProperty("captureGeneration").GetInt64();
                            var frame = data.GetProperty("frameId").GetInt64();
                            identityOk &= generation > 0 && frame > 0
                                && (generation != liveGeneration || frame >= liveFrame)
                                && DateTimeOffset.TryParse(data.GetProperty("frameTimestamp").GetString(), out _);
                            liveGeneration = generation;
                            liveFrame = frame;
                            generations.Add(generation);
                        }
                        if (!identityOk) fails++;
                    }
                }
            }
        }
        finally
        {
            pipe?.Dispose();
        }

        swAll.Stop();
        times.Sort();
        var result = new
        {
            ok = fails == 0,
            data = new
            {
                op, n, fail = fails, failRate = Math.Round(fails * 100.0 / n, 2) + "%",
                connection = mode,
                p50 = Percentile(times, 50),
                p95 = Percentile(times, 95),
                p99 = Percentile(times, 99),
                max = Math.Round(times[^1], 2),
                min = Math.Round(times[0], 2),
                avg = Math.Round(times.Average(), 2),
                backendP50 = Percentile(backendTimes, 50),
                backendP95 = Percentile(backendTimes, 95),
                captureMethods = methods, staleFrames, maxFrameAgeMs = maxFrameAge, liveGenerations = generations.Count,
                wallMs = Math.Round(swAll.Elapsed.TotalMilliseconds, 1),
                pipe = PipeName,
            },
        };

        Console.WriteLine(JsonSerializer.Serialize(result));
        return fails == 0 ? 0 : 1;
    }

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        return Math.Round(values.Order().ElementAt((int)Math.Ceiling(values.Count * percentile / 100) - 1), 2);
    }

    private static int Capture(Dictionary<string, string> opt, long t0)
    {
        if (opt.ContainsKey("id") && opt.ContainsKey("hwnd"))
            return Error("bad_args", "只能指定 --id 或 --hwnd");
        var target = ResolveTarget(opt);
        if (target is null)
            return opt.TryGetValue("id", out var sid)
                ? Error("session_not_found", $"会话 {sid} 不存在或已失效")
                : Error("bad_args", "需要有效的 --hwnd 或 --id");

        var outPath = opt.GetValueOrDefault("out");
        if (string.IsNullOrEmpty(outPath))
        {
            var dir = Path.Combine(Path.GetTempPath(), "wbcu");
            outPath = Path.Combine(dir, $"shot-{DateTime.Now:HHmmss}-{target.Hwnd[2..]}.png");
        }
        else
        {
            outPath = Path.GetFullPath(outPath);
        }

        const int responseMs = 3000;
        const int connectMs = 120;
        var (reply, connected) = SendRaw(new
        {
            op = "capture", hwnd = target.Hwnd, expectedPid = target.Pid,
            @out = outPath,
            deadlineUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + responseMs + connectMs,
        }, connectMs, responseMs);
        if (reply is not null && IsOk(reply.RootElement)
            && (!reply.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("bytes", out var bytes)
                || !bytes.TryGetInt32(out var length) || length <= 0))
        {
            reply.Dispose();
            return Error("worker_output_failed", "Worker 未确认 PNG 已写入");
        }
        return ReplyOrFailure(reply, connected, t0);
    }

    private static int Send(object payload)
    {
        var t0 = Stopwatch.GetTimestamp();
        var (reply, connected) = SendRaw(payload, 120, 500);
        return ReplyOrFailure(reply, connected, t0);
    }

    private static int ReplyOrFailure(JsonDocument? reply, bool connected, long t0)
    {
        using (reply)
        {
            if (!connected) return Error("worker_unreachable", "Worker 未运行或管道不可达", exit: 2);
            if (reply is null || reply.RootElement.ValueKind != JsonValueKind.Object)
                return Error("worker_request_failed", "Worker 未返回有效回执");
            Emit(reply.RootElement, Elapsed(t0));
            return IsOk(reply.RootElement) ? 0 : 1;
        }
    }

    private static bool IsOk(JsonElement root) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    private static void Emit(JsonElement root, double clientMs)
    {
        var doc = root.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        doc["transport"] = new { client = "wbcuf", clientMs = Math.Round(clientMs, 2), pipe = PipeName };
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine(JsonSerializer.Serialize(doc));
    }

    private static int Error(string code, string reason, int exit = 1)
    {
        var doc = new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["errorCode"] = code,
            ["failureReason"] = reason,
            ["fallback"] = exit == 2 ? "use wbcu" : null,
        };
        Console.WriteLine(JsonSerializer.Serialize(doc));
        return exit;
    }

    private static double Elapsed(long t0) =>
        (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    private static (JsonDocument? Reply, bool Connected) SendRaw(object payload, int timeoutMs, int responseMs) =>
        WorkerPipe.RequestAsync(PipeName, payload, timeoutMs, responseMs).GetAwaiter().GetResult();

    private static Target? ResolveTarget(Dictionary<string, string> options)
    {
        if (options.TryGetValue("hwnd", out var hwnd))
            return options.ContainsKey("id") ? null : ParseHwnd(hwnd, null);
        if (!options.TryGetValue("id", out var sid)
            || sid.Length is not (20 or 32) || sid[0] != 's'
            || sid.AsSpan(1, 15).IndexOfAnyExceptInRange('0', '9') >= 0
            || sid.AsSpan(16).IndexOfAnyExcept("0123456789abcdef") >= 0)
            return null;

        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wbcu", "sessions");
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, sid + ".json")));
            var root = doc.RootElement;
            if (root.GetProperty("id").GetString() != sid) return null;
            var pid = root.GetProperty("pid").GetInt32();
            return pid > 0 ? ParseHwnd(root.GetProperty("windowHandle").GetString(), pid) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    private static Target? ParseHwnd(string? hwnd, int? pid)
    {
        if (string.IsNullOrWhiteSpace(hwnd)) return null;
        var valid = hwnd.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(hwnd[2..], System.Globalization.NumberStyles.HexNumber, null, out var value)
            : long.TryParse(hwnd, out value);
        return valid && value > 0 ? new Target($"0x{value:X}", pid) : null;
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;

        foreach (var a in args)
        {
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (key != null) map[key] = "true";
                key = a[2..];
            }
            else if (key != null)
            {
                map[key] = a;
                key = null;
            }
        }
        if (key != null) map[key] = "true";

        return map;
    }
}
