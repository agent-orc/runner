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
}
