using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wbcu.GuiTests;

/// <summary>Interactive Windows acceptance for two disposable Win32 fixtures.</summary>
internal static class Program
{
    private const string FixtureClass = "wbcu-testapp-main";
    private const string GhostClass = "wbcu-ghost-overlay";
    private const int CommandTimeoutMs = 20_000;
    private static string _wbcu = "";
    private static string _testApp = "";
    private static string _scratch = "";
    private static string _session = "";
    private static Process? _target;
    private static Process? _cover;
    private static IntPtr _hwnd;
    private static IntPtr _coverHwnd;
    private static bool _verbose;
    private static readonly List<CaseResult> Results = new();

    private sealed record CaseResult(string Name, string Status, string Detail, object? Evidence = null);
    private sealed class Skipped(string detail) : Exception(detail);
    private sealed record Reply(int Code, JsonElement Json)
    {
        public bool Ok => Code == 0 && True(Json, "ok");
        public string Method => Text(Json, "method");
    }

    private static int Main(string[] argv)
    {
        var args = ParseArgs(argv);
        _wbcu = Path.GetFullPath(args.GetValueOrDefault("wbcu", Path.Combine(AppContext.BaseDirectory, "wbcu.exe")));
        _testApp = Path.GetFullPath(args.GetValueOrDefault("app", Path.Combine(AppContext.BaseDirectory, "wbcu-testapp-win32.exe")));
        var only = args.GetValueOrDefault("only", "");
        var reportPath = Path.GetFullPath(args.GetValueOrDefault("json", "gui-test-report.json"));
        var capabilityPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "wbcu", "gui-verified.json");
        if (reportPath.Equals(Path.GetFullPath(capabilityPath), StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--json 需要独立报告路径。");
            return 2;
        }
        if (File.Exists(reportPath))
        {
            Console.Error.WriteLine("--json 需要新的报告文件。");
            return 2;
        }
        _verbose = args.ContainsKey("verbose");

        var cases = new (string Name, Action Body)[]
        {
            ("preflight", Preflight),
            ("launch_testapp", LaunchTestApp),
            ("click_uia", () => Button("click_uia", "uia_invoke", forceUia: true)),
            ("inspect_background_control", InspectBackgroundControl),
            ("click_background", ClickBackground),
            ("bm_click_background_control", BmClickBackgroundControl),
            ("click_occluded", ClickOccluded),
            ("click_wm_message", ClickCanvas),
            ("type_background", TypeIntoEdit),
            ("user_concurrency", () => throw new Skipped("未采集真实人体并发输入证据")),
            ("ghost_cursor", GhostCursor),
            ("window_capture", WindowCapture),
            ("minimized_capture", MinimizedCapture),
            ("multi_monitor_dpi", () => throw new Skipped("未采集双屏 DPI 和跨屏落点证据")),
        };

        if (only.Equals("click_background_uia", StringComparison.OrdinalIgnoreCase))
            cases = [.. cases, ("click_background_uia", () =>
                Button("click_background_uia", "uia_invoke", requireBackground: true, forceUia: true))];

        var matches = only.Length == 0 || cases.Any(c => c.Name.Equals(only, StringComparison.OrdinalIgnoreCase));
        var needsFixtures = only.Length == 0 || cases.Skip(2).Any(c => c.Name.Equals(only, StringComparison.OrdinalIgnoreCase)
            && c.Name is not ("user_concurrency" or "multi_monitor_dpi"));
        _scratch = Directory.CreateTempSubdirectory("wbcu-gui-").FullName;

        try
        {
            foreach (var (name, body) in cases)
            {
                var selected = matches && (only.Length == 0 || name.Equals(only, StringComparison.OrdinalIgnoreCase)
                    || name == "preflight" || (needsFixtures && name == "launch_testapp"));
                if (!selected)
                {
                    Record(name, "skip", matches ? $"--only {only} 未选择此项" : $"没有用例匹配 --only {only}");
                    continue;
                }
                if (name != "preflight" && !Passed("preflight"))
                {
                    Record(name, "skip", "preflight 未通过");
                    continue;
                }
                if (needsFixtures && name is not ("preflight" or "launch_testapp" or "user_concurrency" or "multi_monitor_dpi")
                    && !Passed("launch_testapp"))
                {
                    Record(name, "skip", "没有本次启动并通过身份校验的合成夹具");
                    continue;
                }
                RunCase(name, body);
            }
        }
        finally
        {
            RunCase("cleanup", Cleanup);
        }

        var passed = Results.Count(r => r.Status == "pass");
        var failed = Results.Count(r => r.Status == "fail");
        var skipped = Results.Count(r => r.Status == "skip");
        var complete = matches && only.Length == 0 && failed == 0 && skipped == 0;
        var report = new
        {
            ok = complete,
            complete,
            selection = only.Length == 0 ? "all" : only,
            timestamp = DateTime.UtcNow.ToString("O"),
            os = Environment.OSVersion.VersionString,
            passed, failed, skipped,
            capabilityUnlockWritten = false,
            cases = Results,
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        // Do not allow the report path to overwrite an existing report or capability file.
        using (var file = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
            writer.WriteLine(json);

        Console.WriteLine($"pass={passed} fail={failed} skip={skipped} complete={complete}  {reportPath}");
        return failed > 0 || !matches ? 1 : complete ? 0 : 3;
    }

    private static bool Passed(string name) => Results.Any(r => r.Name == name && r.Status == "pass");

    private static void RunCase(string name, Action body)
    {
        try
        {
            body();
            if (!Results.Any(r => r.Name == name)) Record(name, "fail", "用例没有生成验收结果");
        }
        catch (Skipped ex) { Record(name, "skip", ex.Message); }
        catch (Exception ex) { Record(name, "fail", ex.GetType().Name + ": " + ex.Message); }
    }

    private static void Record(string name, string status, string detail, object? evidence = null)
    {
        Results.Add(new CaseResult(name, status, detail, evidence));
        Console.WriteLine($"[{name}] {status.ToUpperInvariant()}  {detail}");
    }

    private static void Preflight()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || GetForegroundWindow() == IntPtr.Zero)
            throw new Skipped("需要可观察的 Windows 交互桌面");
        if (!File.Exists(_wbcu)) throw new FileNotFoundException("找不到候选 wbcu.exe");
        SetProcessDpiAwarenessContext(new IntPtr(-4)); // physical coordinates, without claiming a dual-screen test
        var reply = Run("selftest");
        Require(reply.Ok, $"候选引擎自检失败，exit={reply.Code}");
        Record("preflight", "pass", "候选引擎自检通过");
    }

    private static void LaunchTestApp()
    {
        if (!File.Exists(_testApp) || !Path.GetFileName(_testApp).Equals("wbcu-testapp-win32.exe", StringComparison.OrdinalIgnoreCase))
            throw new Skipped("需要显式指定发布包里的普通 Win32 合成夹具 wbcu-testapp-win32.exe");
        _target = StartFixture();
        _hwnd = WaitForWindow(_target);
        var target = HwndHex(_hwnd);
        var reply = Run("attach", "--app", _target.Id.ToString(), "--hwnd", target, "--new", "--no-ghost");
        Require(reply.Ok, $"合成夹具 attach 失败，exit={reply.Code}, error={Text(reply.Json, "errorCode")}");
        var data = Field(reply.Json, "data");
        var session = Field(data, "session");
        var id = Text(session, "id");
        var window = Field(data, "window");
        Require(Regex.IsMatch(id, "^s[0-9]{15}[0-9a-f]{4,16}$") && Text(session, "hwnd") == target
            && Number(session, "pid") == _target.Id && Text(window, "hwnd") == target
            && Number(window, "pid") == _target.Id && Text(window, "class") == FixtureClass
            && reply.Method != "reuse", "attach 没有返回与本次夹具 PID/HWND 匹配的新会话");
        _session = id;
        RequireFixture();
        Record("launch_testapp", "pass", "已绑定本次自启的 Win32 夹具", new { hwnd = target, pid = _target.Id });
    }

    private static Process StartFixture() =>
        Process.Start(new ProcessStartInfo { FileName = _testApp, UseShellExecute = false, CreateNoWindow = true })
        ?? throw new InvalidOperationException("夹具进程启动失败");

    private static IntPtr WaitForWindow(Process proc)
    {
        IntPtr hwnd = IntPtr.Zero;
        Require(WaitUntil(() => proc.HasExited || (hwnd = FindWindow(proc.Id, FixtureClass, true)) != IntPtr.Zero),
            "夹具窗口启动超时");
        Require(!proc.HasExited && hwnd != IntPtr.Zero, "夹具在窗口建立前退出");
        return hwnd;
    }

    private static void RequireFixture()
    {
        Require(_target is { HasExited: false } && OwnsWindow(_hwnd, _target.Id, FixtureClass), "已失去本次合成目标 HWND");
    }

    private static Reply Session(string command, params string[] parameters)
    {
        RequireFixture();
        return Run([command, "--id", _session, .. parameters]);
    }

    private static void ClickBackground()
    {
        Button("click_background", "win32_bm_click", requireBackground: true);
    }

    private static void ClickOccluded()
    {
        Button("click_occluded", "win32_bm_click", requireBackground: true, requireCover: true);
    }

    private static void EnsureCover(bool occluded, int controlId = 101)
    {
        RequireFixture();
        if (_cover is null)
        {
            _cover = StartFixture();
            _coverHwnd = WaitForWindow(_cover);
        }
        Require(!_cover.HasExited && OwnsWindow(_coverHwnd, _cover.Id, FixtureClass), "已失去本次启动的遮挡夹具");
        var target = Bounds(_hwnd);
        // Keep the cover on-screen while leaving the target's upper controls exposed in the background case.
        int x = occluded ? target.Left : target.Left + (target.Right - target.Left) / 2;
        int y = occluded ? target.Top : target.Bottom - 120;
        int w = occluded ? target.Right - target.Left : 280;
        int h = occluded ? target.Bottom - target.Top : 120;
        Require(SetWindowPos(_coverHwnd, IntPtr.Zero, x, y, w, h, 0x0010 | 0x0040 | 0x4000), "无法布置合成遮挡夹具");

        // This is test setup, before the action's observation window. Only activate a window we own.
        if (GetForegroundWindow() != _coverHwnd) SetForegroundWindow(_coverHwnd);
        if (!WaitUntil(() => GetForegroundWindow() == _coverHwnd, 2000))
            throw new Skipped("Windows 未允许合成遮挡夹具进入前台，后台动作未执行");
        if (!WaitUntil(() => HasBackgroundGeometry(controlId, occluded), 2000))
            throw new Skipped(occluded ? "未独立观测到合成夹具覆盖目标控件" : "未独立观测到后台控件无遮蔽");
    }

    private static bool HasBackgroundGeometry(int controlId, bool occluded)
    {
        if (_cover is not { HasExited: false } || !OwnsWindow(_coverHwnd, _cover.Id, FixtureClass)
            || GetForegroundWindow() != _coverHwnd)
            return false;
        return GetAncestor(WindowFromPoint(ChildCenter(controlId)), 2) == (occluded ? _coverHwnd : _hwnd);
    }

    private static (IntPtr Hwnd, int X, int Y) BackgroundBaseline(int controlId, bool occluded)
    {
        if (!HasBackgroundGeometry(controlId, occluded))
            throw new Skipped("动作开始前失去合成前台或已确认的遮挡关系");
        var desk = Desktop();
        if (desk.Hwnd != _coverHwnd) throw new Skipped("动作开始前合成前台已经改变");
        return desk;
    }

    private sealed record ForegroundSample(IntPtr Hwnd, IntPtr ActualForeground, long At, long Received, string Source);
    private sealed record TimelineEntry(string Window, string ActualForeground, bool TargetForeground,
        bool CoverForeground, string Source, string Phase, long AtMs, long ReceivedMs);
    private sealed record FocusCounts(int Activated, int Deactivated, int FocusGained)
    {
        public FocusCounts Delta(FocusCounts before) =>
            new(Activated - before.Activated, Deactivated - before.Deactivated, FocusGained - before.FocusGained);
    }
    private sealed record FocusEvidence(FocusCounts TargetBefore, FocusCounts TargetAfter,
        FocusCounts TargetDelta, FocusCounts? CoverBefore, FocusCounts? CoverAfter, FocusCounts? CoverDelta);

    private static FocusCounts NativeFocus(IntPtr hwnd)
    {
        int Read(int field)
        {
            Require(SendMessageTimeoutValue(hwnd, 0x8120, new IntPtr(field), IntPtr.Zero, 0x0002, 500,
                out var value) != IntPtr.Zero, "合成夹具焦点计数读取超时");
            return value.ToInt32();
        }

        if (Read(0) != 0x574246) throw new Skipped("此合成夹具没有 WM_ACTIVATE / WM_SETFOCUS 计数支持");
        return new FocusCounts(Read(1), Read(2), Read(3));
    }
    private sealed record Observation(IntPtr ForegroundAfter, bool ForegroundChanged, bool CursorChanged,
        bool TargetObservedInForeground, bool TimelineOverflow, long SetupMs, long CommandMs,
        long ObserveAfterMs, IReadOnlyList<TimelineEntry> ForegroundTimeline, FocusEvidence NativeFocus);

    private static string WindowRole(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && hwnd == _hwnd ? "target" : hwnd != IntPtr.Zero && hwnd == _coverHwnd ? "cover" : "other";

    private static Reply ObservedSession(Action beforeLaunch, string command, params string[] parameters)
    {
        RequireFixture();
        return Run([command, "--id", _session, .. parameters], beforeLaunch);
    }

    private static ((IntPtr Hwnd, int X, int Y) Baseline, T Result, Observation Observation) ObserveAction<T>(
        Func<(IntPtr Hwnd, int X, int Y)> prepare, Func<Action, T> act)
    {
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<bool>();
        var setupStarted = GetTickCount64();
        var samples = new List<ForegroundSample>();
        var cursorSamples = new List<long>();
        var overflow = false;
        var baselined = 0;
        (IntPtr Hwnd, int X, int Y) baseline = default;
        long commandStarted = 0;
        long commandFinished = 0;
        FocusCounts? targetBefore = null, coverBefore = null;

        void Add(ForegroundSample sample)
        {
            if (samples.Count < 256) samples.Add(sample);
            else overflow = true;
        }

        var observer = Task.Factory.StartNew(() =>
        {
            // The callback may arrive after the event. Use the native 32-bit event tick, unwrapped
            // near the 64-bit observation tick, to decide whether it belongs to setup or the action.
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
            WinEventCallback callback = (_, _, hwnd, _, _, _, timestamp) =>
            {
                var received = GetTickCount64();
                var eventAge = unchecked((int)((uint)received - timestamp));
                if (eventAge < 0 || eventAge > received - setupStarted + 1000)
                    Add(new ForegroundSample(hwnd, GetForegroundWindow(), received, received, "winEventUnknownTime"));
                else
                    Add(new ForegroundSample(hwnd, GetForegroundWindow(), received - eventAge, received, "winEvent"));
            };
            var hook = SetWinEventHook(3, 3, IntPtr.Zero, callback, 0, 0, 0);
            ready.TrySetResult(hook != IntPtr.Zero);
            if (hook == IntPtr.Zero) return;
            try
            {
                var lastForeground = new IntPtr(-1);
                do
                {
                    while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, 1)) DispatchMessageW(ref message);
                    var foreground = GetForegroundWindow();
                    var now = GetTickCount64();
                    if (foreground != lastForeground)
                    {
                        Add(new ForegroundSample(foreground, foreground, now, now, "sample"));
                        lastForeground = foreground;
                    }
                    if (Volatile.Read(ref baselined) != 0 &&
                        (!GetCursorPos(out var cursor) || cursor.X != baseline.X || cursor.Y != baseline.Y))
                    {
                        if (cursorSamples.Count < 4096) cursorSamples.Add(now);
                        else overflow = true;
                    }
                } while (!stop.Token.WaitHandle.WaitOne(10));

                while (PeekMessageW(out var pending, IntPtr.Zero, 0, 0, 1)) DispatchMessageW(ref pending);
            }
            finally
            {
                UnhookWinEvent(hook);
                GC.KeepAlive(callback);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        T result;
        try
        {
            if (!ready.Task.Wait(1000) || !ready.Task.Result)
                throw new Skipped("未能启动独立 WinEvent 前台观察，动作未执行");
            baseline = prepare();
            Volatile.Write(ref baselined, 1);
            // Drain setup transitions while retaining their timestamps in the receipt.
            Thread.Sleep(120);
            result = act(() =>
            {
                targetBefore = NativeFocus(_hwnd);
                coverBefore = _coverHwnd == IntPtr.Zero ? null : NativeFocus(_coverHwnd);
                var current = Desktop();
                if (current != baseline) throw new Skipped("命令启动前前台或鼠标基线已变，动作未执行");
                commandStarted = GetTickCount64();
            });
            commandFinished = GetTickCount64();
            // Continue observing subsequent provider events without moving either fixture.
            Thread.Sleep(120);
        }
        finally
        {
            stop.Cancel();
            observer.GetAwaiter().GetResult();
        }
        Require(commandStarted != 0 && commandFinished >= commandStarted, "缺少动作时间边界");
        var end = Desktop();
        var observedUntil = GetTickCount64();
        // Events at the start tick are counted as action events. Unknown-clock events are also
        // counted conservatively once delivered during observation of the action.
        bool InAction(ForegroundSample sample) => sample.At >= commandStarted ||
            (sample.Source == "winEventUnknownTime" && sample.Received >= commandStarted);
        var targetAfter = NativeFocus(_hwnd);
        var coverAfter = coverBefore == null ? null : NativeFocus(_coverHwnd);
        var focus = new FocusEvidence(targetBefore!, targetAfter, targetAfter.Delta(targetBefore!),
            coverBefore, coverAfter, coverAfter?.Delta(coverBefore!));
        var timeline = samples.Select(sample => new TimelineEntry(WindowRole(sample.Hwnd),
            WindowRole(sample.ActualForeground), sample.ActualForeground == _hwnd,
            _coverHwnd != IntPtr.Zero && sample.ActualForeground == _coverHwnd, sample.Source,
            sample.Source == "winEventUnknownTime" ? "unknown" :
            sample.At < commandStarted ? "setup" : sample.At <= commandFinished ? "command" : "afterCommand",
            sample.At - commandStarted, sample.Received - commandStarted)).ToArray();
        return (baseline, result, new Observation(end.Hwnd,
            end.Hwnd != baseline.Hwnd || samples.Any(sample => InAction(sample) && sample.Hwnd != baseline.Hwnd),
            end.X != baseline.X || end.Y != baseline.Y || cursorSamples.Any(tick => tick >= commandStarted),
            end.Hwnd == _hwnd || samples.Any(sample => InAction(sample) && sample.Hwnd == _hwnd),
            overflow, commandStarted - setupStarted, commandFinished - commandStarted,
            observedUntil - commandFinished, timeline, focus));
    }

    private static object ActionEvidence(Reply reply, Observation observation, IntPtr baseline,
                                         bool geometryPreserved, bool identityOk)
    {
        var verification = Field(reply.Json, "verification");
        var engineSafety = Field(Field(reply.Json, "data"), "safety");
        return new
        {
            exit = reply.Code,
            engineOk = reply.Ok,
            method = reply.Method,
            delivered = True(reply.Json, "delivered"),
            verified = True(reply.Json, "verified"),
            verification = Text(verification, "result"),
            verificationMethod = Text(verification, "verificationMethod"),
            foregroundBefore = HwndHex(baseline),
            foregroundAfter = HwndHex(observation.ForegroundAfter),
            targetHwnd = HwndHex(_hwnd),
            coverHwnd = HwndHex(_coverHwnd),
            observation.ForegroundChanged,
            observation.CursorChanged,
            observation.TargetObservedInForeground,
            observation.TimelineOverflow,
            observation.SetupMs,
            observation.CommandMs,
            observation.ObserveAfterMs,
            observation.ForegroundTimeline,
            observation.NativeFocus,
            engineForegroundBefore = Text(engineSafety, "foregroundBefore"),
            engineFrontAppPreserved = True(reply.Json, "frontAppPreserved"),
            engineCursorPreserved = True(reply.Json, "physicalCursorPreserved"),
            geometryPreserved,
            identityOk,
        };
    }

    private static bool IndependentDesktopPreserved(Observation observation, IntPtr baseline)
    {
        var focus = observation.NativeFocus;
        return !observation.TimelineOverflow && !observation.ForegroundChanged && !observation.CursorChanged
            && (baseline != _coverHwnd || (focus.TargetDelta == new FocusCounts(0, 0, 0)
                && focus.CoverDelta is { Activated: 0, Deactivated: 0 }));
    }

    private static bool DesktopPreserved(Reply reply, Observation observation, IntPtr baseline) =>
        IndependentDesktopPreserved(observation, baseline) && SafetyPreserved(reply);

    private static void Button(string name, string method, bool requireBackground = false, bool requireCover = false, bool forceUia = false)
    {
        var before = Counters();
        var expected = $"结果: 按钮={before.Button + 1} 画布={before.Canvas}";
        var (desk, reply, observation) = ObserveAction(() =>
        {
            if (!requireBackground) return Desktop();
            EnsureCover(requireCover);
            return BackgroundBaseline(101, requireCover);
        }, start =>
        {
            string[] arguments = ["--automationid", "101", "--state", "automationid:106", "--expect", expected, "--no-experience"];
            return ObservedSession(start, "click", forceUia ? [.. arguments, "--mode", "uia"] : arguments);
        });
        var after = Counters();
        var geometry = !requireBackground || HasBackgroundGeometry(101, requireCover);
        var identity = CaptureActionIdentity(reply);
        var ok = ActionSucceeded(reply) && reply.Method == method
            && after == (before.Button + 1, before.Canvas) && DesktopPreserved(reply, observation, desk.Hwnd) && geometry && identity;
        Record(name, ok ? "pass" : "fail",
            $"独立按钮计数 {before.Button} → {after.Button}; method={reply.Method}",
            ActionEvidence(reply, observation, desk.Hwnd, geometry, identity));
    }

    private static void InspectBackgroundControl()
    {
        var before = Counters();
        var (desk, reply, observation) = ObserveAction(() =>
        {
            EnsureCover(occluded: false);
            return BackgroundBaseline(101, occluded: false);
        }, start => ObservedSession(start, "inspect"));
        var after = Counters();
        var geometry = HasBackgroundGeometry(101, occluded: false);
        var elements = Field(Field(reply.Json, "data"), "elements");
        var sawControl = elements.ValueKind == JsonValueKind.Array &&
            elements.EnumerateArray().Any(element => Text(element, "automationId") == "101");
        var ok = reply.Ok && sawControl && before == after && geometry && IndependentDesktopPreserved(observation, desk.Hwnd);
        Record("inspect_background_control", ok ? "pass" : "fail", $"只读 inspect，独立计数 {before} → {after}",
            ActionEvidence(reply, observation, desk.Hwnd, geometry, sawControl));
    }

    private static void BmClickBackgroundControl()
    {
        var before = Counters();
        var button = Child(101);
        var name = new StringBuilder(30);
        Require(GetClassNameW(button, name, name.Capacity) != 0 && name.ToString() == "Button",
            "本次受控 HWND 不是原生 Button");
        var (desk, messageReturned, observation) = ObserveAction(() =>
        {
            EnsureCover(occluded: false);
            return BackgroundBaseline(101, occluded: false);
        }, start =>
        {
            Require(button == Child(101), "原生 Button HWND 改变");
            start();
            // BM_CLICK is sent to the actual Button, never to its parent.
            return SendMessageTimeoutValue(button, 0x00F5, IntPtr.Zero, IntPtr.Zero, 0x0022, 500,
                out _) != IntPtr.Zero;
        });
        var after = Counters();
        var changedExactlyOnce = after == (before.Button + 1, before.Canvas);
        var geometry = HasBackgroundGeometry(101, occluded: false);
        var ok = messageReturned && changedExactlyOnce && geometry && IndependentDesktopPreserved(observation, desk.Hwnd);
        Record("bm_click_background_control", ok ? "pass" : "fail", $"原生 BM_CLICK，独立计数 {before} → {after}",
            new { messageReturned, changedExactlyOnce, geometryPreserved = geometry, observation.ForegroundChanged,
                observation.CursorChanged, observation.TargetObservedInForeground, observation.TimelineOverflow,
                observation.SetupMs, observation.CommandMs, observation.ObserveAfterMs,
                observation.ForegroundTimeline, observation.NativeFocus });
    }

    private static void ClickCanvas()
    {
        var before = Counters();
        var expected = $"结果: 按钮={before.Button} 画布={before.Canvas + 1}";
        var (desk, reply, observation) = ObserveAction(() =>
        {
            EnsureCover(occluded: false, controlId: 108);
            return BackgroundBaseline(108, occluded: false);
        }, start =>
        {
            var center = ChildCenter(108);
            return ObservedSession(start, "click", "--x", center.X.ToString(), "--y", center.Y.ToString(),
                "--coord-space", "screen", "--state", "automationid:106", "--expect", expected, "--no-experience");
        });
        var after = Counters();
        var geometry = HasBackgroundGeometry(108, occluded: false);
        var identity = CaptureActionIdentity(reply);
        var ok = ActionSucceeded(reply) && reply.Method == "wm_message" && after == (before.Button, before.Canvas + 1)
            && DesktopPreserved(reply, observation, desk.Hwnd) && geometry && identity;
        Record("click_wm_message", ok ? "pass" : "fail", $"独立画布计数 {before.Canvas} → {after.Canvas}",
            ActionEvidence(reply, observation, desk.Hwnd, geometry, identity));
    }

    private static void TypeIntoEdit()
    {
        var before = ChildText(102);
        var text = "wbcu-" + Guid.NewGuid().ToString("N")[..8];
        var (desk, reply, observation) = ObserveAction(() =>
        {
            EnsureCover(occluded: false, controlId: 102);
            return BackgroundBaseline(102, occluded: false);
        }, start => ObservedSession(start, "type", "--text", text, "--automationid", "102",
            "--state", "automationid:102", "--expect", text));
        var after = ChildText(102);
        var geometry = HasBackgroundGeometry(102, occluded: false);
        var identity = Text(Field(reply.Json, "data"), "session") == _session;
        var ok = ActionSucceeded(reply) && before != text && after == text &&
            DesktopPreserved(reply, observation, desk.Hwnd) && geometry && identity;
        Record("type_background", ok ? "pass" : "fail",
            $"独立读取合成编辑框{(after == text ? "确认写入" : "未确认写入")}; method={reply.Method}",
            ActionEvidence(reply, observation, desk.Hwnd, geometry, identity));
    }

    private static void GhostCursor()
    {
        RequireFixture();
        var desk = Desktop();
        var start = Run("ghost", "start", "--id", _session);
        Require(start.Ok, "无法启动本次会话的 overlay");
        var status = Run("ghost", "status", "--id", _session);
        var pid = Number(status.Json, "pid");
        Require(status.Code == 0 && True(status.Json, "alive") && Text(status.Json, "sessionId") == _session && pid > 0,
            "覆盖层状态没有确认会话所有者");
        var move = Run("ghost", "move", "--id", _session, "--x", "60", "--y", "60");
        Require(move.Ok, "覆盖层移动未受理");
        var shown = WaitUntil(() => FindWindow(pid, GhostClass, true) != IntPtr.Zero, 1500);
        var stop = Run("ghost", "stop", "--id", _session);
        var after = Run("ghost", "status", "--id", _session);
        Require(stop.Ok && True(stop.Json, "stopped") && after.Code != 0 && !True(after.Json, "alive")
            && FindWindow(pid, GhostClass, false) == IntPtr.Zero && Desktop() == desk,
            "覆盖层清理、窗口退场或不抢前台的证据不足");
        RequireFixture();
        if (!shown) throw new Skipped("已核对会话所有权和退场，未独立观测到可见覆盖窗");
        Record("ghost_cursor", "pass", "独立观测到本次会话的覆盖窗出现并退场");
    }

    private static void WindowCapture()
    {
        var output = Path.Combine(_scratch, "fixture.png");
        var reply = Session("capture", "--out", output, "--no-worker");
        Require(reply.Ok && File.Exists(output), $"合成窗口采集失败，exit={reply.Code}");
        var data = Field(reply.Json, "data");
        var width = Number(data, "width");
        var height = Number(data, "height");
        Require(width > 0 && height > 0 && Text(data, "targetHwnd") == HwndHex(_hwnd)
            && Number(data, "targetPid") == _target!.Id && reply.Method.StartsWith("graphics_capture", StringComparison.Ordinal)
            && Field(data, "isStale").ValueKind == JsonValueKind.False, "截图回执未确认 WGC 目标与新鲜性");
        var canvasPixels = CountCanvasPixels(output, width, height);
        Require(canvasPixels > 100, "PNG 像素未独立确认合成画布标志色");
        RequireFixture();
        Record("window_capture", "pass", "本次合成 HWND 的 WGC 回执、PNG 尺寸与画布像素一致",
            new { width, height, canvasPixels, method = reply.Method });
    }

    private static int CountCanvasPixels(string path, int width, int height)
    {
        using var file = File.OpenRead(path);
        Require(width <= 8192 && height <= 8192 && file.Length <= 32 * 1024 * 1024, "夹具 PNG 尺寸超出测试上限");
        Span<byte> header = stackalloc byte[33];
        file.ReadExactly(header);
        Require(header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && header[12..16].SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadInt32BigEndian(header[8..]) == 13
            && BinaryPrimitives.ReadInt32BigEndian(header[16..]) == width
            && BinaryPrimitives.ReadInt32BigEndian(header[20..]) == height
            && header[24] == 8 && header[25] == 6 && header[28] == 0,
            "夹具 PNG 格式或尺寸与回执不符");
        Span<byte> chunk = stackalloc byte[8];
        file.ReadExactly(chunk);
        var len = BinaryPrimitives.ReadInt32BigEndian(chunk);
        // The native fixture capture uses the repo PNG writer: one IDAT, RGBA, no row filters.
        Require(chunk[4..].SequenceEqual("IDAT"u8) && len > 0 && len <= file.Length - file.Position - 4,
            "夹具 PNG 缺少有效压缩数据");
        var compressed = new byte[len];
        file.ReadExactly(compressed);
        using var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var row = new byte[1 + width * 4];
        var count = 0;
        for (var y = 0; y < height; y++)
        {
            zlib.ReadExactly(row);
            Require(row[0] == 0, "夹具 PNG 使用了未知的行滤镜");
            for (var x = 1; x < row.Length; x += 4)
            {
                // Wbcu.TestApp.Win32 writes COLORREF 0x00F0E8E0 in its canvas.
                if (Math.Abs(row[x] - 0xE0) <= 5 && Math.Abs(row[x + 1] - 0xE8) <= 5
                    && Math.Abs(row[x + 2] - 0xF0) <= 5 && row[x + 3] == 255)
                    count++;
            }
        }
        Require(zlib.ReadByte() == -1, "夹具 PNG 含额外像素数据");
        return count;
    }

    private static void MinimizedCapture()
    {
        RequireFixture();
        var output = Path.Combine(_scratch, "minimized.png");
        Require(ShowWindowAsync(_hwnd, 7) && WaitUntil(() => IsIconic(_hwnd), 1500), "合成窗口未进入最小化状态");
        var reply = Session("capture", "--out", output, "--no-worker");
        Require(reply.Code != 0 && Text(reply.Json, "errorCode") == "window_minimized" && !File.Exists(output)
            && IsIconic(_hwnd), "最小化采集没有按 window_minimized 拒绝，或生成了输出");
        RequireFixture();
        // This fixture is disposable. Cleanup closes it while minimized.
        Record("minimized_capture", "pass", "合成窗口的最小化采集返回 window_minimized，未写出 PNG");
    }

    private static void Cleanup()
    {
        var failures = new List<string>();
        if (_session.Length > 0)
        {
            try
            {
                var end = Run("session", "end", "--id", _session);
                if (!end.Ok || Text(end.Json, "endedSession") != _session || !True(end.Json, "ghostStopped"))
                    failures.Add("会话或覆盖层清理未获确认");
            }
            catch (Exception ex) { failures.Add("会话清理: " + ex.Message); }
        }
        foreach (var proc in new[] { _cover, _target })
        {
            if (proc is null) continue;
            using (proc)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.CloseMainWindow();
                        if (!proc.WaitForExit(2000))
                        {
                            proc.Kill();
                            if (!proc.WaitForExit(2000)) failures.Add($"夹具 PID {proc.Id} 未退出");
                        }
                    }
                }
                catch (Exception ex) { failures.Add("夹具清理: " + ex.Message); }
            }
        }
        try { Directory.Delete(_scratch, recursive: true); }
        catch (Exception ex) { failures.Add("合成采集文件清理: " + ex.Message); }
        Require(failures.Count == 0, string.Join("; ", failures));
        Record("cleanup", "pass", "仅清理本次会话、自启夹具与临时合成输出");
    }

    private static Reply Run(params string[] args) => Run(args, beforeLaunch: null);

    private static Reply Run(string[] args, Action? beforeLaunch)
    {
        if (_verbose) Console.WriteLine("  > wbcu " + string.Join(' ', args));
        var info = new ProcessStartInfo(_wbcu)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--json");
        beforeLaunch?.Invoke();
        using var proc = Process.Start(info) ?? throw new InvalidOperationException("引擎进程启动失败");
        using var timeout = new CancellationTokenSource(CommandTimeoutMs);
        var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            proc.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            if (!proc.HasExited)
            {
                proc.Kill(); // Do not kill grandchildren or a shared process.
                proc.WaitForExit(2000);
            }
            throw new TimeoutException($"{args[0]} 命令超过 {CommandTimeoutMs / 1000}s");
        }
        using var doc = JsonDocument.Parse(stdout.GetAwaiter().GetResult());
        return new Reply(proc.ExitCode, doc.RootElement.Clone());
    }

    private static bool ActionSucceeded(Reply reply) => reply.Ok && True(reply.Json, "delivered")
        && True(reply.Json, "verified") && Text(Field(reply.Json, "verification"), "result") == "success";
    private static bool SafetyPreserved(Reply reply) => True(reply.Json, "frontAppPreserved") && True(reply.Json, "physicalCursorPreserved");
    private static bool CaptureActionIdentity(Reply reply)
    {
        var data = Field(reply.Json, "data");
        var window = Field(data, "window");
        return Text(data, "session") == _session && Text(window, "hwnd") == HwndHex(_hwnd)
            && Number(window, "pid") == _target!.Id;
    }

    private static (int Button, int Canvas) Counters()
    {
        var match = Regex.Match(ChildText(106), @"^结果: 按钮=([0-9]+) 画布=([0-9]+)$");
        Require(match.Success, "无法从合成结果控件读取独立计数");
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    private static IntPtr Child(int id)
    {
        RequireFixture();
        var hwnd = GetDlgItem(_hwnd, id);
        Require(Pid(hwnd) == _target!.Id, $"已失去本次合成控件 HWND ({id})");
        return hwnd;
    }

    private static POINT ChildCenter(int id)
    {
        var rect = Bounds(Child(id));
        return new POINT { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
    }

    private static string ChildText(int id)
    {
        var buffer = new StringBuilder(256);
        Require(SendMessageTimeoutW(Child(id), 0x000D, new IntPtr(buffer.Capacity), buffer, 0x0002, 500, out _) != IntPtr.Zero,
            $"读取本次合成控件文本超时 ({id})");
        return buffer.ToString();
    }

    private static (IntPtr Hwnd, int X, int Y) Desktop()
    {
        var foreground = GetForegroundWindow();
        var cursorObserved = GetCursorPos(out var point);
        Require(foreground != IntPtr.Zero && cursorObserved, "无法观察前台或真实鼠标位置");
        return (foreground, point.X, point.Y);
    }

    private static RECT Bounds(IntPtr hwnd)
    {
        Require(GetWindowRect(hwnd, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top, "无有效窗口矩形");
        return rect;
    }

    private static int Pid(IntPtr hwnd) => GetWindowThreadProcessId(hwnd, out var pid) == 0 ? 0 : (int)pid;
    private static bool OwnsWindow(IntPtr hwnd, int pid, string expectedClass)
    {
        if (hwnd == IntPtr.Zero || Pid(hwnd) != pid || !IsWindow(hwnd)) return false;
        var cls = new StringBuilder(120);
        return GetClassNameW(hwnd, cls, cls.Capacity) > 0 && cls.ToString() == expectedClass;
    }

    private static IntPtr FindWindow(int pid, string cls, bool visibleOnly)
    {
        IntPtr result = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!OwnsWindow(hwnd, pid, cls) || (visibleOnly && !IsWindowVisible(hwnd))) return true;
            result = hwnd;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static bool WaitUntil(Func<bool> test, int ms = 5000)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            if (test()) return true;
            Thread.Sleep(40);
        } while (clock.ElapsedMilliseconds < ms);
        return false;
    }

    private static JsonElement Field(JsonElement json, string name) => json.ValueKind == JsonValueKind.Object
        && json.TryGetProperty(name, out var value) ? value : default;
    private static string Text(JsonElement json, string name) => Field(json, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() ?? "" : "";
    private static int Number(JsonElement json, string name) => Field(json, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var value) ? value : 0;
    private static bool True(JsonElement json, string name) => Field(json, name).ValueKind == JsonValueKind.True;
    private static string HwndHex(IntPtr hwnd) => $"0x{hwnd.ToInt64():X}";
    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }

    private static Dictionary<string, string> ParseArgs(string[] argv)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < argv.Length; i++)
        {
            if (!argv[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("用法: --wbcu PATH --app PATH --json PATH [--only CASE]");
            var key = argv[i][2..];
            values[key] = i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal) ? argv[++i] : "true";
        }
        return values;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public POINT Point;
        public uint LPrivate;
    }

    private delegate bool WindowCallback(IntPtr hwnd, IntPtr data);
    private delegate void WinEventCallback(IntPtr hook, uint evt, IntPtr hwnd, int objectId, int childId, uint threadId, uint time);

    [DllImport("kernel32.dll")] private static extern long GetTickCount64();
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        WinEventCallback callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG message, IntPtr hwnd, uint first, uint last, uint remove);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG message);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder cls, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr length, StringBuilder text, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutValue(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int cmd);
}
