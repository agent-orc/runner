using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Execution;

internal sealed class AgyAcpConnection : IAsyncDisposable
{
    private const string PromptMethod = "session/prompt";
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(15);
    private readonly CliRunEngine _engine;
    private readonly ChildHandle _child;
    private readonly Action<JsonElement> _update;
    private readonly Func<JsonElement, object> _permission;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly ConcurrentDictionary<int, PendingRequest> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _stdout;
    private readonly Task _stderr;
    private readonly Task _exit;
    private int _nextId;

    public AgyAcpConnection(CliRunEngine engine, ChildHandle child, Action<JsonElement> update, Func<JsonElement, object> permission)
    {
        _engine = engine;
        _child = child;
        _update = update;
        _permission = permission;
        _stdout = ReadAsync();
        _stderr = DrainStderrAsync();
        _exit = WatchExitAsync();
    }

    public int ProcessId => _child.Process.Id;
    public bool IsClosed => _lifetime.IsCancellationRequested || _child.Process.HasExited;

    public Task<JsonElement> InitializeAsync(CancellationToken ct) =>
        CallAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { },
            clientInfo = new { name = "coding-agent-runner", version = "1.0.0" } }, ct);

    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
    {
        var reply = await RequestAsync(method, parameters, ct).ConfigureAwait(false);
        if (reply!.ErrorCode is { } code)
            throw new IOException(ErrorMessage(method, code));
        return reply.Result;
    }

    public Task<AcpResponse?> PromptAsync(string sessionId, string text, Action<AcpResponse> onReply, Func<bool> beginWrite) =>
        RequestAsync(PromptMethod, new { sessionId, prompt = new[] { new { type = "text", text } } },
            CancellationToken.None, onReply, beginWrite);

    public Task CancelAsync(string sessionId, CancellationToken ct) =>
        WriteAsync(() => new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId } }, ct);

    private async Task<AcpResponse?> RequestAsync(string method, object parameters, CancellationToken ct,
        Action<AcpResponse>? onReply = null, Func<bool>? beginWrite = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new PendingRequest(method, onReply);
        _pending[id] = request;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        try
        {
            var sent = await WriteAsync(() => beginWrite?.Invoke() == false ? null
                : new { jsonrpc = "2.0", id, method, @params = parameters }, waiting.Token).ConfigureAwait(false);
            return sent ? await request.Response.Task.WaitAsync(waiting.Token).ConfigureAwait(false) : null;
        }
        catch (OperationCanceledException) when (request.Response.Task.IsCompleted)
        {
            return await request.Response.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException($"Antigravity ACP disconnected before replying to {method}.");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task<bool> WriteAsync(Func<object?> createMessage, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        deadline.CancelAfter(WriteTimeout);
        try
        {
            await _writer.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (createMessage() is not { } message)
                    return false;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
                await _child.Stdin.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
                await _child.Stdin.FlushAsync(deadline.Token).ConfigureAwait(false);
                return true;
            }
            finally { _writer.Release(); }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _lifetime.Cancel();
            throw new IOException("Antigravity ACP could not write to the child process.");
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _child.Stdout.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement;
                if (AcpJson.String(frame, "jsonrpc") != "2.0")
                    throw new JsonException();
                var id = AcpJson.Property(frame, "id");
                if (AcpJson.String(frame, "method") is { } method)
                {
                    var parameters = AcpJson.Property(frame, "params");
                    if (id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        await AnswerAsync(id, method, parameters).ConfigureAwait(false);
                    else if (method == "session/update")
                        _update(parameters);
                }
                else if (id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number)
                    && _pending.TryRemove(number, out var request))
                {
                    var reply = AcpResponse.Parse(frame);
                    if (reply is null || (request.Method == PromptMethod && !reply.IsPromptResponse))
                    {
                        request.Response.TrySetException(new IOException(
                            $"Antigravity returned an invalid ACP response for {request.Method}."));
                        // Correlated requests may still be running in this child.
                        // End the connection before another turn sends a prompt.
                        break;
                    }
                    request.OnReply?.Invoke(reply);
                    request.Response.TrySetResult(reply);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            // Provider stderr and raw RPC errors can contain account details.
        }
        finally { _lifetime.Cancel(); }
    }

    private Task AnswerAsync(JsonElement id, string method, JsonElement parameters) =>
        WriteAsync(() => method == "session/request_permission"
            ? new { jsonrpc = "2.0", id, result = _permission(parameters) }
            : (object)new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Unsupported ACP client method." } },
            _lifetime.Token);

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
            // Give stdout a chance to deliver final replies, even if a descendant holds the pipe.
            await _stdout.WaitAsync(TimeSpan.FromSeconds(2), _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (TimeoutException) { _lifetime.Cancel(); }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try { await _engine.ReleaseSessionChildAsync(_child, RunStopReason.UserStop).ConfigureAwait(false); }
        finally
        {
            try { await Task.WhenAll(_stdout, _stderr, _exit).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public static string ErrorMessage(string method, int code) => code switch
    {
        -32000 => "Antigravity requires sign-in. Sign in with agy and try again.",
        -32002 => "Antigravity could not find the requested conversation.",
        _ => $"Antigravity ACP rejected {method} (code {code}).",
    };

    private sealed record PendingRequest(string Method, Action<AcpResponse>? OnReply)
    {
        public TaskCompletionSource<AcpResponse> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal sealed record AcpResponse(JsonElement Result, int? ErrorCode = null)
{
    public string? StopReason => AcpJson.String(Result, "stopReason");
    public bool ConfirmsPrompt => StopReason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal";
    public bool IsPromptResponse => ErrorCode is not null || ConfirmsPrompt || StopReason == "cancelled";

    // Standard JSON-RPC errors that reject the request before dispatching it.
    public bool RejectedBeforeDispatch => ErrorCode is -32600 or -32601 or -32602;

    public static AcpResponse? Parse(JsonElement frame)
    {
        var result = AcpJson.Property(frame, "result");
        var error = AcpJson.Property(frame, "error");
        if (error.ValueKind == JsonValueKind.Undefined)
            return result.ValueKind == JsonValueKind.Object ? new AcpResponse(result.Clone()) : null;
        if (result.ValueKind != JsonValueKind.Undefined
            || AcpJson.Property(error, "code") is not { ValueKind: JsonValueKind.Number } code
            || !code.TryGetInt32(out var value)
            || AcpJson.Property(error, "message").ValueKind != JsonValueKind.String)
            return null;
        return new AcpResponse(default, value);
    }
}

internal static class AcpJson
{
    public static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    public static string? String(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    public static IEnumerable<JsonElement> Items(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
