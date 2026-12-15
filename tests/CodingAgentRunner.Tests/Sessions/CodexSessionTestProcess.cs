using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Attachments;
using CodingAgentRunner.Sessions;

namespace CodingAgentRunner.Tests.Sessions;

internal sealed class CodexSessionTestProcess(IAttachmentResolver? attachments = null) : ICliProcessSpawner, IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("car-codex-session-").FullName;
    public Channel<Child> Launches { get; } = Channel.CreateUnbounded<Child>();

    public Task<ICliSession> OpenAsync(CancellationToken ct, string? resume = null, TimeSpan? idle = null, string? model = null) =>
        new CliRunner(new CliOptions { CodexPath = "codex", Spawner = this, AttachmentResolver = attachments }).OpenSessionAsync(new CliSessionRequest
        {
            CliType = "codex",
            WorkingDirectory = Root,
            ResumeSessionId = resume,
            IdleTimeout = idle ?? TimeSpan.FromMinutes(15),
            Model = model,
        }, ct);

    public CliSpawn Spawn(ProcessStartInfo startInfo)
    {
        if (startInfo.ArgumentList.SequenceEqual(["--version"]))
            return SpawnVersion(startInfo, "0.99.0");

        Assert.Equal("app-server", startInfo.ArgumentList[0]);
        Assert.True(startInfo.RedirectStandardInput);
        var name = "car-codex-test-" + Guid.NewGuid().ToString("N");
        var remote = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var local = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connected = remote.WaitForConnectionAsync();
        local.Connect(5000);
        connected.GetAwaiter().GetResult();

        var placeholder = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/cat",
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            placeholder.ArgumentList.Add("/d");
            placeholder.ArgumentList.Add("/c");
            placeholder.ArgumentList.Add("set /p CAR_TEST_HOLD=");
        }
        var process = Process.Start(placeholder)!;
        Launches.Writer.TryWrite(new Child(process, remote, startInfo.ArgumentList.ToArray()));
        // Retain the placeholder's stdin until its process exits on all platforms.
        return new CliSpawn(process, local, new StreamReader(local), new StreamReader(Stream.Null));
    }

    internal static CliSpawn SpawnVersion(ProcessStartInfo startInfo, string version)
    {
        startInfo.ArgumentList.Clear();
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
        }
        startInfo.ArgumentList.Add($"echo codex-cli {version}");
        return CliProcessSpawner.Default.Spawn(startInfo);
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);

    internal sealed class Child(Process process, Stream remote, string[] arguments) : IDisposable
    {
        private readonly StreamReader _reader = new(remote, leaveOpen: true);
        private readonly StreamWriter _writer = new(remote, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        private bool _disposed;
        public string[] Arguments { get; } = arguments;
        public Task<string?> ReadAsync(CancellationToken ct) => _reader.ReadLineAsync(ct).AsTask();
        public Task WriteAsync(string line, CancellationToken ct) => _writer.WriteLineAsync(line.AsMemory(), ct);

        public void Exit()
        {
            process.Kill();
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _reader.Dispose();
            _writer.Dispose();
            remote.Dispose();
        }
    }
}
