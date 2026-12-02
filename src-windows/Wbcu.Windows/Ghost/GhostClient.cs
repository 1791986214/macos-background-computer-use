using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Ghost;

/// <summary>Ghost Cursor 的单行 JSON 命名管道协议。</summary>
public static class GhostClient
{
    private const string SessionPipePrefix = "wbcu-ghost-session-";
    private static readonly UTF8Encoding Utf8 = new(false);

    public static string PipeName(string sessionId) => SessionPipePrefix + sessionId;

    internal static string DaemonMutexName(string pipeName) => @"Local\" + pipeName + "-daemon";

    internal static bool TryAcquire(Mutex mutex, int timeoutMs)
    {
        try { return mutex.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static bool IsPipeName(string value) => value.StartsWith("wbcu-ghost-", StringComparison.Ordinal)
        && value.Length is > 11 and <= 128
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public sealed record Reply(bool Ok, bool Connected, bool OwnerVerified = false, string Raw = "", string Error = "");

    public static Reply Send(string pipeName, string? sessionId, string op, int timeoutMs = 900,
        int? x = null, int? y = null) =>
        SendAsync(pipeName, sessionId, op, timeoutMs, x, y).GetAwaiter().GetResult();

    private static async Task<Reply> SendAsync(string pipeName, string? sessionId, string op,
        int timeoutMs, int? x, int? y)
    {
        if (!IsPipeName(pipeName)) return new(false, false, Error: "无效的覆盖层管道名");
        var connected = false;
        var ownerVerified = false;
        try
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            connected = true;
            using var reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);

            // 先确认同一条连接的服务端身份。旧 daemon 会无条件接受 stop/move 等命令。
            var status = await Exchange(new { op = "status" }).ConfigureAwait(false);
            var owner = status.GetProperty("sessionId").GetString();
            if (status.GetProperty("ok").ValueKind != JsonValueKind.True || !Paths.IsSessionId(owner)
                || (sessionId != null && owner != sessionId) || PipeName(owner!) != pipeName)
            {
                return new(false, true, Error: "无法确认覆盖层的会话所有者");
            }
            ownerVerified = true;
            if (op == "status") return new(true, true, true, status.GetRawText());

            var response = await Exchange(new { op, sessionId = owner, x, y }).ConfigureAwait(false);
            return response.GetProperty("ok").ValueKind == JsonValueKind.True
                ? new(true, true, true, response.GetRawText())
                : new(false, true, true, response.GetRawText(), "覆盖层拒绝请求");

            async Task<JsonElement> Exchange(object request)
            {
                await WriteLineAsync(pipe, request, timeout.Token).ConfigureAwait(false);
                var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(line ?? throw new IOException("覆盖层关闭连接"));
                return doc.RootElement.Clone();
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, connected, ownerVerified, Error: "覆盖层请求超时");
        }
        catch (KeyNotFoundException) when (connected && !ownerVerified)
        {
            return new(false, true, Error: "无法确认覆盖层的会话所有者");
        }
        catch (Exception ex)
        {
            return new(false, connected, ownerVerified, Error: ex.GetType().Name + ": " + ex.Message);
        }
    }

    internal static ValueTask WriteLineAsync(PipeStream pipe, object message, CancellationToken ct) =>
        pipe.WriteAsync(Utf8.GetBytes(JsonSerializer.Serialize(message) + "\n"), ct);

    public static bool IsAlive(string pipeName, string sessionId) =>
        Send(pipeName, sessionId, "status", 400).Ok;

    public static int? Start(string pipeName, string windowHandle, string sessionId)
    {
        if (!Paths.IsSessionId(sessionId) || pipeName != PipeName(sessionId)) return null;
        return DetachedProcess.Start("ghost", "__daemon", "--pipe", pipeName, "--hwnd", windowHandle, "--session", sessionId);
    }

    /// <summary>只向已确认所有者的覆盖层发停止请求，以进程持有的互斥体确认退出。</summary>
    public static (bool Stopped, string Detail) Stop(string pipeName, string? sessionId = null)
    {
        if (!IsPipeName(pipeName) || (sessionId != null && !Paths.IsSessionId(sessionId)))
            return (false, "覆盖层身份无效");

        var reply = Send(pipeName, sessionId, "stop", 600);
        if (!pipeName.StartsWith(SessionPipePrefix, StringComparison.Ordinal))
        {
            // 旧版没有可验证的会话所有者。只有能确认旧 PID 已退出时才清理记录。
            return !reply.Connected && LegacyProcessGone(pipeName)
                ? (true, "旧版覆盖层未运行")
                : (false, "无法确认旧版覆盖层的会话所有者或退出状态");
        }

        var owner = pipeName[SessionPipePrefix.Length..];
        if (!Paths.IsSessionId(owner) || (sessionId != null && owner != sessionId))
            return (false, "覆盖层属于其它会话");

        try
        {
            if (reply.Connected && !reply.OwnerVerified) return (false, reply.Error);
            if (!Mutex.TryOpenExisting(DaemonMutexName(pipeName), out var mutex))
                return (true, "覆盖层已退出");

            using (mutex)
            {
                if (!TryAcquire(mutex, reply.OwnerVerified ? 1500 : 0))
                    return (false, "覆盖层未在等待时间内退出：" + (reply.Ok ? "已收到停止请求" : reply.Error));
                mutex.ReleaseMutex();
                return (true, "覆盖层已退出");
            }
        }
        catch (Exception ex)
        {
            return (false, "无法确认覆盖层已退出：" + ex.Message);
        }
    }

    private static bool LegacyProcessGone(string pipeName)
    {
        try
        {
            var path = Path.Combine(Paths.Root, pipeName + ".pid");
            if (!int.TryParse(File.ReadAllText(path), out var pid) || pid <= 0) return false;
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (FileNotFoundException) { return true; }
        catch (ArgumentException) { return true; }
        catch { return false; }
    }

    public static Dictionary<string, object?> Status(string pipeName, string? sessionId)
    {
        var reply = Send(pipeName, sessionId, "status");
        var status = new Dictionary<string, object?> { ["alive"] = reply.Ok, ["pipe"] = pipeName };
        if (!reply.Ok) status["error"] = reply.Error;
        else
        {
            using var doc = JsonDocument.Parse(reply.Raw);
            foreach (var property in doc.RootElement.EnumerateObject())
                status[property.Name] = property.Value.Clone();
        }
        return status;
    }
}
