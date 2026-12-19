using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace FileOrganizer.Desktop;

/// <summary>
/// One File Organizer per profile. The running copy listens on a named pipe only this Windows user can
/// open; a second launch asks it to show its window and then exits. The only message is one byte
/// ("show"), so nothing else can be asked of the running copy through it.
/// </summary>
internal sealed class SingleInstance : IAsyncDisposable
{
    private const byte ShowRequest = 1;
    private readonly string name;
    private readonly Action show;
    private readonly CancellationTokenSource stop = new();
    private Task loop = Task.CompletedTask;

    private SingleInstance(string name, Action show)
    {
        this.name = name;
        this.show = show;
    }

    /// <summary>The pipe name for a profile folder. The folder itself is not exposed, only a hash of it.</summary>
    public static string PipeName(string profileRoot)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profileRoot).ToUpperInvariant()));
        return "LimitedUnderground.FileOrganizer." + Convert.ToHexString(hash, 0, 12);
    }

    /// <summary>Asks a running copy to show its window. Returns false when none answers in time.</summary>
    public static bool TryShowRunning(string pipeName, TimeSpan timeout)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            client.WriteByte(ShowRequest);
            client.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Starts listening. <paramref name="show"/> runs on a pipe thread for each show request.</summary>
    public static SingleInstance Listen(string pipeName, Action show)
    {
        var instance = new SingleInstance(pipeName, show);
        instance.loop = instance.LoopAsync();
        return instance;
    }

    private async Task LoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop.Token);
                var buffer = new byte[1];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                if (await server.ReadAsync(buffer, timeout.Token) == 1 && buffer[0] == ShowRequest) show();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A broken or slow connection is dropped; listening goes on. A pipe name already taken
                // (another copy won a race) also lands here, so wait before trying again.
                try { await Task.Delay(TimeSpan.FromSeconds(1), stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await loop; }
        catch (OperationCanceledException) { }
        stop.Dispose();
    }
}
