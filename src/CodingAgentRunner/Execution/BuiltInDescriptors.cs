using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution.Hardening;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Execution;

/// <summary>
/// The built-in <see cref="CliDescriptor"/>s — one per supported CLI — plus the
/// default catalog that registers them. Each descriptor is pure data + delegates,
/// lifted from what used to be a per-CLI driver subclass; the engine USES them and
/// nothing subclasses anything. A new built-in CLI is one more entry here.
/// </summary>
internal static class BuiltInDescriptors
{
    private static readonly Regex Uuid = new(
        @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.Compiled);

    /// <summary>A fresh catalog with every built-in descriptor registered.</summary>
    public static CliCatalog DefaultCatalog() => new CliCatalog()
        .Register(Claude).Register(Codex).Register(Gemini).Register(Antigravity).Register(Agy);

    /// <summary>Resolve a built-in descriptor by CLI type (used by the runner + tests).</summary>
    public static CliDescriptor Get(string cliType) => DefaultCatalog().Get(cliType);

    // ── Claude ──────────────────────────────────────────────────────────

    /// <summary>Claude Code: <c>claude -p &lt;prompt&gt; --output-format stream-json --verbose</c>, CLAUDE_CONFIG_DIR clean home, npm-shim heal.</summary>
    public static readonly CliDescriptor Claude = new()
    {
        CliType = CliTypes.Claude,
        GetCliPath = o => o.ClaudePath ?? "claude",
        CleanContext = new CleanContextSpec(
            "CLAUDE_CONFIG_DIR",
            ".claude",
            LinkedSeedFiles: [".credentials.json"],
            CopiedSeedFiles: ["settings.json"]),
        Subagents = SubagentRenderers.Claude,
        Capabilities = m => Capabilities(CliTypes.Claude, m, supportsCleanContext: true, supportsResume: true),
        CanResumeSessionId = static _ => true,
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Parse = (line, runId, stream) => stream == CliStreamKind.Stdout ? ClaudeEventAdapter.Map(line, runId) : Array.Empty<CliRunEvent>(),
        EnsureHealthy = HealClaudeAsync,
        BuildLaunch = ClaudeLaunch,
    };

    private static LaunchSpec ClaudeLaunch(CliLaunchContext ctx) => BuildClaudeLaunch(ctx, interactive: false);

    internal static LaunchSpec BuildClaudeLaunch(CliLaunchContext ctx, bool interactive)
    {
        var r = ctx.Request;
        var argv = new List<string> { "-p" };
        if (interactive) { argv.Add("--input-format"); argv.Add("stream-json"); }
        if (!string.IsNullOrWhiteSpace(r.ResumeSessionId)) { argv.Add(interactive ? "--resume" : "-r"); argv.Add(r.ResumeSessionId!); }
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedModel)) { argv.Add("--model"); argv.Add(ctx.ResolvedModel!); }
        foreach (var flag in CliReasoningFlags.For(CliTypes.Claude, ctx.ResolvedModel, ctx.ResolvedThinkingLevel)) argv.Add(flag);
        argv.Add("--output-format"); argv.Add("stream-json"); argv.Add("--verbose");
        foreach (var flag in CliPermissionFlags.For(CliTypes.Claude, r.PermissionMode)) argv.Add(flag);
        foreach (var extension in ctx.LaunchExtensions)
        {
            // Validation happens before the descriptor is invoked. Keep this before
            // the prompt so the runner, not the host, owns positional prompt order.
            argv.Add("--append-system-prompt-file");
            argv.Add(extension.Value);
        }
        var stdinPayload = !interactive && ctx.ClaudePromptTransport == ClaudePromptTransport.Stdin && !string.IsNullOrEmpty(r.Prompt)
            ? r.Prompt
            : null;
        if (!interactive && !string.IsNullOrEmpty(r.Prompt) && stdinPayload is null)
            argv.Add(r.Prompt);   // Argv is the default: preserve the prompt as the LAST positional argument.
        return new LaunchSpec
        {
            Executable = ResolveClaudeBinary(ctx.CliPath, ctx.Logger),
            Argv = argv,
            WorkingDirectory = r.WorkingDirectory,
            StdinPayload = stdinPayload,
            NormalizedModel = ctx.ResolvedModel,
        };
    }

    private static async Task<PreSpawnHealthResult> HealClaudeAsync(PreSpawnHealthContext ctx, CancellationToken ct)
    {
        var probe = ctx.Probe();
        if (probe.Available) return PreSpawnHealthResult.Healthy();
        ctx.Logger.LogWarning("claude --version failed pre-spawn at '{Path}'; running the npm-shim healer", probe.Path);
        var outcome = await NpmShimHealer.TryHealClaudeAsync(ctx.Logger, ct).ConfigureAwait(false);
        if (outcome.Actions.Count > 0)
            ctx.Logger.LogInformation("npm-shim healer actions for claude: {Actions}", string.Join("; ", outcome.Actions));
        if (!outcome.Available)
            return PreSpawnHealthResult.Failed(
                outcome.Error ?? "npm-shim healer reported claude unavailable after repair", outcome.Actions);
        var verify = ctx.Probe();
        return verify.Available
            ? PreSpawnHealthResult.Repaired(outcome.Actions)
            : PreSpawnHealthResult.Failed($"claude --version still failing after heal at '{verify.Path}'", outcome.Actions);
    }

    // ── Codex ───────────────────────────────────────────────────────────

    /// <summary>Codex: <c>codex exec --experimental-json</c>, prompt via stdin (<c>-</c>), CODEX_HOME clean home, UUID resume.</summary>
    public static readonly CliDescriptor Codex = new()
    {
        CliType = CliTypes.Codex,
        GetCliPath = o => o.CodexPath ?? "codex",
        CleanContext = new CleanContextSpec(
            "CODEX_HOME",
            ".codex",
            LinkedSeedFiles: ["auth.json"],
            CopiedSeedFiles: ["config.toml"]),
        Subagents = SubagentRenderers.Codex,
        Capabilities = m => Capabilities(CliTypes.Codex, m, supportsCleanContext: true, supportsResume: true),
        CanResumeSessionId = static s => !string.IsNullOrWhiteSpace(s) && Uuid.IsMatch(s),
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Parse = (line, runId, stream) => stream is CliStreamKind.Stdout or CliStreamKind.Stderr ? CodexEventAdapter.Map(line, runId, stream) : Array.Empty<CliRunEvent>(),
        BuildLaunch = CodexLaunch,
    };

    private static LaunchSpec CodexLaunch(CliLaunchContext ctx)
    {
        var r = ctx.Request;
        // ALL exec-level options must precede `resume`: --sandbox is not a global flag.
        var argv = new List<string> { "exec", "--experimental-json" };
        foreach (var flag in CliPermissionFlags.For(CliTypes.Codex, r.PermissionMode)) argv.Add(flag);
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedModel)) { argv.Add("-m"); argv.Add(ctx.ResolvedModel!); }
        AddCodexConfiguration(argv, ctx);
        foreach (var attachment in ctx.Attachments.Where(IsImage))
        {
            argv.Add("--image");
            argv.Add(attachment.AbsolutePath);
        }
        if (!string.IsNullOrWhiteSpace(r.ResumeSessionId) && Uuid.IsMatch(r.ResumeSessionId!))
        {
            argv.Add("resume"); argv.Add(r.ResumeSessionId!);
        }
        if (!string.IsNullOrEmpty(r.Prompt)) argv.Add("-");   // `-` reads the prompt from stdin
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = r.WorkingDirectory,
            StdinPayload = string.IsNullOrEmpty(r.Prompt) ? null : r.Prompt,
            NormalizedModel = ctx.ResolvedModel,
        };
    }

    internal static LaunchSpec BuildCodexAppServerLaunch(CliLaunchContext ctx)
    {
        var argv = new List<string> { "app-server" };
        if (CliPermissionFlags.CodexSandbox(ctx.Request.PermissionMode) is { } sandbox)
        {
            argv.AddRange(["-c", $"sandbox_mode=\"{sandbox}\"", "-c", "approval_policy=\"never\""]);
        }
        if (ctx.ResolvedModel is { } model)
            argv.AddRange(["-c", $"model={System.Text.Json.JsonSerializer.Serialize(model)}"]);
        AddCodexConfiguration(argv, ctx);
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = ctx.Request.WorkingDirectory,
            NormalizedModel = ctx.ResolvedModel,
        };
    }

    private static void AddCodexConfiguration(List<string> argv, CliLaunchContext ctx)
    {
        argv.AddRange(CliReasoningFlags.For(CliTypes.Codex, ctx.ResolvedModel, ctx.ResolvedThinkingLevel));
        if (ctx.Request.Tuning is { } tuning)
            foreach (var (key, value) in tuning)
                argv.AddRange(["-c", $"{key}={value}"]);
    }

    // ── Gemini (deprecated, shared-only) ────────────────────────────────

#pragma warning disable CS0618 // The deprecated Gemini driver stays registered until its pre-1.0 removal.
    /// <summary>Gemini: <c>gemini -o stream-json</c>, always <c>--skip-trust</c>; shared-only, no resume. <b>Deprecated</b>.</summary>
    public static readonly CliDescriptor Gemini = new()
    {
        CliType = CliTypes.Gemini,
        GetCliPath = o => o.GeminiPath ?? "gemini",
        Capabilities = m => Capabilities(CliTypes.Gemini, m, supportsCleanContext: false, supportsResume: false),
        CanResumeSessionId = static _ => true,
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Parse = (line, runId, stream) => stream == CliStreamKind.Stdout ? GeminiEventAdapter.Map(line, runId) : Array.Empty<CliRunEvent>(),
        BuildLaunch = GeminiLaunch,
    };

    private static LaunchSpec GeminiLaunch(CliLaunchContext ctx)
    {
        var r = ctx.Request;
        var argv = new List<string> { "-o", "stream-json" };
        foreach (var flag in CliPermissionFlags.For(CliTypes.Gemini, r.PermissionMode)) argv.Add(flag);
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedModel)) { argv.Add("-m"); argv.Add(ctx.ResolvedModel!); }
        if (!string.IsNullOrEmpty(r.Prompt)) { argv.Add("-p"); argv.Add(r.Prompt); }
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = r.WorkingDirectory,
            NormalizedModel = ctx.ResolvedModel,
        };
    }
#pragma warning restore CS0618

    // ── Antigravity (agy) ───────────────────────────────────────────────

    /// <summary>Antigravity: <c>agy --input-format stream-json --output-format stream-json</c>.</summary>
    public static readonly CliDescriptor Antigravity = new()
    {
        CliType = CliTypes.Antigravity,
        GetCliPath = o => o.AntigravityPath ?? DefaultAntigravityPath(),
        Capabilities = m => Capabilities(CliTypes.Antigravity, m, supportsCleanContext: false, supportsResume: true),
        CanResumeSessionId = static s => !string.IsNullOrWhiteSpace(s) && Uuid.IsMatch(s),
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Parse = (line, runId, stream) => AntigravityEventAdapter.Map(line, runId, stream),
        BuildLaunch = AntigravityLaunch,
    };

    private static LaunchSpec AntigravityLaunch(CliLaunchContext ctx)
    {
        var r = ctx.Request;
        var argv = new List<string>
        {
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--print-timeout", "0",
            "--disable-slash-commands",
        };
        if (!string.IsNullOrWhiteSpace(r.ResumeSessionId))
        {
            argv.Add("--conversation"); argv.Add(r.ResumeSessionId!);
        }
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedModel))
        {
            argv.Add("--model"); argv.Add(ctx.ResolvedModel!);
        }
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedThinkingLevel))
        {
            argv.Add("--effort"); argv.Add(ctx.ResolvedThinkingLevel!);
        }
        foreach (var flag in CliPermissionFlags.For(CliTypes.Antigravity, r.PermissionMode)) argv.Add(flag);
        foreach (var dir in r.AdditionalWorkingDirectories ?? [])
        {
            argv.Add("--add-dir"); argv.Add(dir);
        }
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = r.WorkingDirectory,
            StdinPayload = AgyUserEvent(r.Prompt),
            NormalizedModel = ctx.ResolvedModel,
        };
    }

    internal static LaunchSpec BuildAntigravityAcpLaunch(CliLaunchContext ctx)
    {
        var request = ctx.Request;
        var argv = new List<string> { "acp" };
        argv.AddRange(CliPermissionModes.Normalize(request.PermissionMode) switch
        {
            CliPermissionModes.Yolo => ["--dangerously-skip-permissions"],
            CliPermissionModes.ReadOnly => ["--sandbox"],
            _ => Array.Empty<string>(),
        });
        foreach (var directory in request.AdditionalWorkingDirectories ?? [])
            argv.AddRange(["--add-dir", directory]);
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = request.WorkingDirectory,
            EnvironmentOverrides = new Dictionary<string, string> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" },
        };
    }

    // ── agy print mode ──────────────────────────────────────────────────

    public static readonly CliDescriptor Agy = new()
    {
        CliType = CliTypes.Agy,
        GetCliPath = o => o.AgyPath ?? DefaultAntigravityPath(),
        Capabilities = m => Capabilities(CliTypes.Agy, m, supportsCleanContext: false, supportsResume: true),
        CanResumeSessionId = static id => !string.IsNullOrWhiteSpace(id),
        InterruptClassifier = InterruptClassifiers.None,
        Liveness = LivenessSpec.InBandDefault,
        Parse = AgyEventAdapter.Map,
        CreateRunParser = static () => new AgyEventAdapter().Parse,
        InterruptGracePeriod = TimeSpan.FromSeconds(2),
        BuildLaunch = AgyLaunch,
    };

    private static LaunchSpec AgyLaunch(CliLaunchContext ctx)
    {
        var request = ctx.Request;
        var argv = new List<string> { "-p=", "--input-format", "stream-json", "--output-format", "stream-json" };
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedModel))
            argv.AddRange(["--model", ctx.ResolvedModel]);
        if (!string.IsNullOrWhiteSpace(ctx.ResolvedThinkingLevel))
            argv.AddRange(["--effort", ctx.ResolvedThinkingLevel]);
        if (!string.IsNullOrWhiteSpace(request.ResumeSessionId))
            argv.AddRange(["--conversation", request.ResumeSessionId]);
        argv.AddRange(CliPermissionFlags.For(CliTypes.Agy, request.PermissionMode));
        return new LaunchSpec
        {
            Executable = SafeResolve(ctx.CliPath),
            Argv = argv,
            WorkingDirectory = request.WorkingDirectory,
            StdinPayload = AgyUserEvent(request.Prompt),
            NormalizedModel = ctx.ResolvedModel,
            EnvironmentOverrides = new Dictionary<string, string> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" },
        };
    }

    private static string AgyUserEvent(string prompt)
        => JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } }) + "\n";

    // ── shared helpers ──────────────────────────────────────────────────

    private static CliCapabilities Capabilities(string cliType, string? model, bool supportsCleanContext, bool supportsResume) => new()
    {
        CliType = cliType,
        Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
        ThinkingLevels = CliThinkingLevels.For(cliType, model),
        DefaultThinkingLevel = CliThinkingLevels.DefaultFor(cliType, model),
        SupportsCleanContext = supportsCleanContext,
        SupportsResume = supportsResume,
        EmitsHeartbeatDuringThinking = cliType == CliTypes.Codex,
    };

    private static string SafeResolve(string path)
    {
        try { return BinaryResolver.ResolveExecutable(path); }
        catch { return path; }
    }

    internal static string DefaultAntigravityPath()
    {
        var candidate = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "agy");
        return File.Exists(candidate) ? candidate : "agy";
    }

    internal static bool IsImage(ResolvedAttachment attachment)
    {
        if (attachment.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            return true;
        return Path.GetExtension(attachment.AbsolutePath).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff";
    }

    private static string ResolveClaudeBinary(string nameOrPath, ILogger logger)
    {
        string resolved;
        try { resolved = BinaryResolver.ResolveExecutable(nameOrPath); }
        catch { return nameOrPath; }
        try
        {
            // Rewrite an npm `.cmd` shim to the bundled exe it calls — spawning the
            // `.cmd` with a multi-line argv on Windows truncates the prompt at the
            // first newline.
            var probed = BinaryResolver.ResolveShimToExe(resolved);
            if (!string.Equals(probed, resolved, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("[claude-bin] Rewrote .cmd shim {Shim} -> bundled exe {Exe}", resolved, probed);
                return probed;
            }
        }
        catch (Exception ex) { logger.LogDebug(ex, "[claude-bin] shim->exe probe failed; using resolved path {Path}", resolved); }
        return resolved;
    }
}
