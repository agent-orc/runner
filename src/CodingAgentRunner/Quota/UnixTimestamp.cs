namespace CodingAgentRunner.Quota;

/// <summary>
/// Normalizes a provider's unix reset timestamp to whole seconds. CLIs have reported
/// reset times in seconds, in milliseconds and as fractional seconds. A value above
/// <see cref="MillisecondThreshold"/> is read as milliseconds: in seconds it would lie
/// after the year 5000, in milliseconds it lies after 1973.
/// </summary>
internal static class UnixTimestamp
{
    /// <summary>Values above this are milliseconds (10^11 s ≈ year 5138; 10^11 ms ≈ 1973).</summary>
    internal const double MillisecondThreshold = 1e11;

    private static readonly long MaxSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>
    /// Whole unix seconds for <paramref name="value"/> in seconds or milliseconds, or 0
    /// when the value is not positive, not finite or outside the range
    /// <see cref="DateTimeOffset"/> can represent. Never throws.
    /// </summary>
    internal static long ToSeconds(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return 0;
        var seconds = value > MillisecondThreshold ? value / 1000d : value;
        seconds = Math.Floor(seconds);
        return seconds > 0 && seconds <= MaxSeconds ? (long)seconds : 0;
    }

    /// <summary>The UTC moment of <paramref name="value"/> (seconds or milliseconds), or null when it is unusable.</summary>
    internal static DateTime? ToUtc(long value)
        => ToSeconds(value) is var s and > 0 ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
}
