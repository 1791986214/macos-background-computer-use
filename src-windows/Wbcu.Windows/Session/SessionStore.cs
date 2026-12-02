using Wbcu.Contract;
using Wbcu.Windows.Discovery;
using Wbcu.Windows.Ghost;

namespace Wbcu.Windows.Session;

/// <summary>
/// 会话持久化。一个会话 = 一次解析 + 全程复用。
///
/// 为什么要有这一层：v0.4 之前每次动作都重新枚举窗口、重建捕获、重走 UIA 根节点，
/// 单次 300ms 起，而且每次都可能触发目标的重新布局（视觉上的闪烁）。
/// 会话把这部分成本摊到一次，后续动作只做「定位 + 执行 + 验证」。
/// </summary>
public static class SessionStore
{
    public static SessionRecord Create(WindowInfo window, bool ghost)
    {
        var now = DateTime.UtcNow.ToString("O");
        var rec = new SessionRecord
        {
            Id = Paths.NewSessionId(window.Pid, window.HwndHex),
            Platform = Platforms.Windows,
            Engine = Engines.WindowsUia,
            Pid = window.Pid,
            WindowHandle = window.HwndHex,
            Executable = window.Exe,
            AppName = window.ProcessName,
            PackageFamily = window.PackageFamily,
            WindowClass = window.Class,
            Title = "", // Display titles may contain private document and chat text.
            Frame = new double[] { window.Frame.Left, window.Frame.Top, window.Frame.Width, window.Frame.Height },
            Dpi = window.Dpi,
            Scale = window.Scale,
            CreatedAt = now,
            LastUsedAt = now,
            Uses = 1,
            WindowState = window.Minimized ? "minimized" : window.Maximized ? "maximized" : "normal",
            Ghost = ghost,
        };
        if (ghost) rec.GhostPipe = GhostClient.PipeName(rec.Id);
        Write(rec, overwrite: false);
        return rec;
    }

    private static void Write(SessionRecord rec, bool overwrite)
    {
        var path = Paths.SessionFile(rec.Id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, Json.Serialize(rec, pretty: true));
            File.Move(temp, path, overwrite);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    internal static T WithLock<T>(string id, Func<T> operation, T busy)
    {
        using var mutex = new Mutex(false, @"Local\wbcu-session-" + id);
        if (!GhostClient.TryAcquire(mutex, 3000)) return busy;
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    public static void AddNote(string id, string note) => WithLock(id, () =>
    {
        var rec = Load(id);
        if (rec == null) return false;
        rec.Notes.Add(note);
        Write(rec, overwrite: true);
        return true;
    }, busy: false);

    public static SessionRecord? Load(string? id)
    {
        if (!Paths.IsSessionId(id)) return null;
        var path = Paths.SessionFile(id!);
        try
        {
            var rec = Json.Deserialize<SessionRecord>(File.ReadAllText(path));
            return rec?.Id == id ? rec : null;
        }
        catch
        {
            return null;
        }
    }

    public static IEnumerable<string> Ids() => Directory.EnumerateFiles(Paths.Sessions, "*.json")
        .Select(Path.GetFileNameWithoutExtension).Where(Paths.IsSessionId)!;

    public static List<SessionRecord> List() => Ids().Select(Load).OfType<SessionRecord>()
        .OrderByDescending(r => r.LastUsedAt).ToList();

    public sealed record CloseResult(bool Ended, bool GhostStopped, string GhostDetail, string? Error = null);

    public static CloseResult End(string id) => WithLock(id, () =>
    {
        var rec = Load(id);
        if (rec == null) return new CloseResult(false, false, "", "无法读取会话");
        var (stopped, detail) = rec.Ghost ? GhostClient.Stop(rec.GhostPipe, id) : (true, "未启用");
        if (!stopped) return new CloseResult(false, false, detail, "覆盖层清理失败，会话保留");
        try
        {
            File.Delete(Paths.SessionFile(id));
            return new CloseResult(true, true, detail);
        }
        catch (Exception ex) { return new CloseResult(false, true, detail, ex.Message); }
    }, busy: new CloseResult(false, false, "", "会话正忙"));

    /// <summary>显式启动时启用 Ghost，或在旧覆盖层退出后切换到会话专属管道。</summary>
    public static (SessionRecord? Rec, string Error) EnableGhost(string id) => WithLock(id, () =>
    {
        var rec = Load(id);
        if (rec == null) return ((SessionRecord?)null, "会话已关闭");
        var pipe = GhostClient.PipeName(id);
        if (rec.Ghost && rec.GhostPipe == pipe) return (rec, "");
        if (rec.Ghost && GhostClient.Stop(rec.GhostPipe, id) is (false, var detail))
            return ((SessionRecord?)null, detail);
        rec.Ghost = true;
        rec.GhostPipe = pipe;
        Write(rec, overwrite: true);
        return (rec, "");
    }, busy: (null, "会话正忙"));

    /// <summary>
    /// 清理失效会话：目标进程已退出，或窗口句柄已无效，或超过保留时间。
    /// 先清理会话所拥有的资源，再删除记录。
    /// </summary>
    public static (List<string> Removed, int Kept) Prune(TimeSpan maxAge, bool dryRun)
    {
        var removed = new List<string>();
        var kept = 0;
        foreach (var rec in List())
        {
            var stale = false;
            if (DateTime.TryParse(rec.LastUsedAt, out var last) && DateTime.UtcNow - last.ToUniversalTime() > maxAge)
            {
                stale = true;
            }
            if (!stale && WindowEnumerator.Get(rec.WindowHandle)?.Pid != rec.Pid)
            {
                stale = true;
            }

            if (stale && (dryRun || End(rec.Id).Ended))
            {
                removed.Add(rec.Id);
            }
            else
            {
                kept++;
            }
        }
        return (removed, kept);
    }

    /// <summary>
    /// 取会话并校验它还有效。失效时抛出带 session_stale 的 CliError，
    /// 而不是拿着一个死 HWND 继续操作（那会得到一堆莫名其妙的失败）。
    /// </summary>
    public static SessionRecord Rebind(string id, string hwnd)
    {
        if (!Paths.IsSessionId(id)) throw new Cli.CliError(ErrorCodes.NoSession, "无效会话");
        var result = WithLock<SessionRecord?>(id, () =>
        {
            var old = Load(id) ?? throw new Cli.CliError(ErrorCodes.NoSession, "会话已结束");
            var window = WindowEnumerator.Get(hwnd);
            if (window == null || string.IsNullOrEmpty(old.Executable) ||
                !string.Equals(old.Executable, window.Exe, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(old.PackageFamily, window.PackageFamily, StringComparison.OrdinalIgnoreCase))
                throw new Cli.CliError(ErrorCodes.SessionStale, "目标窗口不属于原应用或已关闭");
            if (window.HwndHex == old.WindowHandle && window.Pid == old.Pid) return old;

            // Use a new owner ID: late feedback sent to the previous pipe cannot affect this window.
            var next = Create(window, ghost: false);
            var closed = End(id);
            if (!closed.Ended) {
                End(next.Id);
                throw new Cli.CliError(ErrorCodes.SessionStale, "旧会话资源未释放");
            }
            if (old.Ghost) {
                var (enabled, _) = EnableGhost(next.Id);
                if (enabled != null) return enabled;
            }
            return next;
        }, busy: null);
        return result ?? throw new Cli.CliError(ErrorCodes.SessionStale, "会话正忙");
    }

    public static (SessionRecord Rec, WindowInfo Window) Require(string? id)
    {
        var rec = Load(id);
        if (rec == null)
        {
            throw new Cli.CliError(ErrorCodes.NoSession,
                $"会话不存在：{id ?? "(未指定 --id)"}（先跑 wbcu attach --app <应用>）", Cli.ExitCodes.TargetNotFound);
        }

        if (!WindowEnumerator.TryParseHwnd(rec.WindowHandle, out var hwnd))
        {
            throw new Cli.CliError(ErrorCodes.SessionStale,
                $"会话 {rec.Id} 的窗口已不存在（{rec.WindowHandle}），目标可能已关闭",
                Cli.ExitCodes.TargetNotFound);
        }

        var win = WindowEnumerator.Get(hwnd);
        if (win == null)
        {
            throw new Cli.CliError(ErrorCodes.SessionStale,
                $"会话 {rec.Id} 的窗口句柄已失效", Cli.ExitCodes.TargetNotFound);
        }

        // 句柄复用时会有「同句柄但不同进程」的情况，必须校验 PID
        if (win.Pid != rec.Pid)
        {
            throw new Cli.CliError(ErrorCodes.SessionStale,
                $"窗口句柄被其它进程复用了（会话 pid={rec.Pid}，当前 pid={win.Pid}），请重新 attach",
                Cli.ExitCodes.TargetNotFound);
        }

        var updated = WithLock(rec.Id, () =>
        {
            var current = Load(rec.Id);
            if (current == null) return null;
            current.LastUsedAt = DateTime.UtcNow.ToString("O");
            current.Uses++;
            current.Frame = new double[] { win.Frame.Left, win.Frame.Top, win.Frame.Width, win.Frame.Height };
            current.WindowState = win.Minimized ? "minimized" : win.Maximized ? "maximized" : "normal";
            Write(current, overwrite: true);
            return current;
        }, busy: null);

        if (updated == null)
            throw new Cli.CliError(ErrorCodes.NoSession, $"会话 {rec.Id} 已关闭或正忙", Cli.ExitCodes.TargetNotFound);
        return (updated, win);
    }
}
