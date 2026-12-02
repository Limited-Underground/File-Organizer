using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// FO-008 / RS-01: a real child process copies with the production adapter, reports after three
/// flushed-or-not chunks, and is killed by the operating system with no chance to clean up. The
/// parent then resumes the same queue on the same profile and checks the result byte for byte.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TransferProcessKillTests
{
    private const string Ready = "child-ready.txt";

    [Fact]
    public async Task AKilledProcessMidCopyIsResumedByTheNextProcessWithAVerifiedResult()
    {
        var workspace = new TestWorkspace();
        string source, destination;
        Guid itemId;
        using (var setup = await TransferQueueTests.Harness.OpenAsync(workspace.Root))
        {
            source = setup.Source("killed.bin", 64 * 4096);
            destination = setup.Dest("killed.bin");
            itemId = (await setup.Queue.AddAsync(new(source, destination, OperationMode.Move))).Id;
        }
        var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));

        using (var child = StartChild(workspace.Name))
        {
            var ready = Path.Combine(workspace.Root, Ready);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!File.Exists(ready) && !child.HasExited && DateTime.UtcNow < deadline) await Task.Delay(50);
            if (!File.Exists(ready))
            {
                child.Kill(entireProcessTree: true);
                Assert.Fail("The child never reached the kill point: " + await child.StandardError.ReadToEndAsync());
            }
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }

        // Windows releases a killed process's file handles shortly after it exits.
        TransferQueueTests.Harness? opened = null;
        for (var attempt = 0; opened is null; attempt++)
        {
            try { opened = await TransferQueueTests.Harness.OpenAsync(workspace.Root); }
            catch (IOException) when (attempt < 50) { await Task.Delay(200); }
        }
        using var resumed = opened;
        var before = resumed.Queue.Items.Single();
        Assert.Equal(TransferState.Running, before.State);
        Assert.False(File.Exists(destination));
        await resumed.Queue.RunAsync();

        var done = resumed.Item(itemId);
        Assert.Equal(TransferState.Completed, done.State);
        Assert.Equal(before.OperationId, done.OperationId);
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination))));
        Assert.False(File.Exists(source));
        Assert.Empty(Directory.GetFiles(resumed.DestinationRoot, ".fo-partial-*"));
    }

    internal static async Task<int> RunChildAsync(string workspaceName)
    {
        try
        {
            var workspace = TestWorkspace.Open(workspaceName);
            using var harness = await TransferQueueTests.Harness.OpenAsync(workspace.Root);
            var chunks = 0;
            harness.Files.Fault = (point, _) =>
            {
                if (point != "chunk-written" || ++chunks != 3) return;
                File.WriteAllText(Path.Combine(workspace.Root, Ready), "ready");
                Thread.Sleep(Timeout.Infinite); // Wait here to be killed mid-copy.
            };
            await harness.Queue.RunAsync();
            return 65; // Reaching the end means the kill point was missed.
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"fixture.transfer_child.failed:{exception.GetType().Name}");
            return 66;
        }
    }

    private static Process StartChild(string workspaceName)
    {
        var dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", "dotnet.exe"));
        if (!File.Exists(dotnet)) throw new InvalidOperationException("fixture.child.runtime_missing");
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = ProcessInventorySession.FindCheckout()
        };
        start.ArgumentList.Add(typeof(TransferProcessKillTests).Assembly.Location);
        start.ArgumentList.Add("--fixture-transfer-child");
        start.ArgumentList.Add(workspaceName);
        return Process.Start(start) ?? throw new InvalidOperationException("fixture.child.start_failed");
    }
}
