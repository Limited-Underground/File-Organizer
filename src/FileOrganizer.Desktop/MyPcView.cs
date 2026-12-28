using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>The My PC page: a card per drive, a map of what fills the chosen one, and "What I noticed".</summary>
internal sealed class MyPcView : Grid, IDisposable
{
    private const int FoldersShown = 12;
    private readonly MyPcViewModel model;
    private readonly UniformGrid cards = new() { Rows = 1 };
    private readonly TextBlock mapTitle = Heading("");
    private readonly Button back = Palette.Link("Back to the whole drive");
    private readonly TextBlock hint = new() { Foreground = Palette.Soft, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly TreemapPanel map = new();
    private readonly StackPanel inside = new() { Spacing = 12, Margin = new Thickness(0, 0, 14, 0) };
    private readonly ScrollViewer insideScroll;
    private readonly TextBlock empty = new() { Foreground = Palette.Soft, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel notes = new() { Spacing = 14, Margin = new Thickness(0, 0, 14, 0) };
    private readonly Dictionary<string, Button> blockButtons = [];
    private IReadOnlyList<PcDrive>? shownDrives;
    private PcDrive? shownSelection;
    private IReadOnlyList<StorageNote> shownNotes = [];
    private string? shownInside;
    private bool disposed;

    public MyPcView(MyPcViewModel model)
    {
        this.model = model;
        RowDefinitions = new RowDefinitions("Auto,*");
        RowSpacing = 18;
        Children.Add(cards);

        insideScroll = new ScrollViewer { Content = inside, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var mapHead = new DockPanel { Margin = new Thickness(0, 0, 0, 12), MinHeight = 30 };
        DockPanel.SetDock(back, Dock.Right); DockPanel.SetDock(hint, Dock.Right);
        mapHead.Children.Add(back); mapHead.Children.Add(hint); mapHead.Children.Add(mapTitle);
        var mapBody = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        mapBody.Children.Add(mapHead);
        foreach (Control control in new Control[] { map, insideScroll, empty }) { SetRow(control, 1); mapBody.Children.Add(control); }

        var noteHead = Heading("What I noticed");
        noteHead.Margin = new Thickness(0, 4, 0, 16);
        var noteBody = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        noteBody.Children.Add(noteHead);
        var noteScroll = new ScrollViewer { Content = notes, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        SetRow(noteScroll, 1); noteBody.Children.Add(noteScroll);

        var lower = new Grid { ColumnDefinitions = new ColumnDefinitions("16*,9*"), ColumnSpacing = 18 };
        lower.Children.Add(Panel(mapBody));
        var notePanel = Panel(noteBody);
        SetColumn(notePanel, 1); lower.Children.Add(notePanel);
        SetRow(lower, 1); Children.Add(lower);

        AutomationProperties.SetName(back, "Back to the whole drive");
        AutomationProperties.SetName(notes, "What I noticed");
        back.Click += (_, _) => model.Open(null);
        model.PropertyChanged += ModelChanged;
        Render();
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 17, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private static Border Panel(Control child) => new() { Background = Palette.Panel, CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 14, 20, 20), Child = child };

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) Render();
        else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed) return;
        if (!ReferenceEquals(shownDrives, model.Drives) || shownSelection != model.Selected)
        {
            shownDrives = model.Drives;
            shownSelection = model.Selected;
            var focused = cards.Children.OfType<Button>().FirstOrDefault(card => card.IsFocused)?.Tag;
            cards.Children.Clear();
            foreach (var drive in model.Drives) cards.Children.Add(Card(drive));
            cards.Columns = Math.Max(1, model.Drives.Count);
            cards.Children.OfType<Button>().FirstOrDefault(card => card.Tag is string root && root.Equals(focused))?.Focus();
        }

        mapTitle.Text = model.MapTitle;
        var open = model.Inside;
        back.IsVisible = open is not null;
        insideScroll.IsVisible = open is not null;
        map.IsVisible = open is null && model.Blocks.Count > 0;
        hint.IsVisible = map.IsVisible;
        hint.Text = "Click a block to look inside";
        empty.IsVisible = open is null && model.Blocks.Count == 0;
        empty.Text = model.IsChecking ? "Looking at your drive…" : model.Drives.Count == 0 && model.HasStarted ? "No drives were found." : "Nothing to show yet.";
        RenderMap();
        // The list is not rebuilt while counting goes on, so a click or the keyboard focus is never lost.
        var wanted = open is null ? null : $"{model.Selected?.Root}{open.Key}{model.IsComplete}{model.CheckedAt:O}";
        if (wanted is not null && wanted != shownInside) RenderInside(open!);
        shownInside = wanted;
        if (!shownNotes.SequenceEqual(model.Notes) || notes.Children.Count == 0)
        {
            shownNotes = model.Notes;
            notes.Children.Clear();
            foreach (var note in model.Notes) notes.Children.Add(Note(note));
            if (model.Notes.Count == 0) notes.Children.Add(new TextBlock { Text = model.IsChecking ? "Still looking…" : "Nothing yet.", Foreground = Palette.Soft });
        }
    }

    private Button Card(PcDrive drive)
    {
        var color = drive.PercentFull >= StorageNotes.FullPercent ? Palette.Coral : drive.PercentFull >= 75 ? Palette.Yellow : Palette.Teal;
        var (health, healthColor) = drive.Health switch
        {
            DriveHealth.Healthy => ("● Healthy", Palette.Teal),
            DriveHealth.Warning or DriveHealth.Failing => ("● May be failing", Palette.Coral),
            _ => ("", Palette.Soft),
        };
        var label = drive.Label.Length > 0 ? drive.Label : drive.IsSystem ? "Windows" : "";
        var disk = drive.Kind switch
        {
            DriveKind.Ssd => "Fast drive (SSD). Fragmentation is not a problem.",
            DriveKind.Spinning => "Spinning drive. Windows normally defragments it by itself.",
            _ => "",
        };
        var name = new TextBlock { FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines!.Add(new Avalonia.Controls.Documents.Run("Drive " + drive.Letter) { FontWeight = FontWeight.SemiBold });
        name.Inlines.Add(new Avalonia.Controls.Documents.Run("  " + label) { Foreground = Palette.Soft });
        var used = Math.Clamp(drive.PercentFull, 0, 100);
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions($"{used}*,{100 - used}*") };
        bar.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(6) });
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(Ends(name, new TextBlock { Text = health, Foreground = healthColor, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }));
        body.Children.Add(Ends(new TextBlock { Text = $"{drive.PercentFull}% full", FontSize = 34, FontWeight = FontWeight.SemiBold, Foreground = color },
            new TextBlock { Text = BackupReport.Size(drive.FreeBytes) + " free", FontSize = 18, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) }));
        body.Children.Add(new Border { Height = 12, CornerRadius = new CornerRadius(6), Background = Palette.Track, ClipToBounds = true, Child = bar });
        body.Children.Add(Ends(new TextBlock { Text = disk, Foreground = Palette.Soft, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = $"{BackupReport.Size(drive.UsedBytes)} of {BackupReport.Size(drive.TotalBytes)} used", Foreground = Palette.Soft, FontSize = 13 }));
        var selected = drive == model.Selected;
        var card = Palette.Flat(new Button
        {
            Content = body, Tag = drive.Root, CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 14),
            Margin = new Thickness(cards.Children.Count == 0 ? 0 : 9, 0, cards.Children.Count == model.Drives.Count - 1 ? 0 : 9, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        }, Palette.Panel, Palette.Ink, Palette.PanelRaised);
        if (model.Drives.Count > 1)
        {
            card.BorderThickness = new Thickness(2);
            card.BorderBrush = selected ? Palette.Yellow : Palette.Panel;
            card.Resources["ButtonBorderBrushPointerOver"] = card.Resources["ButtonBorderBrushPressed"] = selected ? Palette.Yellow : Palette.PanelRaised;
        }
        AutomationProperties.SetName(card, $"Drive {drive.Letter} {label}, {drive.PercentFull}% full, {BackupReport.Size(drive.FreeBytes)} free. {disk} {health.TrimStart('●', ' ')}{(selected ? ", shown below" : "")}");
        card.Click += async (_, _) => { if (!disposed) await model.SelectAsync(drive); };
        return card;
    }

    private static Grid Ends(Control left, Control right)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        SetColumn(right, 1);
        row.Children.Add(left); row.Children.Add(right);
        return row;
    }

    private static (IBrush Back, IBrush Text) Colors(StorageBlock block, int folder) => block.Kind switch
    {
        BlockKind.Free => (Palette.Background, Palette.Soft),
        BlockKind.NotMeasured => (Palette.PanelRaised, Palette.Soft),
        _ => block.Group switch
        {
            StorageGroup.Windows => (Palette.Grey, Brushes.White),
            StorageGroup.Programs => (Palette.Teal, Dark),
            StorageGroup.AppData => (Palette.Lilac, Dark),
            StorageGroup.Personal => (Palette.Yellow, Dark),
            StorageGroup.SleepAndMemory => (Palette.Coral, Dark),
            StorageGroup.RecycleBin => (RecycleColor, Dark),
            _ => (FolderColors[folder % FolderColors.Length], Dark),
        },
    };

    private static readonly IBrush Dark = Palette.Brush("#0b1a22"), RecycleColor = Palette.Brush("#e59ac0");
    private static readonly IBrush[] FolderColors = [Palette.Sky, Palette.Brush("#8fd0ff"), Palette.Brush("#4f9be0"), Palette.Brush("#a9c7e8"), Palette.Brush("#7fb3c8"), Palette.Brush("#b9d3dc")];

    private void RenderMap()
    {
        var wanted = model.Blocks.Select(block => block.Key).ToHashSet();
        foreach (var gone in blockButtons.Keys.Where(key => !wanted.Contains(key)).ToArray())
        {
            map.Children.Remove(blockButtons[gone]);
            blockButtons.Remove(gone);
        }
        var folder = 0;
        foreach (var block in model.Blocks)
        {
            if (!blockButtons.TryGetValue(block.Key, out var button))
            {
                button = blockButtons[block.Key] = new Button
                {
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9), ClipToBounds = true,
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top,
                };
                var (key, opens) = (block.Key, block.Kind == BlockKind.Group);
                button.Click += (_, _) => { if (opens) model.Open(key); };
                map.Children.Add(button);
            }
            var (background, text) = Colors(block, folder);
            if (block.Kind == BlockKind.Group && block.Group is null or StorageGroup.Folder) folder++;
            Palette.Flat(button, background, text);
            if (block.Kind == BlockKind.Free) { button.BorderThickness = new Thickness(1); button.BorderBrush = Palette.Grey; }
            // Free space and what was not counted have nothing inside, so they are not a stop for the keyboard.
            button.IsHitTestVisible = button.Focusable = block.Kind == BlockKind.Group;
            var size = BackupReport.Size(block.Bytes);
            var small = block.Bytes < model.Selected!.TotalBytes / 20;
            button.Padding = small ? new Thickness(8, 6) : new Thickness(12, 9);
            button.FontSize = small ? 12 : 14;
            button.Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = block.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.WrapWithOverflow },
                    new TextBlock { Text = size },
                },
            };
            AutomationProperties.SetName(button, $"{block.Name}, {size}");
            ToolTip.SetTip(button, $"{block.Name}: {size}");
            TreemapPanel.SetWeight(button, block.Bytes);
        }
        map.InvalidateArrange();
    }

    private void RenderInside(StorageBlock block)
    {
        inside.Children.Clear();
        if (!model.IsComplete) inside.Children.Add(new TextBlock { Foreground = Palette.Soft, TextWrapping = TextWrapping.Wrap, Text = "Still counting. This list is brought up to date when the count is done." });
        var shown = block.Parts.Where(part => part.Bytes > 0).Take(FoldersShown).ToArray();
        var most = shown.Length == 0 ? 1 : shown[0].Bytes;
        foreach (var part in shown)
        {
            var open = Palette.Link("Open");
            AutomationProperties.SetName(open, "Open " + part.Name + " in File Explorer");
            open.Click += (_, _) => OpenFolder(part.Path);
            var share = Math.Clamp(100.0 * part.Bytes / most, 1, 100);
            var bar = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Create(CultureInfo.InvariantCulture, $"{share:0.#}*,{100 - share:0.#}*")) };
            bar.Children.Add(new Border { Background = Colors(block, 0).Back, CornerRadius = new CornerRadius(4) });
            var text = new StackPanel { Spacing = 5 };
            text.Children.Add(Ends(new TextBlock { Text = part.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, new TextBlock { Text = BackupReport.Size(part.Bytes) }));
            text.Children.Add(new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = Palette.Track, ClipToBounds = true, Child = bar });
            var row = Ends(text, open);
            ToolTip.SetTip(text, part.Path);
            inside.Children.Add(row);
        }
        var rest = block.Parts.Where(part => part.Bytes > 0).Skip(FoldersShown).ToArray();
        if (rest.Length > 0)
            inside.Children.Add(new TextBlock { Foreground = Palette.Soft, Text = $"And {rest.Length.ToString("N0", CultureInfo.CurrentCulture)} smaller, {BackupReport.Size(rest.Sum(part => part.Bytes))} together." });
        if (block.Group == StorageGroup.Windows)
            inside.Children.Add(new TextBlock { Foreground = Palette.Soft, TextWrapping = TextWrapping.Wrap, Text = "Windows keeps some files under two names, so these can add up to more than they really take. Leave this folder to Windows." });
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) { using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false }); }
            else if (File.Exists(path)) { using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + path }, UseShellExecute = false }); }
        }
        catch (Win32Exception) { }
    }

    private static Grid Note(StorageNote note)
    {
        var color = note.Level switch { NoteLevel.Important => Palette.Coral, NoteLevel.Tidy => Palette.Yellow, NoteLevel.Info => Palette.Sky, _ => Palette.Teal };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("5,*"), ColumnSpacing = 14 };
        row.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(2) });
        var text = new StackPanel { Spacing = 3, Margin = new Thickness(0, 2) };
        text.Children.Add(new TextBlock { Text = note.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = note.Text, Foreground = Palette.Soft, TextWrapping = TextWrapping.Wrap });
        SetColumn(text, 1); row.Children.Add(text);
        return row;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= ModelChanged;
    }
}

/// <summary>Gives each child an area that matches its weight.</summary>
internal sealed class TreemapPanel : Panel
{
    private const double Gap = 5;
    private static readonly AttachedProperty<double> WeightProperty = AvaloniaProperty.RegisterAttached<TreemapPanel, Control, double>("Weight");

    public static void SetWeight(Control control, double weight) => control.SetValue(WeightProperty, weight);

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 300 : availableSize.Height);
        foreach (var (child, rect) in Places(size)) child.Measure(rect.Size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (child, rect) in Places(finalSize))
        {
            if (!child.DesiredSize.NearlyEquals(rect.Size)) child.Measure(rect.Size);
            child.Arrange(rect);
        }
        return finalSize;
    }

    private IEnumerable<(Control Child, Rect Rect)> Places(Size size)
    {
        var order = Children.OrderByDescending(child => child.GetValue(WeightProperty)).ToArray();
        var rects = Treemap.Layout(order.Select(child => Math.Max(1, child.GetValue(WeightProperty))).ToArray(), size.Width + Gap, size.Height + Gap);
        return order.Zip(rects, (child, rect) => (child, new Rect(rect.X, rect.Y, Math.Max(0, rect.Width - Gap), Math.Max(0, rect.Height - Gap))));
    }
}
