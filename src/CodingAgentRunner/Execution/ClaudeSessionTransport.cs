namespace CodingAgentRunner.Execution;

internal sealed record ClaudeSessionTransport(
    Action<string> Read, Func<string, Stream, CancellationToken, Task> WriteAsync);
