using CodingAgentRunner.Adapters;
using CodingAgentRunner.Events;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Metrics;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Tests.Adapters;

public class AgyEventAdapterTests
{
    internal static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "testdata", "cli-fixtures", "agy", name);

    private static CliRunEvent[] Replay(string name, AgyEventAdapter? adapter = null)
    {
        adapter ??= new AgyEventAdapter();
        return File.ReadLines(FixturePath(name)).SelectMany(line => adapter.Parse(line, "run")).ToArray();
    }

    [Fact]
    public void NewRun_PublishesLateSessionIdAndAllReportedUsage()
    {
        var events = Replay("new-run.jsonl");
        Assert.All(events, e => Assert.Equal("run", e.RunId));
        Assert.Collection(events,
            e => Assert.IsType<CliRunEvent.SessionInitializing>(e),
            e => Assert.IsType<CliRunEvent.TurnStarted>(e),
            e => Assert.Equal(("read_file", "README.md"), AsToolStarted(e)),
            e => Assert.Equal(("read_file", false, "Title"), AsToolCompleted(e)),
            e => Assert.Equal("Hello", Assert.IsType<CliRunEvent.OutputDelta>(e).Text),
            e =>
            {
                var session = Assert.IsType<CliRunEvent.SessionStarted>(e);
                Assert.Equal(("conversation-redacted", "gemini-4-argon-low", "plan", "/work"),
                    (session.SessionId, session.Model, session.PermissionMode, session.Cwd));
            },
            e =>
            {
                var usage = Assert.IsType<CliRunEvent.TurnCompleted>(e).UsageSummary;
                Assert.Equal(new UsageTokens(7739, 1, 18, 23), UsageSummaryParser.Parse(usage));
                Assert.Contains("total=7763", usage);
            });
    }

    [Fact]
    public void ResumedRun_ReportsOneSessionAcrossRepeatedIdsAndPublishesCheckpointPlan()
    {
        var events = Replay("resumed-run.jsonl");
        Assert.Equal("conversation-redacted", Assert.Single(events.OfType<CliRunEvent.SessionStarted>()).SessionId);
        var plan = Assert.Single(events.OfType<CliRunEvent.PlanUpdated>());
        Assert.Equal(["done", "active"], plan.Items.Select(i => i.Status));
        Assert.Equal(PlanItemId.From("Summarize"), plan.Items[1].Id);
    }

    [Fact]
    public void RealAuthenticationError_FailsWithoutIssuingASessionId()
    {
        var result = Assert.Single(Replay("1.5.30-auth-error.jsonl"));
        Assert.Equal("authentication failed or timed out", Assert.IsType<CliRunEvent.TurnFailed>(result).Reason);
    }

    [Fact]
    public void InterruptedResult_EmitsSessionBeforeInterrupt()
    {
        var events = Replay("interrupted.jsonl");
        Assert.IsType<CliRunEvent.SessionStarted>(events[^2]);
        var interrupt = Assert.IsType<CliRunEvent.Interrupt>(events[^1]);
        Assert.Equal(InterruptReason.TurnInterrupted, interrupt.Reason);
        Assert.Equal("INTERRUPTED", interrupt.Detail);
    }

    [Fact]
    public void SoftDenial_EmitsWarningAndSuccessStillCompletes()
    {
        var adapter = new AgyEventAdapter();
        var notice = File.ReadLines(FixturePath("soft-denied.stderr")).Single();
        var diagnostic = Assert.IsType<CliRunEvent.Diagnostic>(
            Assert.Single(adapter.Parse(notice, "run", CliStreamKind.Stderr)));
        Assert.Equal("permission-soft-denied", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(notice, diagnostic.RawDetail);
        Assert.IsType<CliRunEvent.TurnCompleted>(Replay("soft-denied.jsonl", adapter)[^1]);
    }

    [Theory]
    [InlineData("INVALID", typeof(CliRunEvent.TurnFailed))]
    [InlineData("CANCELED", typeof(CliRunEvent.Interrupt))]
    [InlineData("WAITING", typeof(CliRunEvent.Unknown))]
    [InlineData("RUNNING", typeof(CliRunEvent.Unknown))]
    public void ResultStatus_MapsToExpectedType(string status, Type eventType)
    {
        var events = AgyEventAdapter.Map($$$"""{"event":"result","result":{"status":"{{{status}}}"}}""", "run");
        Assert.IsType(eventType, Assert.Single(events));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"event":"new-future-event"}""")]
    public void UnknownLines_KeepRawPayload(string line)
    {
        Assert.Equal(line, Assert.IsType<CliRunEvent.Unknown>(Assert.Single(AgyEventAdapter.Map(line, "run"))).RawDetail);
        Assert.Equal(line, Assert.IsType<CliRunEvent.Unknown>(
            Assert.Single(AgyEventAdapter.Map(line, "run", CliStreamKind.Stderr))).RawDetail);
    }

    [Fact]
    public void CheckpointWithoutPlan_EmitsDiagnosticAndMalformedUsageDoesNotHideSuccess()
    {
        var checkpoint = AgyEventAdapter.Map("""{"event":"step_update","step_update":{"step_type":"checkpoint"}}""", "run");
        Assert.Equal("checkpoint", Assert.IsType<CliRunEvent.Diagnostic>(Assert.Single(checkpoint)).Code);
        var result = AgyEventAdapter.Map("""{"event":"result","status":"SUCCESS","usage":{"input_tokens":"bad","output_tokens":1}}""", "run");
        Assert.Equal("output=1", Assert.IsType<CliRunEvent.TurnCompleted>(Assert.Single(result)).UsageSummary);
    }

    private static (string, string?) AsToolStarted(CliRunEvent evt)
    {
        var tool = Assert.IsType<CliRunEvent.ToolStarted>(evt);
        return (tool.ToolName, tool.Argument);
    }

    private static (string, bool, string?) AsToolCompleted(CliRunEvent evt)
    {
        var tool = Assert.IsType<CliRunEvent.ToolCompleted>(evt);
        return (tool.ToolName, tool.IsError, tool.FirstLine);
    }
}
