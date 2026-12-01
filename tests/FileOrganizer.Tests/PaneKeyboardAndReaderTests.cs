using System.Diagnostics;
using Avalonia.Input;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using Xunit;

namespace FileOrganizer.Tests;

public sealed class PaneKeyboardAndReaderTests
{
    private static string Location(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pane-keys", name));

    [Theory]
    [InlineData(Key.Left, KeyModifiers.Alt, false, PaneCommand.Back)]
    [InlineData(Key.BrowserBack, KeyModifiers.None, false, PaneCommand.Back)]
    [InlineData(Key.Right, KeyModifiers.Alt, true, PaneCommand.Forward)]
    [InlineData(Key.Up, KeyModifiers.Alt, true, PaneCommand.Parent)]
    [InlineData(Key.Back, KeyModifiers.None, false, PaneCommand.Parent)]
    [InlineData(Key.Back, KeyModifiers.None, true, PaneCommand.None)]
    [InlineData(Key.F5, KeyModifiers.None, true, PaneCommand.Refresh)]
    [InlineData(Key.Escape, KeyModifiers.None, false, PaneCommand.Cancel)]
    [InlineData(Key.L, KeyModifiers.Control, false, PaneCommand.FocusAddress)]
    [InlineData(Key.D, KeyModifiers.Alt, false, PaneCommand.FocusAddress)]
    [InlineData(Key.Left, KeyModifiers.None, false, PaneCommand.None)]
    [InlineData(Key.Left, KeyModifiers.Control, true, PaneCommand.None)]
    [InlineData(Key.L, KeyModifiers.None, true, PaneCommand.None)]
    public void ShortcutsMapToPaneCommandsAndLeaveTextEditingAlone(Key key, KeyModifiers modifiers, bool editingText, object expected) =>
        Assert.Equal(expected, (object)PaneKeys.Map(key, modifiers, editingText));

    [Fact]
    public async Task RefreshReadsTheSameFolderKeepsHistoryAndDropsVanishedSelection()
    {
        var round = 0;
        var calls = new List<string>();
        var model = new PaneViewModel(new PaneState(Location("start")), (path, _) =>
        {
            calls.Add(path);
            round++;
            return Task.FromResult<IReadOnlyList<PaneEntry>>(round == 2
                ? [new("kept.txt", false, false, 1, null)]
                : [new("kept.txt", false, false, 1, null), new("gone.txt", false, false, 2, null)]);
        });
        await model.NavigateAsync(Location("next"));
        model.SetSelection(["kept.txt", "gone.txt"]);

        await model.RefreshAsync();

        Assert.Equal(new[] { Location("next"), Location("next") }, calls);
        Assert.Equal(Location("next"), model.Location);
        Assert.True(model.CanGoBack);
        Assert.False(model.CanGoForward);
        Assert.Equal(new[] { "kept.txt" }, model.Selection);
        Assert.Single(model.Rows);
    }

    [Fact]
    public async Task RefreshFailureKeepsTheLastListing()
    {
        var fail = false;
        var model = new PaneViewModel(new PaneState(Location("start")), (_, _) => fail
            ? throw new UnauthorizedAccessException()
            : Task.FromResult<IReadOnlyList<PaneEntry>>([new("a.txt", false, false, 1, null)]));
        await model.RefreshAsync();
        fail = true;
        await model.RefreshAsync();

        Assert.Contains("denied", model.Error);
        Assert.Single(model.Rows);
        Assert.True(model.HasListing);
    }

    [Fact]
    public async Task ReaderRejectsFilesMissingFoldersAndOversizedFolders()
    {
        var workspace = new TestWorkspace();
        var file = Path.Combine(workspace.Root, "plain.txt");
        await File.WriteAllTextAsync(file, "x");
        var crowded = Directory.CreateDirectory(Path.Combine(workspace.Root, "crowded")).FullName;
        for (var index = 0; index < 4; index++)
            await File.WriteAllTextAsync(Path.Combine(crowded, $"{index}.txt"), "x");

        var notFolder = await Assert.ThrowsAsync<PaneBrowseException>(() => LocalDirectoryReader.ReadAsync(file, CancellationToken.None));
        Assert.Contains("file", notFolder.Message);
        var missing = await Assert.ThrowsAnyAsync<IOException>(() =>
            LocalDirectoryReader.ReadAsync(Path.Combine(workspace.Root, "missing"), CancellationToken.None));
        Assert.True(missing is FileNotFoundException or DirectoryNotFoundException);
        var tooMany = await Assert.ThrowsAsync<PaneBrowseException>(() => LocalDirectoryReader.ReadAsync(crowded, 3, CancellationToken.None));
        Assert.Contains("more than", tooMany.Message);
        Assert.Equal(4, (await LocalDirectoryReader.ReadAsync(crowded, 4, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task ReaderShowsJunctionsAsLinksButRefusesToOpenThem()
    {
        if (!OperatingSystem.IsWindows()) return;
        var workspace = new TestWorkspace();
        var target = Directory.CreateDirectory(Path.Combine(workspace.Root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(target, "inside.txt"), "x");
        var junction = Path.Combine(workspace.Root, "junction");
        // Junctions need no special privilege on NTFS, unlike symbolic links.
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", junction, target])
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            await mklink.WaitForExitAsync();
            Assert.Equal(0, mklink.ExitCode);
        }

        var rows = await LocalDirectoryReader.ReadAsync(workspace.Root, CancellationToken.None);
        var link = Assert.Single(rows, row => row.Name == "junction");
        Assert.True(link.IsReparsePoint);
        Assert.Null(link.Length);
        var refused = await Assert.ThrowsAsync<PaneBrowseException>(() => LocalDirectoryReader.ReadAsync(junction, CancellationToken.None));
        Assert.Contains("Links", refused.Message);
        await Assert.ThrowsAsync<PaneBrowseException>(() =>
            LocalDirectoryReader.ReadAsync(Path.Combine(junction, "deeper"), CancellationToken.None));
        Directory.Delete(junction);
    }
}
