using System.ComponentModel;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class CodexLiveTestPrerequisiteTests
{
    [Theory]
    [InlineData("model_not_in_accessible_catalog", true)]
    [InlineData("The 'gpt-6.2-sol' model is not supported when using Codex with a ChatGPT account.", true)]
    [InlineData("Codex returned a different thread ID for the resume request.", false)]
    [InlineData("Codex app-server exited before reporting turn/completed.", false)]
    [InlineData("Unknown model", false)]
    [InlineData(null, false)]
    public void OnlyNamedAccountModelErrorsQualifyForSkip(string? reason, bool expected)
    {
        Assert.Equal(expected, CodexCliSessionLiveTests.IsAccountModelError(reason));
    }

    [Theory]
    [InlineData("0.98.0", 0, "Codex CLI 0.99.0 or newer is required.")]
    [InlineData("0.99.0", 1, "Sign in using the Codex CLI to run this test.")]
    [InlineData("0.99.0", 0, null)]
    public void OnlyUnmetPrerequisitesSkip(string version, int authExitCode, string? expectedSkip)
    {
        var commands = new List<string[]>();
        var result = Check(arguments =>
        {
            commands.Add(arguments);
            return arguments.SequenceEqual(["--version"]) ? (0, version) : (authExitCode, "");
        });

        Assert.Equal(expectedSkip, result.SkipReason);
        Assert.Null(result.Failure);
        Assert.Equal(["--version"], commands[0]);
        if (version == "0.98.0")
            Assert.Single(commands);
        else
        {
            Assert.Equal(2, commands.Count);
            Assert.Equal(["login", "status"], commands[1]);
        }
    }

    [Fact]
    public void MissingExecutableSkipsWithoutProbingAuthentication()
    {
        var result = Check(arguments =>
        {
            Assert.Equal(["--version"], arguments);
            throw new Win32Exception(2);
        });
        Assert.Equal("Codex CLI 0.99.0 or newer is required.", result.SkipReason);
        Assert.Null(result.Failure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProbeTimeoutFailsRatherThanSkipping(bool versionProbe)
    {
        var error = new OperationCanceledException("Probe timed out.");
        var result = Check(arguments => arguments.SequenceEqual(["--version"]) && !versionProbe
            ? (0, "0.99.0") : throw error);

        Assert.Null(result.SkipReason);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(result.AssertReady).InnerException);
    }

    [Theory]
    [InlineData(2, "0.99.0", 0)]
    [InlineData(0, "", 0)]
    [InlineData(0, "0.99.0", 2)]
    public void UnsuccessfulProbeFailsRatherThanSkipping(int versionExitCode, string version, int authExitCode)
    {
        var result = Check(arguments => arguments.SequenceEqual(["--version"])
            ? (versionExitCode, version) : (authExitCode, ""));

        Assert.Null(result.SkipReason);
        Assert.NotNull(result.Failure);
        Assert.Throws<InvalidOperationException>(result.AssertReady);
    }

    private static LiveTestPrerequisite Check(Func<string[], (int ExitCode, string Stdout)> probe) =>
        LiveTestPrerequisite.Check("Codex", "codex", ["login", "status"],
            "Codex CLI 0.99.0 or newer is required.", CodexCliSession.SupportsAppServer, probe);
}
