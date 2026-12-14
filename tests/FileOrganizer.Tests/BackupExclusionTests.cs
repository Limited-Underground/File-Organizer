using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class BackupExclusionTests
{
    [Fact]
    public async Task DefaultExclusionsSkipNestedIdentityAndCredentialNamesBeforeOpeningFiles()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var folder = Directory.CreateDirectory(Path.Combine(t.SourceRoot, "nested")).FullName;
        string[] keys =
        [
            "id_rsa", "id_dsa", "id_ecdsa", "id_ecdsa_sk", "ID_ED25519", "id_ed25519_sk",
            "host.PEM", "host.key", "host.ppk"
        ];
        string[] settings =
        [
            "credentials", "Credentials.JSON", ".git-credentials", ".netrc", ".npmrc", ".pypirc",
            "secrets.json", "application_default_credentials.json", "client_secret_example.json", "service-account-test.json"
        ];
        string[] included = ["id_rsa.pub", "credentials-guide.md", "settings.json"];
        foreach (var name in keys.Concat(settings).Concat(included).Append("custom.internal"))
            File.WriteAllText(Path.Combine(folder, name), "fixture");

        // An attempted content read would fail the run while these files are locked.
        using var identity = File.Open(Path.Combine(folder, "id_rsa"), FileMode.Open, FileAccess.Read, FileShare.None);
        using var credentials = File.Open(Path.Combine(folder, "credentials"), FileMode.Open, FileAccess.Read, FileShare.None);
        var job = new BackupJob("Sample", [new("Source", t.SourceRoot)], t.DestinationRoot,
            ExcludeFilePatterns: ["*.internal"]);

        var summary = await new BackupRunner(t.Queue).RunAsync(job);

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(keys.Length, summary.SkippedKeys);
        Assert.Equal(settings.Length, summary.SkippedSecrets);
        Assert.Equal(1, summary.SkippedExcluded);
        Assert.Equal(included.Length, summary.New);
        Assert.Equal(included.Length, t.Queue.Items.Count);
        var runs = Path.Combine(t.DestinationRoot, BackupJob.RunsFolder);
        var report = File.ReadAllText(Assert.Single(Directory.GetFiles(runs, "*-summary.txt")));
        Assert.Contains($"{keys.Length} key filename matches", report);
        Assert.Contains($"{settings.Length} secret filename matches", report);
        var copies = Path.Combine(t.DestinationRoot, "Source", "nested");
        foreach (var name in included)
            Assert.Equal("fixture", File.ReadAllText(Path.Combine(copies, name)));
        foreach (var name in keys.Concat(settings).Append("custom.internal"))
            Assert.False(File.Exists(Path.Combine(copies, name)));
    }
}
