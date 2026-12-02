using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Interop.UIAutomationClient;

internal static class Program
{
    private static readonly string[] Probes = ["raw", "control", "content", "msaa", "win32"];
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const int LegacyPattern = 10018;
    private const int MaxDepth = 32;

    private sealed record Target(int Pid, nint Hwnd, int Nodes, int TimeoutMs, string? Probe)
    {
        internal string HwndHex => $"0x{Hwnd.ToInt64():X}";
    }

    private sealed record Observation(string Status, object? Data = null, string? Reason = null, string? HResult = null);
    private sealed class TreeCounts
    {
        public int Count { get; set; }
        public int TraversalErrors { get; set; }
        public bool Truncated { get; set; }
        public Dictionary<string, int> ControlTypes { get; } = new();
        public Dictionary<string, int> Frameworks { get; } = new();
        public int LegacyAvailable { get; set; }
        public int LegacyUnavailable { get; set; }
        public int LegacyUnknown { get; set; }
    }

    [MTAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return Emit(new Observation("unsupported", Reason: "windows_required"), 2);
        return RunWindows(args);
    }

    [SupportedOSPlatform("windows")]
    private static int RunWindows(string[] args)
    {
        Target target;
        try { target = Parse(args); }
        catch (ArgumentException) { return Emit(new Observation("error", Reason: "provide_valid_pid_hwnd_nodes_timeout"), 2); }
        if (!OwnsTarget(target)) return Emit(new Observation("target_mismatch"), 2);

        if (target.Probe is { } probe)
        {
            Observation result;
            try
            {
                result = probe switch
                {
                    "win32" => WindowStructure(target),
                    "msaa" => Msaa(target),
                    _ => UiaView(target, probe),
                };
                if (!OwnsTarget(target)) result = new Observation("target_mismatch");
            }
            catch (COMException ex) { result = FromComFailure(ex.HResult); }
            catch (Exception ex) { result = new Observation("error", Reason: ex.GetType().Name); }
            return Emit(result, 0);
        }

        var sw = Stopwatch.StartNew();
        var results = new Dictionary<string, Observation>();
        // Providers can be hung. Separate processes give independently bounded
        // observations and leave the desktop app untouched when a query times out.
        foreach (var name in Probes) results[name] = RunProbe(target, name);
        var stillOwned = OwnsTarget(target);
        var complete = stillOwned && results.Values.All(result => result.Status == "observed");
        var bounded = stillOwned && results.Values.All(result => result.Status is "observed" or "partial" or "unsupported");
        return Emit(new
        {
            ok = bounded,
            complete,
            target = new { target.Pid, hwnd = target.HwndHex, stillOwned },
            limits = new { maxNodesPerView = target.Nodes, maxDepth = MaxDepth, timeoutMsPerProbe = target.TimeoutMs },
            durationMs = sw.ElapsedMilliseconds,
            probes = results,
        }, !stillOwned ? 2 : bounded ? 0 : 3);
    }

    private static Observation RunProbe(Target target, string probe)
    {
        var host = Environment.ProcessPath;
        if (host is null) return new Observation("error", Reason: "host_unavailable");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in new[] { "--pid", target.Pid.ToString(), "--hwnd", target.HwndHex,
                     "--max-nodes", target.Nodes.ToString(), "--timeout-ms", target.TimeoutMs.ToString(), "--probe", probe })
            info.ArgumentList.Add(arg);

        try
        {
            using var child = Process.Start(info);
            if (child is null) return new Observation("error", Reason: "probe_start_failed");
            using var timeout = new CancellationTokenSource(target.TimeoutMs);
            var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                if (!child.HasExited)
                {
                    try { child.Kill(); }
                    catch (InvalidOperationException) when (child.HasExited) { }
                    child.WaitForExit(1000);
                }
                return new Observation("timeout", Reason: "probe_deadline");
            }
            var result = JsonSerializer.Deserialize<Observation>(stdout.Result, Wire);
            return result ?? new Observation("error", Reason: "empty_probe_result");
        }
        catch (Exception ex) { return new Observation("error", Reason: ex.GetType().Name); }
    }

    [SupportedOSPlatform("windows")]
    private static Observation UiaView(Target target, string view)
    {
        IUIAutomation uia = new CUIAutomation8();
        var root = uia.ElementFromHandle(target.Hwnd);
        if (root is null) return new Observation("unsupported", Reason: "no_uia_root");
        var walker = view switch
        {
            "raw" => uia.RawViewWalker,
            "control" => uia.ControlViewWalker,
            _ => uia.ContentViewWalker,
        };
        if (walker is null) return new Observation("unsupported", Reason: "missing_uia_view");

        var counts = new TreeCounts();
        // Start from the exact HWND. Never normalize to an ancestor of the
        // window, search other application windows, or read UI text fields.
        bool? rootIncluded = view switch
        {
            "raw" => true,
            "control" => TryRead(() => root.CurrentIsControlElement != 0),
            _ => TryRead(() => root.CurrentIsControlElement != 0 && root.CurrentIsContentElement != 0),
        };
        if (rootIncluded is null) counts.TraversalErrors++;
        Visit(root, 0, rootIncluded == true);
        return new Observation(counts.TraversalErrors > 0 || counts.Truncated || counts.LegacyUnknown > 0 ? "partial" : "observed",
            new { view, rootIncluded, counts.Count, counts.Truncated, counts.TraversalErrors, counts.ControlTypes,
                counts.Frameworks, legacyPattern = new { available = counts.LegacyAvailable,
                    unavailable = counts.LegacyUnavailable, unknown = counts.LegacyUnknown } });

        void Visit(IUIAutomationElement node, int depth, bool include)
        {
            if (include)
            {
                if (counts.Count >= target.Nodes) { counts.Truncated = true; return; }
                counts.Count++;
                var control = TryRead(() => node.CurrentControlType);
                Bump(counts.ControlTypes, control is int type ? ControlType(type) : "read_error");
                string framework;
                try { framework = Framework(node.CurrentFrameworkId); }
                catch (COMException) { framework = "read_error"; }
                Bump(counts.Frameworks, framework);
                if (control is null || framework == "read_error") counts.TraversalErrors++;

                try
                {
                    if (node.GetCurrentPattern(LegacyPattern) is null) counts.LegacyUnavailable++;
                    else counts.LegacyAvailable++;
                }
                catch (COMException ex)
                {
                    // E_NOINTERFACE / UIA_E_NOTSUPPORTED specifically indicate
                    // the pattern is unavailable. Other errors remain unknown.
                    if (IsUnsupported(ex.HResult)) counts.LegacyUnavailable++;
                    else counts.LegacyUnknown++;
                }
            }

            // The provider controls the tree. Bound depth, visited nodes and
            // total subprocess time even when it cycles or blocks.
            IUIAutomationElement? child;
            try { child = walker.GetFirstChildElement(node); }
            catch (COMException) { counts.TraversalErrors++; return; }
            if (child is not null && depth >= MaxDepth) { counts.Truncated = true; return; }
            while (child is not null)
            {
                if (counts.Count >= target.Nodes) { counts.Truncated = true; return; }
                Visit(child, depth + 1, true);
                try { child = walker.GetNextSiblingElement(child); }
                catch (COMException) { counts.TraversalErrors++; return; }
            }
        }
    }

    private static Observation Msaa(Target target)
    {
        const uint ObjIdClient = 0xfffffffc;
        var iid = typeof(IAccessibleRoot).GUID;
        var hresult = AccessibleObjectFromWindow(target.Hwnd, ObjIdClient, in iid, out var root);
        if (hresult < 0) return FromComFailure(hresult);
        if (root is null) return new Observation("unsupported", Reason: "no_msaa_client_root");

        Observation role;
        Observation children;
        try
        {
            // CHILDID_SELF. String/custom roles are intentionally not emitted.
            var raw = root[0];
            role = raw is int id && id is >= 1 and <= 64
                ? new Observation("observed", new { id })
                : new Observation("observed", new { kind = raw is string ? "custom_unreported" : "nonstandard_unreported" });
        }
        catch (COMException ex) { role = FromComFailure(ex.HResult); }
        catch (Exception ex) { role = new Observation("error", Reason: ex.GetType().Name); }
        try
        {
            var count = root.ChildCount;
            children = count >= 0 ? new Observation("observed", new { count }) : new Observation("error", Reason: "invalid_child_count");
        }
        catch (COMException ex) { children = FromComFailure(ex.HResult); }
        catch (Exception ex) { children = new Observation("error", Reason: ex.GetType().Name); }
        return new Observation(role.Status == "observed" && children.Status == "observed" ? "observed" : "partial",
            new { objectId = "OBJID_CLIENT", role, childCount = children });
    }

    private static Observation WindowStructure(Target target)
    {
        var children = new Dictionary<(int Pid, string Class), int>();
        var processEdges = new Dictionary<(int ParentPid, int ChildPid), int>();
        var seen = 0;
        var truncated = false;
        var unavailable = 0;
        EnumChildWindows(target.Hwnd, (hwnd, _) =>
        {
            if (seen >= target.Nodes) { truncated = true; return false; }
            seen++;
            var parent = GetAncestor(hwnd, 1); // GA_PARENT, not owner
            if (!IsChild(target.Hwnd, hwnd) || (parent != target.Hwnd && !IsChild(target.Hwnd, parent))
                || GetWindowThreadProcessId(hwnd, out var pid) == 0
                || GetWindowThreadProcessId(parent, out var parentPid) == 0)
            {
                unavailable++;
                return true;
            }
            var cls = WindowClass(hwnd);
            if (cls == "read_error") unavailable++;
            Bump(children, ((int)pid, cls));
            Bump(processEdges, ((int)parentPid, (int)pid));
            return true;
        }, 0);
        var dpi = GetDpiForWindow(target.Hwnd);
        var context = GetWindowDpiAwarenessContext(target.Hwnd);
        var awareness = context == 0 ? -1 : GetAwarenessFromDpiAwarenessContext(context);
        var dpiInfo = dpi == 0 ? new Observation("unsupported", Reason: "window_dpi_unavailable")
            : new Observation("observed", new { dpi, awareness = awareness switch
                { 0 => "unaware", 1 => "system_aware", 2 => "per_monitor_aware", _ => "unknown" } });
        var rootClass = WindowClass(target.Hwnd);
        return new Observation(truncated || unavailable > 0 || dpiInfo.Status != "observed" || rootClass == "read_error" ? "partial" : "observed", new
        {
            rootClass,
            childCount = seen,
            unavailable,
            truncated,
            classesByProcess = children.Select(row => new { row.Key.Pid, windowClass = row.Key.Class, count = row.Value }),
            parentProcessEdges = processEdges.Select(row => new { row.Key.ParentPid, row.Key.ChildPid, count = row.Value }),
            dpi = dpiInfo,
        });
    }

    private static string WindowClass(nint hwnd)
    {
        var value = new StringBuilder(256);
        if (GetClassNameW(hwnd, value, value.Capacity) == 0) return "read_error";
        // Known structural classes only. A window can register arbitrary text
        // as its class, so avoid emitting unknown provider-supplied strings.
        var cls = value.ToString();
        return cls switch
        {
            "WeChatLoginWndForPC" or "WeChatMainWndForPC" or "WeChatLoginWnd" or "WeChatMainWnd"
           or "WeChatLogin" or "WeChat" or "WeChatLoginWindow" or "WeChatMainWindow"
           or "WeChatAppExWnd" or "TXGuiFoundation" or "WeComMainWnd" or "WXWorkMainWnd"
           or "Chrome_RenderWidgetHostHWND" or "Chrome_WidgetWin_0" or "Chrome_WidgetWin_1" or "Chrome_WidgetWin_2"
           or "Intermediate D3D Window" or "ApplicationFrameWindow" or "Windows.UI.Core.CoreWindow"
           or "DesktopWindowXamlSource" or "CASCADIA_HOSTING_WINDOW_CLASS"
           or "wbcu-testapp-main" or "wbcu-testapp-canvas" or "#32770" => cls,
            _ when cls.StartsWith("Qt", StringComparison.Ordinal) => "Qt_class_family",
            _ when cls.StartsWith("HwndWrapper[", StringComparison.Ordinal) => "HwndWrapper_class_family",
            _ when cls.StartsWith("WindowsForms10.", StringComparison.Ordinal) => "WinForms_class_family",
            _ when cls.ToUpperInvariant() is "BUTTON" or "EDIT" or "STATIC" or "LISTBOX" or "COMBOBOX" or "SCROLLBAR"
                => cls.ToUpperInvariant(),
            _ => "other_unreported",
        };
    }

    private static string Framework(string? value) => value switch
    {
        "Win32" or "WinForm" or "WinForms" or "WPF" or "XAML" or "DirectUI" or "UIA"
          or "WinUI" or "Chrome" or "Chromium" or "Edge" or "Qt" or "WebView2" or "Silverlight" => value,
        null or "" => "unset",
        _ => "other_unreported",
    };

    private static readonly string[] ControlTypeNames = ["Button", "Calendar", "CheckBox", "ComboBox", "Edit", "Hyperlink", "Image",
            "ListItem", "List", "Menu", "MenuBar", "MenuItem", "ProgressBar", "RadioButton", "ScrollBar",
            "Slider", "Spinner", "StatusBar", "Tab", "TabItem", "Text", "ToolBar", "ToolTip", "Tree",
            "TreeItem", "Custom", "Group", "Thumb", "DataGrid", "DataItem", "Document", "SplitButton",
            "Window", "Pane", "Header", "HeaderItem", "Table", "TitleBar", "Separator", "SemanticZoom", "AppBar"];
    private static string ControlType(int id) => id >= 50000 && id - 50000 < ControlTypeNames.Length
        ? ControlTypeNames[id - 50000] : "other_unreported";

    private static T? TryRead<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (COMException) { return null; }
    }
    private static void Bump<T>(Dictionary<T, int> counts, T key) where T : notnull =>
        counts[key] = counts.GetValueOrDefault(key) + 1;
    private static bool OwnsTarget(Target target) => IsWindow(target.Hwnd)
        && GetWindowThreadProcessId(target.Hwnd, out var pid) != 0 && pid == target.Pid;
    private static bool IsUnsupported(int hr) => (uint)hr is 0x80004001 or 0x80004002 or 0x80040154 or 0x80040204
        or 0x80020003 or 0x80020006;
    private static Observation FromComFailure(int hr) => new(
        IsUnsupported(hr) ? "unsupported" : (uint)hr is 0x800705b4 or 0x8001011f or 0x80131505 ? "timeout" : "error",
        Reason: "provider_hresult", HResult: $"0x{(uint)hr:X8}");

    private static Target Parse(string[] args)
    {
        if (args.Length % 2 != 0) throw new ArgumentException();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (args[i] is not ("--pid" or "--hwnd" or "--max-nodes" or "--timeout-ms" or "--probe")
                || !values.TryAdd(args[i], args[i + 1])) throw new ArgumentException();
        }
        if (!int.TryParse(values.GetValueOrDefault("--pid"), out int pid) || pid <= 0) throw new ArgumentException();
        string text = values.GetValueOrDefault("--hwnd", "");
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!long.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out var hwnd) || hwnd <= 0 || (IntPtr.Size == 4 && hwnd > int.MaxValue))
            throw new ArgumentException();
        if (!int.TryParse(values.GetValueOrDefault("--max-nodes", "200"), out var nodes) || nodes is < 1 or > 1024
            || !int.TryParse(values.GetValueOrDefault("--timeout-ms", "2200"), out var timeout) || timeout is < 500 or > 10000)
            throw new ArgumentException();
        var probe = values.GetValueOrDefault("--probe");
        if (probe is not null && !Probes.Contains(probe)) throw new ArgumentException();
        return new Target(pid, (nint)hwnd, nodes, timeout, probe);
    }

    private static int Emit(object result, int code)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, Wire));
        return code;
    }

    [ComImport, Guid("618736e0-3c3d-11cf-810c-00aa00389b71"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IAccessibleRoot
    {
        [DispId(-5001)] int ChildCount { get; }
        [DispId(-5006)] object this[[MarshalAs(UnmanagedType.Struct)] object childId]
        {
            [return: MarshalAs(UnmanagedType.Struct)] get;
        }
    }

    private delegate bool EnumChildCallback(nint hwnd, nint data);
    [DllImport("oleacc.dll", ExactSpelling = true)]
    private static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessibleRoot? accessible);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint hwnd, EnumChildCallback callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder result, int limit);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(nint context);
}
