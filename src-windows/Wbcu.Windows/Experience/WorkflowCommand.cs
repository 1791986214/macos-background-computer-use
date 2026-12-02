using System.Diagnostics;
using System.Text.Json;
using Wbcu.Contract;
using Wbcu.Windows.Cli;
using Wbcu.Windows.Discovery;
using Wbcu.Windows.Session;
using Wbcu.Windows.Verify;

namespace Wbcu.Windows.Experience;

/// <summary>Explicit parameterized UIA only. All transient input and UIA readouts stay in this process.</summary>
internal static class WorkflowCommand
{
    private sealed class Rejected(string code, int status) : Exception
    {
        public string Code { get; } = code;
        public int Status { get; } = status;
    }

    private sealed record Binding(WindowInfo Window, ExperienceStore.AppBuild Build, long ProcessStarted, string CreatedAt);

    public static int Run(Ctx ctx)
    {
        var args = ctx.Args;
        var action = args.Positional.FirstOrDefault();
        var progress = new WorkflowProgress();
        try
        {
            if (action == "identity")
            {
                RequireOptions(args, 1, "id");
                var session = RequireSessionId(args);
                var binding = RequireBinding(session);
                ctx.EmitObject(new { ok = true, action, appKey = binding.Build.AppKey, buildKey = binding.Build.BuildKey,
                    appVersion = binding.Build.Version });
                return ExitCodes.Ok;
            }

            if (action is not ("learn" or "replay")) throw new Rejected("invalid_workflow_arguments", ExitCodes.BadArgs);
            var learning = action == "learn";
            if (learning) RequireOptions(args, 2, "id", "app-key", "build-key", "version", "steps");
            else RequireOptions(args, 2, "id");
            var id = RequireSessionId(args);
            var name = args.Positional[1];
            if (!WorkflowTemplate.IsLabel(name) || IsDeviceName(name) || !Console.IsInputRedirected)
                throw new Rejected("invalid_workflow_arguments", ExitCodes.BadArgs);
            var template = learning ? Define(args) : null;
            string input;
            try
            {
                using var standardInput = Console.OpenStandardInput();
                input = WorkflowTemplate.ReadUtf8Bindings(standardInput);
            }
            catch (Exception error) when (error is System.Text.DecoderFallbackException or InvalidDataException)
            {
                throw new Rejected("workflow_input_encoding_or_size_invalid", ExitCodes.BadArgs);
            }
            var steps = template == null ? null : Resolve(template, input);

            var directory = ExperienceStore.PrivateDirectory(create: learning, workflow: true);
            if (directory == null) throw new Rejected("workflow_not_found", ExitCodes.TargetNotFound);
            using var writeLock = ExperienceStore.AcquireLock(directory);
            if (writeLock == null) throw new Rejected("workflow_store_busy", ExitCodes.Internal);

            var path = Path.Combine(directory, name + ".json");
            string? original = null;
            if (learning)
            {
                if (File.Exists(path) || Directory.Exists(path))
                    throw new Rejected("workflow_exists", ExitCodes.BadArgs);
            }
            else
            {
                if (!File.Exists(path)) throw new Rejected("workflow_not_found", ExitCodes.TargetNotFound);
                try
                {
                    original = ReadRecord(path);
                    template = WorkflowTemplate.LoadVerified(original);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException)
                {
                    throw new Rejected("workflow_record_invalid", ExitCodes.BadArgs);
                }
            }

            steps ??= Resolve(template!, input);
            var status = SessionStore.WithLock(id, () =>
            {
                var binding = RequireBinding(id);
                if (binding.Build.AppKey != template!.AppKey || binding.Build.BuildKey != template.BuildKey ||
                    binding.Build.Version != template.AppVersion)
                    throw new Rejected("workflow_build_mismatch", ExitCodes.TargetNotFound);

                void CheckBinding()
                {
                    var current = RequireBinding(id);
                    if (current.Window.Hwnd != binding.Window.Hwnd || current.Window.Pid != binding.Window.Pid ||
                        current.ProcessStarted != binding.ProcessStarted || current.Build != binding.Build ||
                        current.CreatedAt != binding.CreatedAt)
                        throw new Rejected("workflow_session_changed", ExitCodes.TargetNotFound);
                }

                progress.Run(template, steps, step => Execute(binding.Window, step), CheckBinding);
                Publish(path, template, original);
                ctx.EmitObject(new { ok = true, action, attemptedStep = progress.AttemptedStep,
                    verifiedSteps = progress.VerifiedSteps, stepMs = template.StepMs, verifiedRuns = template.VerifiedRuns });
                return ExitCodes.Ok;
            }, busy: -1);
            if (status < 0) throw new Rejected("workflow_session_busy", ExitCodes.TargetNotFound);
            return status;
        }
        catch (Rejected denied)
        {
            return Failure(ctx, action, progress, denied.Code, denied.Status);
        }
        catch (CliError native)
        {
            return Failure(ctx, action, progress, "workflow_uia_unavailable", native.ExitCode);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            return Failure(ctx, action, progress, "invalid_workflow_data", ExitCodes.BadArgs);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failure(ctx, action, progress, "workflow_store_unavailable", ExitCodes.Internal);
        }
        catch (Exception)
        {
            // The native exception may include a provider string. Never emit it for workflows.
            return Failure(ctx, action, progress, "workflow_internal_error", ExitCodes.Internal);
        }
    }

    private static WorkflowTemplate Define(Args args)
    {
        try
        {
            return WorkflowTemplate.Define(args.Require("app-key"), args.Require("build-key"),
                args.Require("version"), args.Require("steps"));
        }
        catch (InvalidDataException)
        {
            throw new Rejected("workflow_definition_invalid", ExitCodes.BadArgs);
        }
    }

    private static ResolvedWorkflowStep[] Resolve(WorkflowTemplate template, string input)
    {
        try { return template.Resolve(input); }
        catch (JsonException)
        {
            throw new Rejected("workflow_input_json_invalid", ExitCodes.BadArgs);
        }
        catch (InvalidDataException)
        {
            throw new Rejected("workflow_slots_invalid", ExitCodes.BadArgs);
        }
    }

    private static int Failure(Ctx ctx, string? action, WorkflowProgress progress, string error, int status)
    {
        ctx.EmitObject(new { ok = false, action = action is "identity" or "learn" or "replay" ? action : "workflow",
            error, attemptedStep = progress.AttemptedStep, verifiedSteps = progress.VerifiedSteps });
        return status;
    }

    private static void RequireOptions(Args args, int positionals, params string[] options)
    {
        if (args.Positional.Count != positionals || args.Opts.Count != options.Length ||
            options.Any(option => args.Str(option) is not { Length: > 0 }) ||
            args.Flags.Any(flag => flag is not ("json" or "pretty")))
            throw new Rejected("invalid_workflow_arguments", ExitCodes.BadArgs);
    }

    private static string RequireSessionId(Args args)
    {
        var id = args.Str("id");
        if (!Paths.IsSessionId(id)) throw new Rejected("invalid_workflow_session", ExitCodes.BadArgs);
        return id!;
    }

    private static bool IsDeviceName(string name) => name is "con" or "prn" or "aux" or "nul" ||
        name.Length == 4 && (name.StartsWith("com", StringComparison.Ordinal) ||
        name.StartsWith("lpt", StringComparison.Ordinal)) && char.IsAsciiDigit(name[3]);

    private static Binding RequireBinding(string id)
    {
        var record = SessionStore.Load(id);
        if (record is not { Platform: Platforms.Windows, Engine: Engines.WindowsUia } ||
            WindowEnumerator.Get(record.WindowHandle) is not { } window || window.Pid != record.Pid ||
            !string.Equals(window.Exe, record.Executable, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(window.Class, record.WindowClass, StringComparison.Ordinal) ||
            !string.Equals(window.PackageFamily, record.PackageFamily, StringComparison.OrdinalIgnoreCase) ||
            !DateTimeOffset.TryParse(record.CreatedAt, out var created) ||
            ExperienceStore.ProcessStart(window.Pid) is not { } start || start > created.UtcTicks)
            throw new Rejected("workflow_session_stale", ExitCodes.TargetNotFound);
        var build = ExperienceStore.GetBuild(window) ??
            throw new Rejected("workflow_build_unavailable", ExitCodes.NotSupported);
        return new Binding(window, build, start, record.CreatedAt);
    }

    private static double Execute(WindowInfo window, ResolvedWorkflowStep step)
    {
        var clock = Stopwatch.StartNew();
        var target = new Selector { Kind = SelectorKind.AutomationId, Value = step.Target };
        var state = new Selector { Kind = SelectorKind.AutomationId, Value = step.State };
        var expected = new StateExpectation { Value = step.After, Match = TextNormalize.Modes.Strict, MaxWaitMs = 600 };
        var before = StateProbe.Take(window.Hwnd, state);
        if (!before.Read.Found || before.Read.StateValue != step.Before)
            throw new Rejected("workflow_precondition_mismatch", ExitCodes.VerifyFailed);

        var candidate = ExperienceStore.Prepare(window, before.Snapshot, target, state, expected, step.Before);
        if (candidate == null)
            throw new Rejected("workflow_target_or_state_ambiguous", ExitCodes.VerifyFailed);

        var action = ExperienceStore.TryDispatch(candidate, window, step.Before);
        if (!action.Attempted)
            throw new Rejected("workflow_guard_rejected", ExitCodes.VerifyFailed);
        if (!action.Delivered)
            throw new Rejected("workflow_dispatch_unconfirmed", ExitCodes.NotDelivered);

        var deadline = Environment.TickCount64 + expected.MaxWaitMs;
        do
        {
            var after = StateProbe.Take(window.Hwnd, state);
            if (WorkflowTemplate.IsExactTransition(before.Read, after.Read, step) &&
                ExperienceStore.ConfirmWorkflowState(candidate, window, step.After))
                return clock.Elapsed.TotalMilliseconds;
            Thread.Sleep(25);
        } while (Environment.TickCount64 < deadline);
        throw new Rejected("workflow_postcondition_mismatch", ExitCodes.VerifyFailed);
    }

    private static string ReadRecord(string path)
    {
        ExperienceStore.RejectReparsePoint(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > WorkflowTemplate.MaxInput) throw new InvalidDataException();
        using var reader = new StreamReader(stream);
        return ReadLimited(reader);
    }

    private static string ReadLimited(TextReader reader)
    {
        var data = new char[WorkflowTemplate.MaxInput + 1];
        var length = reader.ReadBlock(data, 0, data.Length);
        if (length > WorkflowTemplate.MaxInput) throw new InvalidDataException();
        return new string(data, 0, length);
    }

    private static void Publish(string path, WorkflowTemplate template, string? original)
    {
        var staging = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N") + ".tmp");
        var ownsStaging = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStaging = true;
                JsonSerializer.Serialize(stream, template, Json.Options);
                stream.Flush(flushToDisk: true);
            }
            if (original == null) File.Move(staging, path, overwrite: false);
            else
            {
                if (ReadRecord(path) != original)
                    throw new Rejected("workflow_file_changed", ExitCodes.Internal);
                File.Replace(staging, path, null);
            }
        }
        finally { if (ownsStaging) File.Delete(staging); }
    }
}
