using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wbcu.Contract;

/// <summary>A Windows workflow persists only its build, slot names and verification timings.</summary>
public sealed class WorkflowTemplate
{
    public const int CurrentSchema = 1;
    public const int MaxInput = 65536;
    public const string Operation = "UIA";
    public const string Verification = "same_element_exact_transition";

    public int Schema { get; init; }
    public string AppKey { get; init; } = "";
    public string BuildKey { get; init; } = "";
    public string AppVersion { get; init; } = "";
    public WorkflowStep[] Steps { get; init; } = [];
    public int VerifiedRuns { get; set; }
    public double[] StepMs { get; set; } = [];

    public static bool IsLabel(string? value) =>
        value is { Length: > 0 and <= 32 } && char.IsAsciiLetterLower(value[0]) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');

    public static WorkflowTemplate Define(string app, string build, string version, string steps)
    {
        var definitions = steps.Split(';');
        if (definitions.Length is < 1 or > 20) throw new InvalidDataException();
        var template = new WorkflowTemplate
        {
            Schema = CurrentSchema, AppKey = app, BuildKey = build, AppVersion = version,
            Steps = definitions.Select(spec =>
            {
                var slots = spec.Split(',');
                if (slots.Length != 4) throw new InvalidDataException();
                return new WorkflowStep(Operation, Verification, slots[0], slots[1], slots[2], slots[3]);
            }).ToArray(),
        };
        if (!template.IsValidDefinition()) throw new InvalidDataException();
        return template;
    }

    public bool IsValidDefinition() =>
        Schema == CurrentSchema && AppExperience.IsKey(AppKey) && AppExperience.IsKey(BuildKey) &&
        Version.TryParse(AppVersion, out var version) && version.ToString() == AppVersion &&
        Steps is { Length: > 0 and <= 20 } && Steps.All(step => step?.IsValid() == true);

    public bool IsVerified() => IsValidDefinition() && VerifiedRuns > 0 && StepMs != null &&
        StepMs.Length == Steps.Length && StepMs.All(ms => double.IsFinite(ms) && ms is >= 0 and <= 1e9);

    private static readonly JsonSerializerOptions StoredFormat = new(Json.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6,
    };

    public static WorkflowTemplate LoadVerified(string input)
    {
        if (input.Length > MaxInput) throw new InvalidDataException();
        using var data = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6 });
        if (HasDuplicateFields(data.RootElement)) throw new InvalidDataException();
        var result = data.RootElement.Deserialize<WorkflowTemplate>(StoredFormat);
        if (result?.IsVerified() != true) throw new InvalidDataException();
        return result;
    }

    private static bool HasDuplicateFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(HasDuplicateFields);
        if (value.ValueKind != JsonValueKind.Object) return false;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.EnumerateObject().Any(field => !known.Add(field.Name) || HasDuplicateFields(field.Value));
    }

    public static string ReadUtf8Bindings(Stream stream)
    {
        var bytes = new byte[MaxInput + 1];
        var length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length > MaxInput) throw new InvalidDataException();
        var offset = bytes.AsSpan(0, length).StartsWith("\uFEFF"u8) ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(bytes, offset, length - offset);
    }

    public ResolvedWorkflowStep[] Resolve(string input)
    {
        if (input.Length > MaxInput) throw new InvalidDataException();
        using var payload = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 2 });
        if (payload.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var required = Steps.SelectMany(step => step.SlotNames()).ToHashSet(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in payload.RootElement.EnumerateObject())
        {
            if (!required.Contains(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
                field.Value.GetString() is not { Length: > 0 and <= 1024 } value ||
                string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || !values.TryAdd(field.Name, value))
                throw new InvalidDataException();
        }
        if (values.Count != required.Count) throw new InvalidDataException();
        return Steps.Select(step =>
        {
            var resolved = new ResolvedWorkflowStep(values[step.Target], values[step.State], values[step.Before], values[step.After]);
            if (resolved.Target.Length > 512 || resolved.State.Length > 512 || resolved.Before == resolved.After)
                throw new InvalidDataException();
            return resolved;
        }).ToArray();
    }

    public static bool IsExactTransition(ElementReadout before, ElementReadout after, ResolvedWorkflowStep step) =>
        before.Found && after.Found && before.Path.Length > 0 && before.Path.SequenceEqual(after.Path) &&
        before.Role == after.Role && before.Identifier == step.State && after.Identifier == step.State &&
        before.StateValue == step.Before && after.StateValue == step.After && step.Before != step.After;

    public void Complete(IReadOnlyList<double> elapsedMs)
    {
        if (elapsedMs.Count != Steps.Length || !elapsedMs.All(ms => double.IsFinite(ms) && ms is >= 0 and <= 1e9))
            throw new InvalidDataException();
        StepMs = elapsedMs.Select(ms => Math.Round(ms, 3)).ToArray();
        if (VerifiedRuns < int.MaxValue) VerifiedRuns++;
    }
}

public sealed record WorkflowStep(string Operation, string Verification, string Target, string State, string Before, string After)
{
    internal IEnumerable<string> SlotNames() => [Target, State, Before, After];

    internal bool IsValid() => Operation == WorkflowTemplate.Operation && Verification == WorkflowTemplate.Verification &&
        SlotNames().All(WorkflowTemplate.IsLabel) && Before != After;
}

public sealed class ResolvedWorkflowStep(string target, string state, string before, string after)
{
    public string Target { get; } = target;
    public string State { get; } = state;
    public string Before { get; } = before;
    public string After { get; } = after;
}

/// <summary>Tracks the confirmed prefix. A failed step exits without updating the template.</summary>
public sealed class WorkflowProgress
{
    public int AttemptedStep { get; private set; }
    public int VerifiedSteps => _timings.Count;
    private readonly List<double> _timings = new();

    public void Run(WorkflowTemplate template, IReadOnlyList<ResolvedWorkflowStep> steps,
                    Func<ResolvedWorkflowStep, double> execute, Action verifyBinding)
    {
        if (AttemptedStep != 0 || steps.Count != template.Steps.Length) throw new InvalidDataException();
        foreach (var step in steps)
        {
            AttemptedStep++;
            verifyBinding();
            _timings.Add(execute(step));
        }
        verifyBinding();
        template.Complete(_timings);
    }
}
