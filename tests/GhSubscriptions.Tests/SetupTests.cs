using System.Text.Json.Nodes;

namespace GhSubscriptions.Tests;

public sealed class SetupTests
{
    [Fact]
    public void SetupMergesTheServerAndInstallsTheSkill()
    {
        var dir = NewDir();
        try
        {
            var config = Path.Combine(dir, "mcp.json");
            var skillDir = Path.Combine(dir, "skills", "github-subscriptions");
            File.WriteAllText(config, """{"mcpServers":{"other":{"command":"x","env":{"KEEP":"1"}}},"extra":true}""");
            var output = new StringWriter();

            var code = SetupCommand.Apply("/opt/ghsub/ghsub", config, skillDir, dryRun: false, output, new StringWriter());
            var root = JsonNode.Parse(File.ReadAllText(config))!.AsObject();

            Assert.Equal(0, code);
            Assert.Equal("1", root["mcpServers"]!["other"]!["env"]!["KEEP"]!.GetValue<string>());
            Assert.True(root["extra"]!.GetValue<bool>());
            Assert.Equal("/opt/ghsub/ghsub", root["mcpServers"]![SetupCommand.ServerName]!["command"]!.GetValue<string>());
            Assert.Equal("mcp", root["mcpServers"]![SetupCommand.ServerName]!["args"]![0]!.GetValue<string>());
            Assert.True(File.Exists(config + ".ghsub.bak"));
            Assert.Contains("name: github-subscriptions", File.ReadAllText(Path.Combine(skillDir, "SKILL.md")), StringComparison.Ordinal);
            Assert.DoesNotContain("KEEP", output.ToString(), StringComparison.Ordinal);

            var again = new StringWriter();
            Assert.Equal(0, SetupCommand.Apply("/opt/ghsub/ghsub", config, skillDir, dryRun: false, again, new StringWriter()));
            Assert.Contains("already registered", again.ToString(), StringComparison.Ordinal);
            Assert.Contains("already installed", again.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SetupLeavesAnUnreadableConfigAlone()
    {
        var dir = NewDir();
        try
        {
            var config = Path.Combine(dir, "mcp.json");
            File.WriteAllText(config, "{ not json");

            var code = SetupCommand.Apply("/opt/ghsub/ghsub", config, Path.Combine(dir, "skill"), dryRun: false, new StringWriter(), new StringWriter());

            Assert.Equal(1, code);
            Assert.Equal("{ not json", File.ReadAllText(config));
            Assert.False(Directory.Exists(Path.Combine(dir, "skill")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DryRunChangesNothing()
    {
        var dir = NewDir();
        try
        {
            var config = Path.Combine(dir, "mcp.json");

            var code = SetupCommand.Apply("/opt/ghsub/ghsub", config, Path.Combine(dir, "skill"), dryRun: true, new StringWriter(), new StringWriter());

            Assert.Equal(0, code);
            Assert.False(File.Exists(config));
            Assert.False(Directory.Exists(Path.Combine(dir, "skill")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LockFailureIsNotReportedAsAnotherWatcher()
    {
        var dir = NewDir();
        try
        {
            var store = new StateStore(dir);
            Directory.CreateDirectory(store.LockPath("ses_lock"));
            var error = new StringWriter();

            var code = await WatchRunner.RunAsync(dir, "ses_lock", new StringWriter(), error, TimeSpan.FromMilliseconds(50), CancellationToken.None);

            Assert.Equal(1, code);
            Assert.DoesNotContain("already running", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string NewDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }
}
