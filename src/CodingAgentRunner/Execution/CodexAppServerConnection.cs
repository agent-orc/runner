using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Execution;

/// <summary>One Codex app-server stdio connection. Responses and notifications share stdout.</summary>
internal sealed class CodexAppServerConnection : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private readonly CliRunEngine _engine;
    private readonly ChildHandle _child;
    private readonly Action<string, JsonElement> _notify;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly ConcurrentDictionary<int, PendingRequest> _requests = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _stdout;
    private readonly Task _stderr;
    private readonly Task _exit;
    private int _nextId;

    public CodexAppServerConnection(CliRunEngine engine, ChildHandle child, Action<string, JsonElement> notify)
    {
        _engine = engine;
        _child = child;
        _notify = notify;
        _stdout = ReadAsync();
        _stderr = DrainStderrAsync();
        _exit = WatchExitAsync();
        Closed = Task.WhenAny(_stdout, _exit);
    }

    public int ProcessId => _child.Process.Id;
    public Task Closed { get; }
    public bool IsClosed => _lifetime.IsCancellationRequested || _child.Process.HasExited;

    public async Task InitializeAsync()
    {
        await RequestAsync("initialize", new { clientInfo = new { name = "coding-agent-runner", version = "1.0.0" } })
            .ConfigureAwait(false);
        using var deadline = NewDeadline();
        try { await WriteAsync(new { method = "initialized" }, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw new IOException("Codex app-server did not finish initialization."); }
    }

    public async Task<JsonElement> RequestAsync(string method, object @params, Action<JsonElement>? beforeReadContinues = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new PendingRequest(beforeReadContinues);
        _requests[id] = request;
        using var deadline = NewDeadline();
        JsonElement frame;
        try
        {
            await WriteAsync(new { id, method, @params }, deadline.Token).ConfigureAwait(false);
            frame = await request.Response.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Response.Task.IsCompletedSuccessfully)
        {
            // A response already read from stdout takes precedence over EOF.
            frame = request.Response.Task.Result;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            throw new IOException($"Codex app-server exited before replying to {method}.");
        }
        catch (OperationCanceledException)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            throw new TimeoutException($"Codex app-server did not reply to {method} in time.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            throw new IOException($"Codex app-server write failed for {method}.", ex);
        }
        finally { _requests.TryRemove(id, out _); }

        if (frame.TryGetProperty("error", out var error))
            throw new CodexRpcException(method, error.GetProperty("message").GetString() ?? "Request rejected.");
        return frame.GetProperty("result");
    }

    private CancellationTokenSource NewDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(RequestTimeout);
        return deadline;
    }

    private async Task WriteAsync(object message, CancellationToken ct)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
            await _child.Stdin.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _child.Stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _writer.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _child.Stdout.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement;
                if (frame.TryGetProperty("method", out var method))
                {
                    if (frame.TryGetProperty("id", out var serverId))
                    {
                        // The session has no approval or external credential provider.
                        using var deadline = NewDeadline();
                        await WriteAsync(new { id = serverId, error = new { code = -32601, message = "Unsupported client request." } },
                            deadline.Token).ConfigureAwait(false);
                    }
                    else if (frame.TryGetProperty("params", out var parameters))
                        _notify(method.GetString()!, parameters);
                }
                else if (frame.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                    && id.TryGetInt32(out var number) && _requests.TryGetValue(number, out var request))
                {
                    if (frame.TryGetProperty("result", out var result))
                        request.BeforeReadContinues?.Invoke(result);
                    request.Response.TrySetResult(frame.Clone());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
            or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Do not surface raw app-server frames or stderr in the event stream.
        }
        finally { await _lifetime.CancelAsync().ConfigureAwait(false); }
    }

    private async Task DrainStderrAsync()
    {
        try { await _child.Stderr.BaseStream.CopyToAsync(Stream.Null, _lifetime.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task WatchExitAsync()
    {
        try
        {
            await _child.Process.WaitForExitAsync(_lifetime.Token).ConfigureAwait(false);
            // Drain the final replies first, even if stdout stays open in a descendant.
            await _stdout.WaitAsync(TimeSpan.FromSeconds(2), _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (TimeoutException) { await _lifetime.CancelAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _engine.ReleaseSessionChildAsync(_child, RunStopReason.UserStop).ConfigureAwait(false); }
        finally
        {
            // An exited CLI can leave a descendant holding a redirected pipe.
            try { await Task.WhenAll(_stdout, _stderr, _exit).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private sealed record PendingRequest(Action<JsonElement>? BeforeReadContinues)
    {
        public TaskCompletionSource<JsonElement> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal sealed class CodexRpcException(string method, string reason) : IOException($"Codex {method}: {reason}")
{
    public bool NoActiveTurn => reason.Contains("no active turn", StringComparison.OrdinalIgnoreCase);
}
