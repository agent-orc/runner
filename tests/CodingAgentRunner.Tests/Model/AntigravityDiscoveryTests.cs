using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Tests.Model;

public class AntigravityDiscoveryTests
{
    [Fact]
    public void ModelsTsv_ParsesIdsAndLabels()
    {
        var rows = AntigravityCliModelDiscovery.ParseModels("gemini-4-argon-low\tGemini 4 Argon (Low)\r\ngemini-4-argon-high\tGemini 4 Argon (High)\ninvalid\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal("gemini-4-argon-low", rows[0].Id);
        Assert.Equal("Gemini 4 Argon (Low)", rows[0].Label);
        Assert.Equal("google", rows[0].Vendor);
    }

    [Fact]
    public void VersionProbe_UsesAgyVersionExitAndOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = ExecutableFixture();
        var engine = new CliRunEngine(BuiltInDescriptors.Antigravity, new CliOptions { AntigravityPath = path });
        var result = engine.TestCliPath();
        Assert.True(result.Available);
        Assert.Equal("1.4.0", result.Version);
        Assert.Equal(path, result.Path);
    }

    [Theory]
    [InlineData(CliTypes.Antigravity)]
    [InlineData(CliTypes.Agy)]
    public async Task Discovery_InvokesModelsCommand(string cliType)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = ExecutableFixture();
        var options = cliType == CliTypes.Agy
            ? new CliOptions { AgyPath = path }
            : new CliOptions { AntigravityPath = path };
        var runner = new CliRunner(options);
        var catalog = await runner.DiscoverModelsAsync(cliType);
        Assert.Equal(cliType, catalog.CliType);
        Assert.Equal("1.4.0", catalog.CliVersion);
        Assert.Equal("gemini-4-argon-low", Assert.Single(catalog.Models).Id);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string ExecutableFixture()
    {
        // A concurrent fork can inherit the write handle of a newly created script
        // until exec, causing ETXTBSY when we launch it. The build copies this fixture
        // before any test-host processes start. chmod does not open it for writing.
        var path = Path.Combine(AppContext.BaseDirectory, "testdata", "model-discovery", "agy.sh");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
