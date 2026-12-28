using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Engines;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>The My PC page (D-453): what the look counts, how the map adds up, what is noticed, and how the page behaves.</summary>
[SupportedOSPlatform("windows")]
public sealed class MyPcTests
{
    private const long Gb = 1L << 30;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static PcDrive Drive(string root = @"C:\", long total = 100 * Gb, long free = 40 * Gb, DriveHealth health = DriveHealth.Healthy) =>
        new(root, "", total, free, DriveKind.Ssd, health, root == @"C:\");

    private static StoragePart Part(StorageGroup group, string groupName, long bytes, string name = "x", string path = @"C:\x") => new(group, groupName, name, path, bytes, 1);

    private static StorageSnapshot Snapshot(bool finished, params StoragePart[] parts) => new(@"C:\", parts, 0, 0, 0, finished);

    private static void Write(string root, string path, int bytes)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
    }

    [Fact]
    public void LookSortsASystemDriveIntoPlainGroups()
    {
        var root = new TestWorkspace().Root;
        Write(root, "hiberfil.sys", 100);
        Write(root, "note.txt", 7);
        Write(root, @"Windows\System32\a.dll", 1000);
        Write(root, @"Program Files\App\app.exe", 2000);
        Write(root, @"Projects\One\deep\er\file.bin", 300);
        Write(root, @"Projects\readme.md", 30);
        Write(root, @"Users\me\AppData\Local\Temp\t.tmp", 400);
        Write(root, @"Users\me\.tool\cache.bin", 50);
        Write(root, @"Users\me\Documents\letter.docx", 60);
        Write(root, @"$Recycle.Bin\S-1\gone.txt", 5);

        var result = new WindowsStorageScanner().Scan(root, isSystem: true, null, CancellationToken.None);

        Assert.True(result.Finished);
        Assert.Equal(0, result.FoldersNotRead);
        long Sum(StorageGroup group) => result.Parts.Where(part => part.Group == group).Sum(part => part.Bytes);
        Assert.Equal(100, Sum(StorageGroup.SleepAndMemory));
        Assert.Equal(7, Sum(StorageGroup.LooseFiles));
        Assert.Equal(1000, Sum(StorageGroup.Windows));
        Assert.Equal(2000, Sum(StorageGroup.Programs));
        Assert.Equal(330, Sum(StorageGroup.Folder));
        Assert.Equal(450, Sum(StorageGroup.AppData));
        Assert.Equal(60, Sum(StorageGroup.Personal));
        Assert.Equal(5, Sum(StorageGroup.RecycleBin));
        Assert.Equal(300, result.Parts.Single(part => part.Name == "One").Bytes);
        Assert.EndsWith(@"\AppData\Local\Temp", result.Parts.Single(part => part.Name == "Temp").Path, StringComparison.Ordinal);
        Assert.Equal(10, result.Parts.Sum(part => part.Files));
    }

    [Fact]
    public void LookDoesNotFollowLinksAndCountsOnlineOnlyFilesApart()
    {
        var workspace = new TestWorkspace().Root;
        var root = Path.Combine(workspace, "drive");
        Write(root, @"Real\a.bin", 10);
        Write(workspace, @"elsewhere\big.bin", 5000);
        using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "Link")}\" \"{Path.Combine(workspace, "elsewhere")}\"") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            link.WaitForExit();
            Assert.Equal(0, link.ExitCode);
        }
        Write(root, @"Real\online.bin", 700);
        File.SetAttributes(Path.Combine(root, @"Real\online.bin"), FileAttributes.Offline);

        var result = new WindowsStorageScanner().Scan(root, isSystem: false, null, CancellationToken.None);

        Assert.Equal(10, result.Parts.Sum(part => part.Bytes));
        Assert.Equal(700, result.OnlineOnlyBytes);
        Assert.Equal(1, result.OnlineOnlyFiles);
    }

    [Fact]
    public void LookChangesNothingAndStopsWhenAsked()
    {
        var root = new TestWorkspace().Root;
        for (var i = 0; i < 50; i++) Write(root, $@"Folder{i}\file.txt", i);
        var before = Listing();
        var scanner = new WindowsStorageScanner();
        scanner.Scan(root, false, null, CancellationToken.None);
        Assert.Equal(before, Listing());
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => scanner.Scan(root, false, null, stopped.Token));

        // Asks each item itself: the date in a folder listing is brought up to date late by Windows.
        string[] Listing() => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => $"{path}|{File.GetAttributes(path)}|{File.GetLastWriteTimeUtc(path):O}|{(File.Exists(path) ? new FileInfo(path).Length : 0)}").Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void MissingFolderIsReportedAsNotRead()
    {
        var result = new WindowsStorageScanner().Scan(Path.Combine(new TestWorkspace().Root, "gone"), false, null, CancellationToken.None);
        Assert.Equal(1, result.FoldersNotRead);
        Assert.Empty(result.Parts);
    }

    [Fact]
    public void MapAddsUpToTheDriveAndNamesWhatIsNotCountedYet()
    {
        var parts = new[] { Part(StorageGroup.Windows, "Windows", 20 * Gb), Part(StorageGroup.Folder, "Games", 10 * Gb) };
        var early = StorageMap.Build(Drive(), Snapshot(false, parts));
        Assert.Equal(100 * Gb, early.Sum(block => block.Bytes));
        Assert.Equal(30 * Gb, early.Single(block => block.Kind == BlockKind.NotMeasured).Bytes);
        Assert.Equal("Not counted yet", early.Single(block => block.Kind == BlockKind.NotMeasured).Name);
        Assert.Equal("Not measured", StorageMap.Build(Drive(), Snapshot(true, parts)).Single(block => block.Kind == BlockKind.NotMeasured).Name);
        Assert.Equal(["Free space", "Not counted yet", "Windows", "Games"], early.Select(block => block.Name));
    }

    [Fact]
    public void MapTakesDoubleCountedBytesOffWindowsFirst()
    {
        var blocks = StorageMap.Build(Drive(), Snapshot(true, Part(StorageGroup.Windows, "Windows", 50 * Gb), Part(StorageGroup.Folder, "Games", 30 * Gb)));
        Assert.Equal(30 * Gb, blocks.Single(block => block.Name == "Windows").Bytes);
        Assert.Equal(30 * Gb, blocks.Single(block => block.Name == "Games").Bytes);
        Assert.Equal(100 * Gb, blocks.Sum(block => block.Bytes));
    }

    [Fact]
    public void MapGathersSmallFoldersIntoOne()
    {
        var parts = Enumerable.Range(1, 8).Select(i => Part(StorageGroup.Folder, "F" + i, i * Gb, "sub", $@"C:\F{i}\sub")).ToArray();
        var blocks = StorageMap.Build(Drive(), Snapshot(true, parts));
        Assert.Equal(StorageMap.MaximumFolders, blocks.Count(block => block.Name.StartsWith('F') && block.Kind == BlockKind.Group));
        var other = blocks.Single(block => block.Name == "Other folders");
        Assert.Equal(6 * Gb, other.Bytes);
        Assert.Equal([@"C:\F3", @"C:\F2", @"C:\F1"], other.Parts.Select(part => part.Path));
    }

    [Fact]
    public void AFolderNamedLikeAGroupKeepsItsOwnBlock()
    {
        var blocks = StorageMap.Build(Drive(), Snapshot(true, [Part(StorageGroup.Programs, "Programs", 20 * Gb), Part(StorageGroup.Folder, "Programs", 10 * Gb),
            Part(StorageGroup.Folder, "Other folders", 9 * Gb), Part(StorageGroup.Folder, "a", Gb), Part(StorageGroup.Folder, "b", Gb)]));
        Assert.Equal(2, blocks.Count(block => block.Name == "Programs"));
        Assert.Equal(blocks.Count, blocks.Select(block => block.Key).Distinct().Count());
    }

    [Theory]
    [InlineData(700, 450)]
    [InlineData(300, 900)]
    public void TreemapAreasMatchTheSizesAndStayInside(double width, double height)
    {
        double[] weights = [180, 72, 62, 55, 52, 35, 19, 1];
        var rects = Treemap.Layout(weights, width, height);
        Assert.Equal(weights.Length, rects.Count);
        for (var i = 0; i < weights.Length; i++)
        {
            Assert.Equal(weights[i] / weights.Sum(), rects[i].Width * rects[i].Height / (width * height), 6);
            Assert.True(rects[i].X >= -0.001 && rects[i].Y >= -0.001 && rects[i].X + rects[i].Width <= width + 0.001 && rects[i].Y + rects[i].Height <= height + 0.001);
        }
        Assert.Empty(Treemap.Layout([], width, height));
        Assert.Equal(2, Treemap.Layout([2, 1], 0, 0).Count);
    }

    [Fact]
    public void NotesSayWhatWasFoundInOrderOfImportance()
    {
        UserFolder Folder(UserFolderKind kind, bool online, int documents, int other = 0) =>
            new(kind, @"C:\p", online, new Dictionary<LooseFileType, int> { [LooseFileType.Document] = documents, [LooseFileType.Other] = other });
        var snapshot = Snapshot(true, Part(StorageGroup.SleepAndMemory, "Sleep and memory files", 25 * Gb, "hiberfil.sys"),
            Part(StorageGroup.RecycleBin, "Recycle Bin", 2 * Gb), Part(StorageGroup.AppData, "App data", 30 * Gb, "Temp", @"C:\Users\me\AppData\Local\Temp")) with { OnlineOnlyBytes = 1200 * Gb };
        var notes = StorageNotes.From([Drive(free: 10 * Gb), Drive(@"D:\", 500 * Gb, 300 * Gb, DriveHealth.Failing)],
            [Folder(UserFolderKind.Desktop, true, 25), Folder(UserFolderKind.Desktop, false, 9), Folder(UserFolderKind.Downloads, false, 61, 101), Folder(UserFolderKind.Pictures, true, 3)],
            [snapshot], bytes => bytes / Gb + " GB", Invariant);

        Assert.Equal(["Drive D may be failing", "Drive C is almost full", "The sleep file takes 25 GB on drive C", "Temporary files take 30 GB on drive C",
            "The Recycle Bin on drive C holds 2 GB", "You have two Desktops", "Downloads has 162 loose files", "1200 GB is only online"], notes.Select(note => note.Title));
        Assert.Contains("Drive D has 300 GB free", notes[1].Text, StringComparison.Ordinal);
        Assert.Contains("25 files in OneDrive, 9 files on this PC", notes[5].Text, StringComparison.Ordinal);
        Assert.Equal("Not in any subfolder: 61 documents, 101 more.", notes[6].Text);
    }

    [Fact]
    public void ATidyPcSaysSoOnlyAfterTheLookIsDone()
    {
        Assert.Empty(StorageNotes.From([Drive()], [], [], _ => "", Invariant));
        Assert.Equal(NoteLevel.Good, Assert.Single(StorageNotes.From([Drive()], [], [Snapshot(true)], _ => "", Invariant)).Level);
    }

    [Fact]
    public void PersonalFoldersCountLooseFilesAndFindTheSecondDesktop()
    {
        var root = new TestWorkspace().Root;
        var profile = Path.Combine(root, "me");
        var cloud = Path.Combine(profile, "OneDrive");
        Write(profile, @"Desktop\old.pdf", 1);
        Write(cloud, @"Desktop\a.PNG", 1);
        Write(cloud, @"Desktop\App.lnk", 1);
        Write(cloud, @"Desktop\desktop.ini", 1);
        File.SetAttributes(Path.Combine(cloud, @"Desktop\desktop.ini"), FileAttributes.Hidden);
        Write(cloud, @"Desktop\Folder\inside.txt", 1);

        var folders = WindowsUserFolderSource.Read(profile, cloud, [(UserFolderKind.Desktop, Path.Combine(cloud, "Desktop")), (UserFolderKind.Pictures, "")]);

        Assert.Equal([(true, 1), (false, 1)], folders.Select(folder => (folder.InOneDrive, folder.LooseCount)));
        Assert.Equal(LooseFileType.Picture, Assert.Single(folders[0].Loose).Key);
    }

    [Fact]
    public void ThisPcReportsItsSystemDriveWithoutAdminRights()
    {
        var system = Assert.Single(new WindowsPcDriveSource().Current(), drive => drive.IsSystem);
        Assert.True(system.TotalBytes > 0 && system.FreeBytes >= 0 && system.PercentFull is >= 0 and <= 100);
        Assert.Equal(1, system.Letter.Length);
    }

    private sealed class Drives(params PcDrive[] drives) : IPcDriveSource
    {
        public bool Fails;
        public IReadOnlyList<PcDrive> Current() => Fails ? throw new IOException() : drives;
    }

    private sealed class NoFolders : IUserFolderSource
    {
        public int Reads;
        public IReadOnlyList<UserFolder> Current() { Reads++; return []; }
    }

    private sealed class FakeScanner : IStorageScanner
    {
        public readonly List<string> Scanned = [];
        public Func<string, CancellationToken, StorageSnapshot> Result = (root, _) => new(root, [Part(StorageGroup.Folder, "Games", 30 * Gb)], 0, 0, 0, true);
        public StorageSnapshot Scan(string root, bool isSystem, Action<StorageSnapshot>? progress, CancellationToken token)
        {
            lock (Scanned) Scanned.Add(root);
            return Result(root, token);
        }
    }

    [Fact]
    public async Task PageLooksAtTheSystemDriveFirstAndEachOtherDriveOnce()
    {
        var scanner = new FakeScanner();
        var other = Drive(@"D:\");
        await using var model = new MyPcViewModel(new Drives(Drive(), other), new NoFolders(), scanner);
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.Equal("What fills drive C", model.MapTitle);
        model.Open(model.Blocks.Single(block => block.Name == "Games").Key);
        Assert.Equal("Games on drive C", model.MapTitle);
        await model.SelectAsync(other).WaitAsync(Deadline);
        Assert.Null(model.Inside);
        await model.SelectAsync(model.Drives[0]).WaitAsync(Deadline);
        Assert.Equal([@"C:\", @"D:\"], scanner.Scanned);
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.Equal(3, scanner.Scanned.Count);
        Assert.False(model.IsChecking);
        Assert.NotNull(model.CheckedAt);
    }

    [Fact]
    public async Task TestRunsNeverLookThroughFiles()
    {
        var folders = new NoFolders();
        await using var model = new MyPcViewModel(new Drives(Drive()), folders, null);
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.Single(model.Drives);
        Assert.Empty(model.Blocks);
        Assert.Empty(model.Notes);
        Assert.Equal(0, folders.Reads);
    }

    [Fact]
    public async Task ProblemsAreShownAndCheckAgainRecovers()
    {
        var drives = new Drives(Drive()) { Fails = true };
        var scanner = new FakeScanner();
        await using var model = new MyPcViewModel(drives, new NoFolders(), scanner);
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.Contains("could not be read", model.StatusText, StringComparison.Ordinal);
        drives.Fails = false;
        var good = scanner.Result;
        scanner.Result = (_, _) => throw new IOException();
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.Contains("could not be looked through", model.StatusText, StringComparison.Ordinal);
        scanner.Result = good;
        await model.CheckAsync().WaitAsync(Deadline);
        Assert.StartsWith("Checked at", model.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingStopsARunningLook()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new FakeScanner
        {
            Result = (_, token) => { entered.SetResult(); token.WaitHandle.WaitOne(); throw new OperationCanceledException(token); },
        };
        var model = new MyPcViewModel(new Drives(Drive()), new NoFolders(), scanner);
        var check = model.CheckAsync();
        await entered.Task.WaitAsync(Deadline);
        Assert.True(model.IsChecking);
        await model.DisposeAsync().AsTask().WaitAsync(Deadline);
        await check.WaitAsync(Deadline);
    }
}
