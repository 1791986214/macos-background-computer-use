using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Wbcu.Contract;

/// <summary>Persisted Windows Level 1 memory. UIA names, identifiers and values stay in memory.</summary>
public sealed class AppExperience
{
    public const int CurrentSchema = 2;
    public int Schema { get; set; }
    public string AppKey { get; set; } = "";
    public string BuildKey { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public int Successes { get; set; }
    public List<ElementMemory> Elements { get; set; } = new();

    // Compatibility for the existing experience list/show formatter.
    [JsonIgnore] public string AppName => AppKey;
    [JsonIgnore] public string Executable => "";
    [JsonIgnore] public int Uses => Successes;
    [JsonIgnore] public int Failures => 0;
    [JsonIgnore] public IReadOnlyList<ElementMemory> Workflows => Elements;

    public static string KeyOf(string executable, string packageFamily, string windowClass) =>
        HashKey(string.IsNullOrEmpty(packageFamily) ? "exe" : "package",
                string.IsNullOrEmpty(packageFamily) ? executable.ToUpperInvariant() : packageFamily.ToUpperInvariant(),
                windowClass.ToUpperInvariant());

    public static string HashKey(params string[] parts)
    {
        // Prefix component lengths so distinct identifiers cannot form the same input.
        var input = string.Concat(parts.Select(part => $"{part.Length}:{part}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public static bool IsKey(string? value) =>
        value is { Length: 64 } && value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    public bool IsValid(string buildKey) =>
        Schema == CurrentSchema && IsKey(AppKey) && IsKey(BuildKey) && BuildKey == buildKey
        && Version.TryParse(AppVersion, out var version) && version.ToString() == AppVersion
        && Successes > 0 && Elements is { Count: > 0 and <= 256 } && Elements.All(element => element?.IsValid() == true);

    public void AddVerified(ElementMemory structure, double milliseconds)
    {
        if (!structure.HasValidStructure() || !double.IsFinite(milliseconds) || milliseconds < 0)
            throw new ArgumentException("Invalid experience evidence.");
        var existing = Elements.Find(element => element.SameStructure(structure));
        if (existing == null)
        {
            if (Elements.Count >= 256) return;
            existing = new ElementMemory { Path = structure.Path.ToArray(), Roles = structure.Roles.ToArray() };
            Elements.Add(existing);
        }

        if (Successes < int.MaxValue) Successes++;
        if (existing.Successes < int.MaxValue) existing.Successes++;
        existing.LastVerifiedMs = Math.Round(milliseconds, 2);
    }

    public static bool IsVerifiedTransition(VerifyReport report, StateExpectation expected, bool delivered)
    {
        if (!delivered || report.Result != VerifyCategory.Success ||
            report.VerificationMethod != "uia_state_matches_expected" ||
            report.ClickConsumed != Consumed.Proven ||
            report.Precondition is not { Found: true } before || report.ActualState is not { Found: true } after ||
            before.Path.Length == 0 || !before.Path.SequenceEqual(after.Path) || before.Role != after.Role ||
            before.Identifier.Length == 0 || before.Identifier != after.Identifier ||
            !HasExactExpectation(expected))
            return false;

        return !TextNormalize.Matches(before.StateValue, expected.Value!, expected.Match)
            && TextNormalize.Matches(after.StateValue, expected.Value!, expected.Match);
    }

    public static bool HasExactExpectation(StateExpectation expected) =>
        !string.IsNullOrWhiteSpace(expected.Value) &&
        expected.Match is TextNormalize.Modes.Equals_ or TextNormalize.Modes.Strict;
}

public sealed class ElementMemory
{
    public int[] Path { get; set; } = Array.Empty<int>();
    // The UI Automation control-type range is standard; provider strings never enter the schema.
    public int[] Roles { get; set; } = Array.Empty<int>();
    public int Successes { get; set; }
    public double LastVerifiedMs { get; set; }

    public bool HasValidStructure() =>
        Path is { Length: > 0 and <= 16 } && Roles != null && Roles.Length == Path.Length + 1
        && Path.All(index => index is >= 0 and < 2000) && Roles.All(role => role is >= 50000 and <= 50040);

    public bool IsValid() => HasValidStructure() && Successes > 0 && double.IsFinite(LastVerifiedMs) && LastVerifiedMs >= 0;

    public bool SameStructure(ElementMemory other) =>
        Path.SequenceEqual(other.Path) && Roles.SequenceEqual(other.Roles);
}

/// <summary>百分位工具（性能指标统一口径：P50/P95，样本不足时如实返回 0）。</summary>
public static class Percentile
{
    public static double P50(IEnumerable<double> values) => At(values, 0.50);
    public static double P95(IEnumerable<double> values) => At(values, 0.95);

    public static double At(IEnumerable<double> values, double q)
    {
        var arr = values.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
        if (arr.Length == 0) return 0;
        if (arr.Length == 1) return arr[0];
        var pos = q * (arr.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        if (lo == hi) return arr[lo];
        var frac = pos - lo;
        return arr[lo] * (1 - frac) + arr[hi] * frac;
    }
}
