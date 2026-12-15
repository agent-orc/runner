using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Execution;
using Xunit;

namespace CodingAgentRunner.Tests.Drivers;

public class CliDriverArgvTests
{
    private static CliRunRequest Req(string? model = null, string? thinking = null, string? perm = null,
        string? session = null, bool resume = false) => new()
    {
        RunId = "run-1",
        Prompt = "line one\nline two",   // multi-line on purpose
        WorkingDirectory = Path.GetTempPath(),
        Model = model,
        ThinkingLevel = thinking,
        PermissionMode = perm,
        ResumeSessionId = resume ? session : null,   // the id alone IS the resume signal
    };

    // Build the launch spec exactly as a real run would (model + thinking normalized),
    // straight from the built-in descriptor through the engine's test hook.
    private static LaunchSpec Launch(CliDescriptor descriptor, CliRunRequest req, CliOptions? options = null)
        => new CliRunEngine(descriptor, options).BuildLaunchForTest(req);

    [Theory]
    [InlineData(null, "--dangerously-skip-permissions")]
    [InlineData("workspace-write", "--mode auto --sandbox")]
    [InlineData("read-only", "--mode plan")]
    public void Agy_LaunchesPrintModeWithExactPermissionFlags(string? permission, string flags)
    {
        const string prompt = "line one\n\"line two\"";
        var launch = Launch(BuiltInDescriptors.Get("agy"), Req(perm: permission) with { Prompt = prompt });

        Assert.Equal(["-p=", "--input-format", "stream-json", "--output-format", "stream-json", .. flags.Split(' ')],
            launch.Argv);
        Assert.Equal("true", launch.EnvironmentOverrides["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        var line = Assert.Single(launch.StdinPayload!.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.EndsWith("\n", launch.StdinPayload);
        using var json = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal("user", json.RootElement.GetProperty("event").GetString());
        Assert.Equal(prompt, json.RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("Minimal", "low")]
    [InlineData("Low", "low")]
    [InlineData("Medium", "medium")]
    [InlineData("High", "high")]
    [InlineData("XHigh", "xhigh")]
    [InlineData("Ultra", "max")]
    [InlineData("Max", "max")]
    public void Agy_ResumesWithTheRequestedModelAndMappedEffort(string effort, string mapped)
    {
        var launch = Launch(BuiltInDescriptors.Get("AGY"),
            Req("gemini-4-argon", effort, "read-only", "conversation-redacted", resume: true),
            new CliOptions { AgyPath = "test-agy" });
        Assert.Equal("test-agy", launch.Executable);
        Assert.Equal(["-p=", "--input-format", "stream-json", "--output-format", "stream-json",
            "--model", "gemini-4-argon", "--effort", mapped, "--conversation", "conversation-redacted",
            "--mode", "plan"], launch.Argv);
    }

    [Fact]
    public void Claude_DefaultArgvTransport_PreservesExistingLaunchExactly()
    {
        var launch = Launch(BuiltInDescriptors.Claude, Req());

        Assert.Equal(ClaudePromptTransport.Argv, new CliOptions().ClaudePromptTransport);
        Assert.Equal(
            ["-p", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions", "line one\nline two"],
            launch.Argv);
        Assert.Null(launch.StdinPayload);
    }

    [Fact]
    public void Claude_StdinTransport_RemovesPromptArgumentAndSetsPayload()
    {
        var launch = Launch(
            BuiltInDescriptors.Claude,
            Req(),
            new CliOptions { ClaudePromptTransport = ClaudePromptTransport.Stdin });

        Assert.Equal(
            ["-p", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions"],
            launch.Argv);
        Assert.DoesNotContain("line one\nline two", launch.Argv);
        Assert.Equal("line one\nline two", launch.StdinPayload);
    }

    [Fact]
    public void Claude_PutsPromptLast_UsesStreamJson_AndYoloByDefault()
    {
        var args = Launch(BuiltInDescriptors.Claude, Req(model: "claude-opus-4-8", thinking: "xhigh")).Argv;

        Assert.Equal("-p", args[0]);
        Assert.Contains("--output-format", args);
        Assert.Contains("stream-json", args);
        Assert.Contains("--verbose", args);
        Assert.Contains("--model", args);
        Assert.Contains("claude-opus-4-8", args);
        // reasoning flag rendered for an xhigh-capable model
        Assert.Contains("--effort", args);
        Assert.Contains("xhigh", args);
        // default permission == YOLO
        Assert.Contains("--dangerously-skip-permissions", args);
        // The multi-line prompt is the LAST positional arg (never via cmd.exe).
        Assert.Equal("line one\nline two", args[^1]);
    }

    [Fact]
    public void Claude_Resume_AddsDashR()
    {
        var args = Launch(BuiltInDescriptors.Claude, Req(session: "abc-123", resume: true)).Argv;
        Assert.Contains("-r", args);
        Assert.Contains("abc-123", args);
    }

    [Fact]
    public void Claude_AppendSystemPromptFile_IsPlacedBeforeThePrompt_ForFreshAndResumedRuns()
    {
        var file = Path.GetTempFileName();
        try
        {
            const string prompt = "Say \"hello\"\nand keep this quote: 'ok'.";
            var extension = CliLaunchExtension.AppendClaudeSystemPromptFile(file);
            var fresh = Launch(BuiltInDescriptors.Claude, Req() with { Prompt = prompt, LaunchExtensions = [extension] }).Argv;
            var resumed = Launch(BuiltInDescriptors.Claude,
                Req(session: "abc-123", resume: true) with { Prompt = prompt, LaunchExtensions = [extension] }).Argv;

            foreach (var args in new[] { fresh, resumed })
            {
                var flag = args.ToList().IndexOf("--append-system-prompt-file");
                Assert.True(flag >= 0);
                Assert.Equal(file, args[flag + 1]);
                Assert.True(flag < args.Count - 1);
                Assert.Equal(prompt, args[^1]);
                Assert.Equal(1, args.Count(a => a == "--output-format"));
                Assert.Equal("stream-json", args[args.ToList().IndexOf("--output-format") + 1]);
            }
            Assert.Contains("-r", resumed);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Codex_UsesExecExperimentalJson_StdinDash_AndSandbox()
    {
        var launch = Launch(BuiltInDescriptors.Codex, Req(model: "gpt-5.5", thinking: "high"));
        var args = launch.Argv;

        Assert.Equal("exec", args[0]);
        Assert.Contains("--experimental-json", args);
        Assert.Contains("--sandbox", args);
        Assert.Contains("danger-full-access", args);     // YOLO default
        Assert.Contains("-m", args);
        Assert.Contains("gpt-5.5", args);
        Assert.Contains("-c", args);                     // reasoning effort config
        Assert.Contains("model_reasoning_effort=\"high\"", args);
        Assert.Equal("-", args[^1]);                     // prompt via stdin

        // ...and the prompt is the stdin payload, not an argv.
        Assert.Equal("line one\nline two", launch.StdinPayload);
    }

    [Fact]
    public void Codex0166_TerraLaunch_UsesAcceptedReasoningFlag()
    {
        var launch = Launch(BuiltInDescriptors.Codex, Req(model: "gpt-6.1-terra", thinking: "none", perm: "read-only"));
        Assert.Equal("exec", launch.Argv[0]);
        Assert.Contains("--experimental-json", launch.Argv);
        Assert.Contains("gpt-6.1-terra", launch.Argv);
        Assert.Contains("model_reasoning_effort=\"none\"", launch.Argv);
        Assert.Equal("-", launch.Argv[^1]);
    }

    [Fact]
    public void Codex_Resume_OnlyForAUuidSession()
    {
        Assert.DoesNotContain("resume", Launch(BuiltInDescriptors.Codex, Req(session: "not-a-uuid", resume: true)).Argv);

        var withUuid = Launch(BuiltInDescriptors.Codex,
            Req(session: "12345678-1234-1234-1234-123456789abc", resume: true)).Argv;
        Assert.Contains("resume", withUuid);
    }

    [Fact]
    public void Codex_Tuning_BecomesConfigOverrides()
    {
        var args = Launch(BuiltInDescriptors.Codex, new CliRunRequest
        {
            RunId = "r",
            Prompt = "p",
            WorkingDirectory = Path.GetTempPath(),
            Tuning = new Dictionary<string, string> { ["model_reasoning_summary"] = "concise" },
        }).Argv;
        Assert.Contains("-c", args);
        Assert.Contains("model_reasoning_summary=concise", args);
    }

    [Fact]
    public void Codex_DefaultLaunch_RemainsUnchanged()
    {
        var args = Launch(BuiltInDescriptors.Codex, Req()).Argv;
        Assert.DoesNotContain("--append-system-prompt-file", args);
        Assert.Equal("-", args[^1]);
    }

    [Fact]
    public void Gemini_UsesStreamJson_AndAlwaysSkipsTrust()
    {
        var args = Launch(BuiltInDescriptors.Gemini, Req()).Argv;
        Assert.Contains("-o", args);
        Assert.Contains("stream-json", args);
        Assert.Contains("--skip-trust", args);   // never blocks on the trust modal
    }

    [Fact]
    public void Antigravity_UsesAgyStdinStreamAndExactModelId()
    {
        var request = Req(model: "gemini-4-argon-low", thinking: "high") with
        {
            AdditionalWorkingDirectories = ["/tmp/one", "/tmp/two"],
        };
        var launch = Launch(BuiltInDescriptors.Antigravity, request);
        Assert.Contains("--input-format", launch.Argv);
        Assert.Contains("--output-format", launch.Argv);
        Assert.Contains("stream-json", launch.Argv);
        Assert.Contains("--print-timeout", launch.Argv);
        Assert.Contains("0", launch.Argv);
        Assert.Contains("--disable-slash-commands", launch.Argv);
        Assert.Contains("--model", launch.Argv);
        Assert.Contains("gemini-4-argon-low", launch.Argv);
        Assert.Contains("--effort", launch.Argv);
        Assert.Contains("high", launch.Argv);
        Assert.Contains("--dangerously-skip-permissions", launch.Argv);
        Assert.Equal(2, launch.Argv.Count(arg => arg == "--add-dir"));
        Assert.DoesNotContain(request.Prompt, launch.Argv);
        using var payload = System.Text.Json.JsonDocument.Parse(launch.StdinPayload!);
        Assert.Equal("user", payload.RootElement.GetProperty("event").GetString());
        Assert.Equal(request.Prompt, payload.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.EndsWith("\n", launch.StdinPayload);
        Assert.DoesNotContain("--effort", Launch(BuiltInDescriptors.Antigravity, Req(model: "gemini-4-argon-low")).Argv);
    }

    [Fact]
    public void Antigravity_ResumeAndPermissionModes()
    {
        var id = "12345678-1234-1234-1234-123456789abc";
        var resumed = Launch(BuiltInDescriptors.Antigravity,
            Req(session: id, resume: true, perm: "workspace-write"));
        Assert.Contains("--conversation", resumed.Argv);
        Assert.Contains(id, resumed.Argv);
        Assert.Contains("accept-edits", resumed.Argv);
        Assert.DoesNotContain("--dangerously-skip-permissions", resumed.Argv);
        var readOnly = Launch(BuiltInDescriptors.Antigravity, Req(perm: "read-only"));
        Assert.Contains("plan", readOnly.Argv);
        Assert.Contains("--sandbox", readOnly.Argv);
    }
}
