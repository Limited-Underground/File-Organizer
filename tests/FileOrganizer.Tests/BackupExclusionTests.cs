using System.Runtime.Versioning;
using System.Text.Json;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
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
        var expected = keys.Concat(settings).Select(name => Path.Combine("Source", "nested", name)).Order().ToArray();
        Assert.Equal(expected, summary.SkippedPrivateFiles.Order());
        Assert.Equal(expected.Select(path => "SKIPPED (private filename): " + path),
            File.ReadLines(Assert.Single(Directory.GetFiles(runs, "*-summary.txt")))
                .Where(line => line.StartsWith("SKIPPED (private filename): ", StringComparison.Ordinal)).Order());
        var copies = Path.Combine(t.DestinationRoot, "Source", "nested");
        foreach (var name in included)
            Assert.Equal("fixture", File.ReadAllText(Path.Combine(copies, name)));
        foreach (var name in keys.Concat(settings).Append("custom.internal"))
            Assert.False(File.Exists(Path.Combine(copies, name)));
    }

    [Fact]
    public async Task OptInAppliesOnlyToOneJobAndPreservesExplicitExclusions()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        string[] names = ["slides.key", "public.pem", "credentials", "id_rsa", ".env", "signing.key.pem"];
        foreach (var name in names.Append("exclude.key").Append(".fo-partial-test"))
            t.Source(name, 32);
        var standard = new BackupJob("Standard", [new("Documents", t.SourceRoot)], t.DestinationRoot,
            ExcludeFilePatterns: ["exclude.key"]);
        var optedIn = standard with { Name = "Include", IncludePrivateFiles = true };
        var store = new JsonBackupJobStore(t.Paths);
        await store.SaveAsync([standard, optedIn], CancellationToken.None);
        var saved = await store.LoadAsync(CancellationToken.None);
        Assert.False(saved[0].IncludePrivateFiles);
        Assert.True(saved[1].IncludePrivateFiles);

        var runner = new BackupRunner(t.Queue);
        var included = await runner.RunAsync(saved[1]);

        Assert.Equal(0, included.ExitCode);
        Assert.Equal(names.Length, included.New);
        Assert.Equal(2, included.SkippedExcluded);
        Assert.Empty(included.SkippedPrivateFiles);
        Assert.Equal(0, included.SkippedKeys + included.SkippedSecrets);
        foreach (var name in names)
            Assert.Equal(File.ReadAllBytes(Path.Combine(t.SourceRoot, name)),
                File.ReadAllBytes(Path.Combine(t.DestinationRoot, "Documents", name)));
        Assert.False(File.Exists(Path.Combine(t.DestinationRoot, "Documents", "exclude.key")));
        Assert.False(File.Exists(Path.Combine(t.DestinationRoot, "Documents", ".fo-partial-test")));

        var filtered = await runner.RunAsync(saved[0]);
        Assert.Equal(0, filtered.ExitCode);
        Assert.Equal(0, filtered.Unchanged);
        Assert.Equal(names.Length + 1, filtered.SkippedPrivateFiles.Count);
    }

    [Fact]
    public async Task LegacyJobDefaultsToSkippingAndIdentifiesDuplicateNamesBySource()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var folders = new[] { "Home", "Work" }.Select(name =>
            new BackupSource(name, Directory.CreateDirectory(Path.Combine(t.SourceRoot, name)).FullName)).ToArray();
        foreach (var folder in folders)
            File.WriteAllText(Path.Combine(folder.Folder, "slides.key"), "presentation");
        var job = new { Name = "Legacy", Sources = folders, Destination = t.DestinationRoot };
        var path = Path.Combine(t.Paths.DataDirectory, "backup-jobs.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 1, Jobs = new[] { job } }));
        var store = new JsonBackupJobStore(t.Paths);
        var loaded = Assert.Single(await store.LoadAsync(CancellationToken.None));
        Assert.False(loaded.IncludePrivateFiles);

        var result = await new BackupRunner(t.Queue).RunAsync(loaded);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.SkippedKeys);
        Assert.Empty(t.Queue.Items);
        Assert.Equal(folders.Select(folder => Path.Combine(folder.Name, "slides.key")), result.SkippedPrivateFiles);
        var report = File.ReadAllText(Assert.Single(Directory.GetFiles(t.Dest(BackupJob.RunsFolder), "*-summary.txt")));
        foreach (var skipped in result.SkippedPrivateFiles) Assert.Contains(skipped, report);
    }
}
