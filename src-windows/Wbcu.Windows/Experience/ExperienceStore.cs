using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Interop.UIAutomationClient;
using Wbcu.Contract;
using Wbcu.Windows.Discovery;
using Wbcu.Windows.Input;
using Wbcu.Windows.Uia;
using Wbcu.Windows.Win32;

namespace Wbcu.Windows.Experience;

/// <summary>Optional per-user observations. The legacy experience folder is never read or changed.</summary>
public static class ExperienceStore
{
    private const int NodeLimit = 2000;
    private const int DepthLimit = 16;
    private const long MaxRecordBytes = 128 * 1024;

    internal sealed record AppBuild(string AppKey, string BuildKey, string Version);

    public sealed class Candidate
    {
        internal AppBuild Build { get; }
        internal IntPtr Hwnd { get; }
        internal int Pid { get; }
        internal long ProcessStarted { get; }
        internal ElementMemory Structure { get; }
        internal Selector ActionSelector { get; }
        internal Selector StateSelector { get; }
        internal StateExpectation Expectation { get; }
        public bool HasHistory { get; internal set; }
        internal ElementMemory? WorkflowStateStructure { get; set; }

        internal Candidate(AppBuild build, WindowInfo window, long processStarted, ElementMemory structure, Selector action,
                           Selector state, StateExpectation expectation)
        {
            Build = build;
            Hwnd = window.Hwnd;
            Pid = window.Pid;
            ProcessStarted = processStarted;
            Structure = structure;
            ActionSelector = action;
            StateSelector = state;
            Expectation = expectation;
        }
    }

    public sealed record DispatchAttempt(bool Attempted, bool Delivered, string Method, double DispatchMs);

    private static readonly IReadOnlyDictionary<string, int> Roles = Enumerable.Range(50000, 41)
        .ToDictionary(UiaIds.ControlTypeName, role => role, StringComparer.Ordinal);

    public static Candidate? Prepare(WindowInfo window, UiaSnapshot snapshot, Selector? action,
                                     Selector? state, StateExpectation expected, string? workflowBefore = null)
    {
        if (!AppExperience.HasExactExpectation(expected) || !IsExactId(action) || !IsExactId(state))
            return null;
        var node = Unique(snapshot, action!);
        var stateNode = Unique(snapshot, state!);
        if (node is not { Enabled: true } || stateNode == null ||
            (workflowBefore == null && TextNormalize.Matches(StateValue(stateNode), expected.Value!, expected.Match)) ||
            !TryStructure(snapshot, node, out var structure) || GetBuild(window) is not { } build ||
            ProcessStart(window.Pid) is not { } processStarted)
            return null;

        var candidate = new Candidate(build, window, processStarted, structure, action!, state!, expected);
        if (workflowBefore != null)
        {
            if (!string.Equals(StateValue(stateNode), workflowBefore, StringComparison.Ordinal) ||
                !TryStructure(snapshot, stateNode, out var stateStructure)) return null;
            candidate.WorkflowStateStructure = stateStructure;
            return candidate;
        }
        try
        {
            var directory = PrivateDirectory(create: false);
            var stored = directory == null ? null : Load(directory, build.BuildKey);
            candidate.HasHistory = stored != null && stored.AppKey == build.AppKey && stored.AppVersion == build.Version
                && stored.Elements.Any(element => element.SameStructure(structure));
        }
        catch (Exception error) when (IsStorageError(error)) { }

        return candidate;
    }

    /// <summary>A validated path, or a miss before dispatch. After an attempted invocation, never retry.</summary>
    public static DispatchAttempt TryDispatch(Candidate candidate, WindowInfo window, string? workflowBefore = null)
    {
        var miss = new DispatchAttempt(false, false, "", 0);
        if ((workflowBefore == null ? !candidate.HasHistory : candidate.WorkflowStateStructure == null)
            || !MatchesBinding(candidate, window)) return miss;

        var clock = Stopwatch.StartNew();
        try
        {
            return UiaThread.Instance.Run(uia =>
            {
                IUIAutomationElement? element;
                object? pattern;
                string method;
                try
                {
                    var root = uia.ElementFromHandle(window.Hwnd);
                    element = BoundElement(uia, root, candidate.Structure, candidate.ActionSelector.Value, candidate.Pid);
                    if (element == null || element.CurrentIsEnabled == 0) return miss;
                    pattern = GetPattern(element, UiaIds.InvokePattern);
                    if (pattern is IUIAutomationInvokePattern) method = "uia_invoke";
                    else if ((pattern = GetPattern(element, UiaIds.SelectionItemPattern)) is IUIAutomationSelectionItemPattern)
                        method = "uia_select";
                    else if ((pattern = GetPattern(element, UiaIds.TogglePattern)) is IUIAutomationTogglePattern)
                        method = "uia_toggle";
                    else return miss;

                    if (workflowBefore != null && !StateMatches(uia, root, candidate, workflowBefore)) return miss;
                }
                catch (COMException) { return miss; }

                if (workflowBefore != null && clock.ElapsedMilliseconds >= 1250) return miss;

                // On failure the provider may have acted before returning the error.
                try
                {
                    switch (pattern)
                    {
                        case IUIAutomationInvokePattern invoke: invoke.Invoke(); break;
                        case IUIAutomationSelectionItemPattern select: select.Select(); break;
                        case IUIAutomationTogglePattern toggle: toggle.Toggle(); break;
                    }
                    return new DispatchAttempt(true, true, method, clock.Elapsed.TotalMilliseconds);
                }
                catch (COMException)
                {
                    return new DispatchAttempt(true, false, method, clock.Elapsed.TotalMilliseconds);
                }
            }, timeoutMs: 1500);
        }
        catch (Cli.CliError)
        {
            // A timed-out work item may still reach the provider; it cannot safely fall back.
            return new DispatchAttempt(true, false, "", clock.Elapsed.TotalMilliseconds);
        }
    }

    private static IUIAutomationElement? BoundElement(IUIAutomation uia, IUIAutomationElement? root,
                                                       ElementMemory structure, string identifier, int pid)
    {
        var element = root;
        if (element == null || element.CurrentControlType != structure.Roles[0]) return null;
        var walker = uia.RawViewWalker;
        for (var depth = 0; depth < structure.Path.Length; depth++)
        {
            var child = walker.GetFirstChildElement(element);
            for (var index = 0; child != null && index < structure.Path[depth]; index++)
                child = walker.GetNextSiblingElement(child);
            if (child == null || child.CurrentControlType != structure.Roles[depth + 1]) return null;
            element = child;
        }

        if (element.CurrentAutomationId != identifier || element.CurrentProcessId != pid) return null;
        var filter = uia.CreatePropertyCondition(UiaIds.AutomationIdProperty, identifier);
        var matches = root!.FindAll(TreeScope.TreeScope_Descendants, filter);
        return matches != null && matches.Length == 1 && uia.CompareElements(element, matches.GetElement(0)) != 0
            ? element : null;
    }

    internal static bool ConfirmWorkflowState(Candidate candidate, WindowInfo window, string value) =>
        MatchesBinding(candidate, window) && UiaThread.Instance.Run(uia =>
            StateMatches(uia, uia.ElementFromHandle(window.Hwnd), candidate, value), timeoutMs: 1500);

    private static bool StateMatches(IUIAutomation uia, IUIAutomationElement root, Candidate candidate, string value)
    {
        var state = BoundElement(uia, root, candidate.WorkflowStateStructure!, candidate.StateSelector.Value, candidate.Pid);
        if (state == null) return false;
        var actual = (GetPattern(state, UiaIds.ValuePattern) as IUIAutomationValuePattern)?.CurrentValue;
        if (string.IsNullOrEmpty(actual))
            actual = (GetPattern(state, UiaIds.TextPattern) as IUIAutomationTextPattern)?.DocumentRange.GetText(1024);
        if (string.IsNullOrEmpty(actual)) actual = state.CurrentName;
        return string.Equals(actual, value, StringComparison.Ordinal);
    }

    internal static bool IsVerifiedNativeTransition(WindowInfo window, UiaSnapshot after,
        Selector? state, VerifyReport report, StateExpectation expected)
    {
        if (!IsExactId(state) || !AppExperience.IsVerifiedTransition(report, expected, delivered: true))
            return false;
        var node = Unique(after, state!);
        return node != null && node.Path.SequenceEqual(report.ActualState!.Path) &&
            node.ControlType == report.ActualState.Role && node.AutomationId == report.ActualState.Identifier &&
            WindowEnumerator.Get(window.Hwnd) is { } live && live.Pid == window.Pid;
    }

    internal static bool CanVerifyNativeButton(UiaSnapshot? before, Selector? state, StateExpectation expected) =>
        before != null && IsExactId(state) && AppExperience.HasExactExpectation(expected) &&
        Unique(before, state!) is { } node && !TextNormalize.Matches(StateValue(node), expected.Value!, expected.Match);

    public static bool RecordVerified(Candidate? candidate, WindowInfo window, UiaSnapshot after,
                                      VerifyReport report, bool delivered, string method, double elapsedMs)
    {
        if (candidate == null || method is not ("uia_invoke" or "uia_select" or "uia_toggle" or TargetedInput.MethodWin32Button)
            || !AppExperience.IsVerifiedTransition(report, candidate.Expectation, delivered)
            || !MatchesBinding(candidate, window) || !double.IsFinite(elapsedMs) || elapsedMs < 0)
            return false;

        var liveTarget = Unique(after, candidate.ActionSelector);
        var liveState = Unique(after, candidate.StateSelector);
        if (liveTarget == null || liveState == null ||
            !TryStructure(after, liveTarget, out var structure) || !candidate.Structure.SameStructure(structure) ||
            !liveState.Path.SequenceEqual(report.ActualState!.Path) || liveState.ControlType != report.ActualState.Role ||
            liveState.AutomationId != report.ActualState.Identifier)
            return false;

        try
        {
            var directory = PrivateDirectory(create: true)!;
            using var writeLock = AcquireLock(directory);
            if (writeLock == null) return false;
            var build = candidate.Build;
            var exp = Load(directory, build.BuildKey) ?? new AppExperience
            {
                Schema = AppExperience.CurrentSchema, AppKey = build.AppKey,
                BuildKey = build.BuildKey, AppVersion = build.Version,
            };
            if (exp.AppKey != build.AppKey || exp.AppVersion != build.Version) return false;
            exp.AddVerified(candidate.Structure, elapsedMs);
            Save(directory, exp);
            return true;
        }
        catch (Exception error) when (IsStorageError(error)) { return false; }
    }

    public static List<AppExperience> List()
    {
        var result = new List<AppExperience>();
        try
        {
            var directory = PrivateDirectory(create: false);
            if (directory == null) return result;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                if (!AppExperience.IsKey(key)) continue;
                try
                {
                    if (Load(directory, key) is { } exp) result.Add(exp);
                }
                catch (Exception error) when (IsStorageError(error)) { }
            }
        }
        catch (Exception error) when (IsStorageError(error)) { }
        return result.OrderBy(exp => exp.AppKey, StringComparer.Ordinal).ToList();
    }

    public static int Clear(string? appKey)
    {
        try
        {
            var directory = PrivateDirectory(create: false);
            if (directory == null) return 0;
            using var writeLock = AcquireLock(directory);
            if (writeLock == null) return 0;
            var removed = 0;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                if (!AppExperience.IsKey(key)) continue;
                try
                {
                    var exp = Load(directory, key);
                    if (exp == null || (!string.IsNullOrEmpty(appKey) &&
                        !string.Equals(exp.AppKey, appKey, StringComparison.OrdinalIgnoreCase))) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (Exception error) when (IsStorageError(error)) { }
            }
            return removed;
        }
        catch (Exception error) when (IsStorageError(error)) { return 0; }
    }

    private static string StateValue(UiaNode node) => node.Value.Length > 0 ? node.Value : node.Name;

    private static bool IsExactId(Selector? selector) =>
        selector is { Kind: SelectorKind.AutomationId, Nth: 0, Contains: false, Value.Length: > 0 and <= 512 };

    private static UiaNode? Unique(UiaSnapshot snapshot, Selector selector)
    {
        if (snapshot.Truncated || snapshot.Nodes.Count >= NodeLimit || snapshot.Nodes.Any(node => node.Depth >= DepthLimit))
            return null;
        UiaNode? match = null;
        foreach (var node in snapshot.Nodes)
        {
            if (node.Path.Length == 0 || node.AutomationId != selector.Value) continue;
            if (match != null) return null;
            match = node;
        }
        return match;
    }

    private static bool TryStructure(UiaSnapshot snapshot, UiaNode node, out ElementMemory structure)
    {
        var path = node.Path;
        var roles = new int[path.Length + 1];
        structure = new ElementMemory { Path = path.ToArray(), Roles = roles };
        foreach (var ancestor in snapshot.Nodes)
        {
            var depth = ancestor.Path.Length;
            if (depth <= path.Length && path.AsSpan(0, depth).SequenceEqual(ancestor.Path) &&
                Roles.TryGetValue(ancestor.ControlType, out var role)) roles[depth] = role;
        }
        return structure.HasValidStructure();
    }

    private static object? GetPattern(IUIAutomationElement element, int pattern)
    {
        try { return element.GetCurrentPattern(pattern); }
        catch (COMException) { return null; }
    }

    private static bool MatchesBinding(Candidate candidate, WindowInfo window) =>
        candidate.Hwnd == window.Hwnd && candidate.Pid == window.Pid &&
        WindowEnumerator.Get(window.Hwnd) is { } live && candidate.Pid == live.Pid &&
        ProcessStart(live.Pid) == candidate.ProcessStarted && GetBuild(live) == candidate.Build;

    internal static long? ProcessStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static AppBuild? GetBuild(WindowInfo window)
    {
        // A hosted CoreWindow does not identify the actual application via the host executable.
        if (window.Pid <= 0 || window.Class.Length == 0 || !Path.IsPathFullyQualified(window.Exe) ||
            string.Equals(Path.GetFileName(window.Exe), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var executable = Path.GetFullPath(window.Exe);
            var info = new FileInfo(executable);
            if (!info.Exists) return null;
            string version;
            string fingerprint;
            if (window.PackageFamily.Length > 0)
            {
                var fullName = PackageFullName(window.Pid);
                var components = fullName.Split('_');
                if (components.Length < 5 || !Version.TryParse(components[1], out var packageVersion)
                    || packageVersion.Revision < 0 || window.AppUserModelId.Length == 0)
                    return null;
                version = packageVersion.ToString();
                fingerprint = fullName + "|" + window.AppUserModelId;
            }
            else
            {
                var metadata = FileVersionInfo.GetVersionInfo(executable);
                if (metadata.FileVersion == null) return null;
                version = new Version(metadata.FileMajorPart, metadata.FileMinorPart, metadata.FileBuildPart,
                    metadata.FilePrivatePart).ToString();
                fingerprint = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }
            var appKey = AppExperience.KeyOf(executable, window.PackageFamily, window.Class);
            return new AppBuild(appKey, AppExperience.HashKey(appKey, version, fingerprint), version);
        }
        catch (Exception error) when (IsStorageError(error) || error is ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFullName(IntPtr process, ref uint length, StringBuilder? value);

    private static string PackageFullName(int pid)
    {
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            uint length = 0;
            if (GetPackageFullName(process, ref length, null) != 122 || length is 0 or > 1024) return "";
            var value = new StringBuilder((int)length);
            return GetPackageFullName(process, ref length, value) == 0 ? value.ToString() : "";
        }
        finally { Native.CloseHandle(process); }
    }

    internal static string? PrivateDirectory(bool create, bool workflow = false)
    {
        var root = Paths.Root;
        RejectReparsePoint(root);
        var scope = Environment.GetEnvironmentVariable(workflow ? "WBCU_WORKFLOW_SCOPE" : "WBCU_EXPERIENCE_SCOPE");
        if (scope != null && (scope.Length is < 1 or > 32 || !scope.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new UnauthorizedAccessException();
        var name = workflow ? "workflow-v1" : "experience-v2";
        if (scope != null) name += "-" + scope;
        var directory = new DirectoryInfo(Path.Combine(root, name));
        if (!directory.Exists && !create) return null;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException();
        if (!directory.Exists)
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(user);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            try { directory.Create(acl); }
            catch (IOException) when (Directory.Exists(directory.FullName)) { }
        }
        RejectReparsePoint(directory.FullName);
        var security = directory.GetAccessControl();
        if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected ||
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference)))
            throw new UnauthorizedAccessException();
        return directory.FullName;
    }

    internal static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
    }

    internal static FileStream? AcquireLock(string directory)
    {
        var path = Path.Combine(directory, "write.lock");
        var deadline = Environment.TickCount64 + 250;
        do
        {
            try
            {
                if (File.Exists(path)) RejectReparsePoint(path);
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { Thread.Sleep(10); }
        } while (Environment.TickCount64 < deadline);
        return null;
    }

    private static AppExperience? Load(string directory, string buildKey)
    {
        var path = Path.Combine(directory, buildKey + ".json");
        if (!File.Exists(path)) return null;
        RejectReparsePoint(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxRecordBytes) throw new InvalidDataException();
        using var reader = new StreamReader(stream);
        var info = Json.Deserialize<AppExperience>(reader.ReadToEnd());
        if (info?.IsValid(buildKey) != true) throw new InvalidDataException();
        return info;
    }

    private static void Save(string directory, AppExperience info)
    {
        var path = Path.Combine(directory, info.BuildKey + ".json");
        var staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(Json.Serialize(info)));
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
            {
                RejectReparsePoint(path);
                File.Replace(staged, path, null);
            }
            else File.Move(staged, path);
        }
        finally { File.Delete(staged); }
    }

    private static bool IsStorageError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.SecurityException or System.Text.Json.JsonException;
}
