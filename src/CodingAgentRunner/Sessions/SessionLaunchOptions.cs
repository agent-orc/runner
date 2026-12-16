using CodingAgentRunner.Execution;

namespace CodingAgentRunner.Sessions;

internal static class SessionLaunchOptions
{
    public static CliCleanContextLease? ResolveCleanContextLease(
        CliCleanContextLease? retained, CliCleanContextLease? requested)
    {
        if (retained is not null && requested is not null && !ReferenceEquals(retained, requested))
            throw new InvalidOperationException("The clean-context lease is fixed for the session.");
        return retained ?? requested;
    }

    public static CliTurnInput Snapshot(CliTurnInput input) => input with
    {
        Prompt = "",
        Attachments = null,
        AdditionalWorkingDirectories = input.AdditionalWorkingDirectories?.ToArray(),
        ExtraEnvironment = input.ExtraEnvironment?.ToDictionary(),
        Tuning = input.Tuning?.ToDictionary(),
        LaunchExtensions = input.LaunchExtensions?.ToArray(),
    };

    public static bool Equal(CliTurnInput left, CliTurnInput right) =>
        (left with { AdditionalWorkingDirectories = null, ExtraEnvironment = null, Tuning = null, LaunchExtensions = null })
            == (right with { AdditionalWorkingDirectories = null, ExtraEnvironment = null, Tuning = null, LaunchExtensions = null })
        && (left.AdditionalWorkingDirectories ?? []).SequenceEqual(right.AdditionalWorkingDirectories ?? [])
        && (left.LaunchExtensions ?? []).SequenceEqual(right.LaunchExtensions ?? [])
        && SameDictionary(left.ExtraEnvironment, right.ExtraEnvironment)
        && SameDictionary(left.Tuning, right.Tuning);

    private static bool SameDictionary(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0)
        && (left is null || left.All(pair => right is not null && right.TryGetValue(pair.Key, out var value) && value == pair.Value));
}
