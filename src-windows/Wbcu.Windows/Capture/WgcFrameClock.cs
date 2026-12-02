using System.Globalization;

namespace Wbcu.Windows.Capture;

internal enum WgcClockBasis
{
    Unestablished,
    QpcTimeSpan,
    NativeQpcTicks,
}

/// <summary>Compare a frame's compositor stamp with a contemporaneous native QPC sample.</summary>
internal readonly record struct WgcClockReading(long CompositorRaw, long QpcRaw, long QpcFrequency)
{
    internal Int128 TimeSpanDelta => (Int128)QpcRaw * TimeSpan.TicksPerSecond / QpcFrequency - CompositorRaw;
    internal Int128 NativeDelta
    {
        get
        {
            var scaled = ((Int128)QpcRaw - CompositorRaw) * TimeSpan.TicksPerSecond;
            // Round negative fractional ticks down so even a sub-100 ns
            // future stamp is still in the future after conversion.
            return scaled < 0 ? (scaled - QpcFrequency + 1) / QpcFrequency : scaled / QpcFrequency;
        }
    }

    internal bool TryAge(WgcClockBasis basis, int maxAgeMs, out long age100ns) =>
        TryDelta(basis, maxAgeMs, maxLeadMs: 0, out age100ns);

    internal bool TryDelta(WgcClockBasis basis, int maxAgeMs, int maxLeadMs, out long delta100ns)
    {
        delta100ns = 0;
        if (CompositorRaw <= 0 || QpcRaw <= 0 || QpcFrequency <= 0 || basis == WgcClockBasis.Unestablished)
            return false;

        var delta = basis == WgcClockBasis.QpcTimeSpan ? TimeSpanDelta : NativeDelta;
        if (delta < -(Int128)maxLeadMs * TimeSpan.TicksPerMillisecond
            || delta > (Int128)maxAgeMs * TimeSpan.TicksPerMillisecond)
            return false;
        delta100ns = (long)delta;
        return true;
    }

    internal string Diagnostic => QpcFrequency > 0 ? FormattableString.Invariant(
        $"compositorRaw={CompositorRaw}, qpcRaw={QpcRaw}, qpcFrequency={QpcFrequency}, timeSpanDelta100ns={TimeSpanDelta}, nativeDelta100ns={NativeDelta}")
        : FormattableString.Invariant(
        $"compositorRaw={CompositorRaw}, qpcRaw={QpcRaw}, qpcFrequency={QpcFrequency}, delta100ns=unavailable");

    internal Dictionary<string, object> ToEvidence(WgcClockBasis basis, long age100ns) => new()
    {
        ["basis"] = basis == WgcClockBasis.QpcTimeSpan ? "qpc_timespan_100ns" : "native_qpc_ticks",
        // Keep 64-bit counters and signed differences exact through JSON/JS.
        ["compositorRaw"] = CompositorRaw.ToString(CultureInfo.InvariantCulture),
        ["qpcRaw"] = QpcRaw.ToString(CultureInfo.InvariantCulture),
        ["qpcFrequency"] = QpcFrequency,
        ["timeSpanDelta100ns"] = TimeSpanDelta.ToString(CultureInfo.InvariantCulture),
        ["nativeDelta100ns"] = NativeDelta.ToString(CultureInfo.InvariantCulture),
        ["age100ns"] = age100ns,
    };
}

/// <summary>Establish a timestamp basis once per live stream, with no offset inferred from arrival.</summary>
internal sealed class WgcFrameClock
{
    internal const int DefaultMaxAgeMs = 800;
    internal const int MaxLeadMs = 100;
    private const long MaxAdmissionJitter = 50 * TimeSpan.TicksPerMillisecond;
    private WgcClockReading? _nativeCandidate;
    private long _nativeCandidateAge;
    internal WgcClockBasis Basis { get; private set; }

    internal bool Observe(WgcClockReading reading, out string reason)
    {
        reason = "none";
        if (reading.CompositorRaw <= 0 || reading.QpcRaw <= 0 || reading.QpcFrequency <= 0)
        {
            reason = "invalid_compositor_timestamp";
            return false;
        }
        if (Basis != WgcClockBasis.Unestablished)
        {
            if (reading.TryDelta(Basis, DefaultMaxAgeMs, MaxLeadMs, out _)) return true;
            reason = "compositor_timestamp_outside_age_window";
            return false;
        }

        var timeSpanMatches = reading.TryDelta(WgcClockBasis.QpcTimeSpan, DefaultMaxAgeMs, MaxLeadMs, out _);
        var nativeMatches = reading.TryDelta(WgcClockBasis.NativeQpcTicks, DefaultMaxAgeMs, MaxLeadMs, out var nativeAge);
        if (timeSpanMatches && (!nativeMatches || reading.QpcFrequency == TimeSpan.TicksPerSecond))
        {
            Basis = WgcClockBasis.QpcTimeSpan;
            return true;
        }
        if (timeSpanMatches || !nativeMatches)
        {
            _nativeCandidate = null;
            reason = timeSpanMatches ? "compositor_timestamp_basis_ambiguous" : "compositor_timestamp_outside_age_window";
            return false;
        }

        // For reports containing native QPC counts in the projected TimeSpan,
        // require two advancing samples that independently compare fresh to
        // native QPC before using that encoding. Never derive an epoch offset.
        if (_nativeCandidate is { } previous && previous.QpcFrequency == reading.QpcFrequency
            && reading.CompositorRaw > previous.CompositorRaw && reading.QpcRaw > previous.QpcRaw
            && Math.Abs(nativeAge - _nativeCandidateAge) <= MaxAdmissionJitter)
        {
            Basis = WgcClockBasis.NativeQpcTicks;
            return true;
        }
        _nativeCandidate = reading;
        _nativeCandidateAge = nativeAge;
        reason = "confirming_native_qpc_basis";
        return false;
    }

    // Keep the compositor stamp fixed across every resample. This is called
    // after pixels have been copied from that exact source frame.
    internal static bool WaitUntilDue(WgcClockReading first, WgcClockBasis basis,
        Func<long, WgcClockReading> readClock, Action<int> sleep, out WgcClockReading latest)
    {
        latest = first;
        var remainingMs = MaxLeadMs;
        while (latest.TryDelta(basis, DefaultMaxAgeMs, MaxLeadMs, out var delta100ns))
        {
            if (delta100ns >= 0) return true;
            var waitMs = (int)((-delta100ns + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
            if (waitMs > remainingMs) return false;

            sleep(waitMs);
            remainingMs -= waitMs;
            var next = readClock(first.CompositorRaw);
            if (next.CompositorRaw != first.CompositorRaw || next.QpcFrequency != first.QpcFrequency
                || next.QpcRaw < latest.QpcRaw)
                return false;
            latest = next;
        }
        return false;
    }
}
