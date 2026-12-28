using System.ComponentModel;
using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// The My PC page: the drives at once, then what fills the chosen drive and what is worth noticing.
/// It only looks. All members are used on the UI thread; the looking happens in the background.
/// </summary>
/// <param name="scanner">Null in test runs with their own data folder: the drives are shown, but nobody's files are looked through.</param>
internal sealed class MyPcViewModel(IPcDriveSource driveSource, IUserFolderSource folderSource, IStorageScanner? scanner) : INotifyPropertyChanged, IAsyncDisposable
{
    private sealed class Look(string root)
    {
        public readonly string Root = root;
        public readonly CancellationTokenSource Stop = new();
        public StorageSnapshot? Snapshot;
    }

    private readonly Dictionary<string, Look> looks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> running = [];
    private IReadOnlyList<UserFolder> folders = [];
    private int round;
    private bool disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<PcDrive> Drives { get; private set; } = [];
    public PcDrive? Selected { get; private set; }
    public IReadOnlyList<StorageBlock> Blocks { get; private set; } = [];
    public IReadOnlyList<StorageNote> Notes { get; private set; } = [];
    public string? OpenBlock { get; private set; }
    public DateTime? CheckedAt { get; private set; }
    public string Problem { get; private set; } = string.Empty;
    public bool HasStarted { get; private set; }
    public bool IsChecking => running.Count > 0;

    /// <summary>The chosen drive has been looked through completely.</summary>
    public bool IsComplete => Selected is not null && looks.TryGetValue(Selected.Root, out var look) && look.Snapshot is { Finished: true };

    /// <summary>The block whose biggest folders are shown instead of the map, or null.</summary>
    public StorageBlock? Inside => OpenBlock is null ? null : Blocks.FirstOrDefault(block => block.Key == OpenBlock);

    public string MapTitle => Selected is null ? "What fills this drive" : Inside is { } inside
        ? $"{inside.Name} on drive {Selected.Letter}" : $"What fills drive {Selected.Letter}";

    public string StatusText => Problem.Length > 0 ? Problem
        : scanner is null && HasStarted ? "Test run: your files are not looked at"
        : IsChecking ? Selected is not null && looks.TryGetValue(Selected.Root, out var look) && look.Snapshot is { } snapshot
            ? $"Looking… {snapshot.Parts.Sum(part => part.Files).ToString("N0", CultureInfo.CurrentCulture)} files so far" : "Looking…"
        : CheckedAt is { } time ? "Checked at " + time.ToString("t", CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>Looks at everything afresh.</summary>
    public async Task CheckAsync()
    {
        if (disposed) return;
        HasStarted = true;
        Problem = string.Empty;
        foreach (var look in looks.Values) look.Stop.Cancel();
        looks.Clear();
        var mine = ++round;
        await Track(async () =>
        {
            try
            {
                var found = await Task.Run(driveSource.Current);
                if (disposed || mine != round) return;
                Drives = found;
                Selected = found.FirstOrDefault(drive => drive.Root == Selected?.Root) ?? found.FirstOrDefault(drive => drive.IsSystem) ?? found.FirstOrDefault();
                Update();
                if (scanner is null) return;
                var personal = await Task.Run(folderSource.Current);
                if (disposed || mine != round) return;
                folders = personal;
                Update();
            }
            catch (Exception ex)
            {
                if (!disposed && mine == round) Problem = $"The drives could not be read ({ex.GetType().Name}).";
                return;
            }
            if (Selected is not null) await LookAsync(Selected);
        });
    }

    /// <summary>Shows another drive, and looks through it when that has not been done yet.</summary>
    public async Task SelectAsync(PcDrive drive)
    {
        if (disposed) return;
        Selected = drive;
        OpenBlock = null;
        Update();
        if (scanner is not null && !looks.ContainsKey(drive.Root)) await Track(() => LookAsync(drive));
    }

    public void Open(string? block)
    {
        OpenBlock = block;
        Update();
    }

    private async Task LookAsync(PcDrive drive)
    {
        if (scanner is null || looks.ContainsKey(drive.Root)) return;
        var look = looks[drive.Root] = new Look(drive.Root);
        bool Current() => !disposed && looks.TryGetValue(look.Root, out var now) && now == look;
        var progress = new Progress<StorageSnapshot>(snapshot =>
        {
            if (!Current() || look.Snapshot is { Finished: true }) return;
            look.Snapshot = snapshot;
            Update();
        });
        try
        {
            var result = await Task.Run(() => scanner.Scan(drive.Root, drive.IsSystem, ((IProgress<StorageSnapshot>)progress).Report, look.Stop.Token));
            if (!Current()) return;
            look.Snapshot = result;
            CheckedAt = DateTime.Now;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            looks.Remove(look.Root);
            Problem = $"Drive {drive.Letter} could not be looked through ({ex.GetType().Name}).";
        }
    }

    private async Task Track(Func<Task> work)
    {
        var task = work();
        running.Add(task);
        Update();
        try { await task; }
        finally
        {
            running.Remove(task);
            Update();
        }
    }

    private void Update()
    {
        if (disposed) return;
        Blocks = Selected is not null && looks.TryGetValue(Selected.Root, out var look) && look.Snapshot is { } snapshot
            ? StorageMap.Build(Selected, snapshot) : [];
        // Notes about the drives come at once; those that need a finished look follow when it is done.
        Notes = scanner is null ? [] : StorageNotes.From(Drives, folders, looks.Values.Select(item => item.Snapshot).OfType<StorageSnapshot>().Where(item => item.Finished).ToArray(),
            bytes => BackupReport.Size(bytes));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        foreach (var look in looks.Values) look.Stop.Cancel();
        // A read that Windows never answers must not keep the app open. It only looks, so it can be left behind.
        try { await Task.WhenAll(running.ToArray()).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { }
    }
}
