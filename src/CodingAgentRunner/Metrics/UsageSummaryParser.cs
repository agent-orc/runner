namespace CodingAgentRunner.Metrics;

/// <summary>Typed per-turn token counts parsed from an adapter's free-form usage summary.</summary>
/// <param name="Input">Fresh (non-cached) input tokens.</param>
/// <param name="Output">Generated output tokens.</param>
/// <param name="Cached">Cached input tokens (<c>cache_read</c> from Claude and Antigravity, <c>cached</c> from Codex).</param>
/// <param name="Reasoning">Extended-reasoning output tokens (Codex and Antigravity), 0 when not reported.</param>
public readonly record struct UsageTokens(long Input, long Output, long Cached, long Reasoning)
{
    /// <summary>
    /// Input tokens written to the prompt cache (<c>cache_write</c>: Claude's
    /// <c>cache_creation_input_tokens</c>, Codex's <c>cache_write_input_tokens</c>), 0 when
    /// not reported. Kept apart from <see cref="Input"/> and <see cref="Cached"/>, which keep
    /// their meaning; providers bill cache writes at their own rate.
    /// </summary>
    public long CacheWrite { get; init; }
}

/// <summary>
/// Parses the one-line, free-form usage summary each adapter emits on
/// <see cref="Events.CliRunEvent.TurnCompleted"/> into typed token counts. Tolerant of
/// the per-CLI vocabulary differences. Claude and Antigravity report <c>cache_read=</c>
/// and Codex reports <c>cached=</c>. Both fold to <see cref="UsageTokens.Cached"/>.
/// <c>cache_write=</c> (Claude and Codex) goes to <see cref="UsageTokens.CacheWrite"/>.
/// Unknown keys are ignored.
/// </summary>
public static class UsageSummaryParser
{
    /// <summary>Parse a usage summary; returns all-zero for null/empty/garbage input.</summary>
    public static UsageTokens Parse(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return default;

        long input = 0, output = 0, cached = 0, reasoning = 0, cacheWrite = 0;
        foreach (var token in summary.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) continue;
            if (!long.TryParse(token.AsSpan(eq + 1), out var n)) continue;
            switch (token[..eq])
            {
                case "input": input = n; break;
                case "output": output = n; break;
                case "cache_read":
                case "cached": cached = n; break;
                case "reasoning": reasoning = n; break;
                case "cache_write": cacheWrite = n; break;
            }
        }
        return new UsageTokens(input, output, cached, reasoning) { CacheWrite = cacheWrite };
    }
}
