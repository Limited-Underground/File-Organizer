using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace FileOrganizer.Desktop;

/// <summary>The Kept copies page: lists kept older copies, puts one back, or moves chosen ones to the Recycle Bin.</summary>
internal sealed class KeptCopiesView : Grid, IDisposable
{
    private readonly KeptCopiesViewModel model;
    private readonly Button refresh = new() { Content = "Refresh" };
    private readonly Button openFolder = new() { Content = "Open folder", IsEnabled = false };
    private readonly Button restore = new() { Content = "Put back", IsEnabled = false };
    private readonly Button selectAll = new() { Content = "Select all", IsEnabled = false };
    private readonly Button clean = new() { Content = "Move to Recycle Bin", IsEnabled = false };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly ListBox list = new() { SelectionMode = SelectionMode.Multiple };
    private bool disposed;

    public KeptCopiesView(KeptCopiesViewModel model)
    {
        this.model = model;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*");
        RowSpacing = 8;
        var tools = new WrapPanel();
        foreach (var button in new[] { refresh, restore, openFolder, selectAll, clean }) { button.Margin = new Thickness(0, 0, 8, 0); tools.Children.Add(button); }
        Children.Add(tools);
        Children.Add(summary); SetRow(summary, 1);
        Children.Add(message); SetRow(message, 2);
        list.ItemTemplate = new FuncDataTemplate<KeptCopy>((copy, _) => copy is null ? new TextBlock() : new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = copy.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock
                {
                    Text = KeptCopiesViewModel.Details(copy), FontSize = 11, Foreground = Brushes.LightGray,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        });
        list.ContainerPrepared += (_, args) =>
        {
            if (args.Container.DataContext is KeptCopy copy)
                AutomationProperties.SetName(args.Container, $"{copy.Name}, {KeptCopiesViewModel.Details(copy)}");
        };
        Children.Add(list); SetRow(list, 3);
        AutomationProperties.SetName(refresh, "Refresh kept copies");
        AutomationProperties.SetName(openFolder, "Open the folder of the selected kept copy");
        AutomationProperties.SetName(summary, "Kept copies summary");
        AutomationProperties.SetName(message, "Kept copies message");
        AutomationProperties.SetName(list, "Kept copies");
        ToolTip.SetTip(openFolder, "Shows the selected kept copy in File Explorer.");
        AutomationProperties.SetName(restore, "Put the selected kept copy back where it came from");
        ToolTip.SetTip(restore, "Copies the kept copy back to where it came from, checked against the kept copy. A file already there is never overwritten: it waits on the Transfers page. The kept copy stays here.");
        restore.Click += async (_, _) => { if (!disposed && Only() is { } copy) await model.RestoreAsync(copy); };
        AutomationProperties.SetName(selectAll, "Select all kept copies");
        AutomationProperties.SetName(clean, "Move the selected kept copies to the Recycle Bin");
        ToolTip.SetTip(clean, "Moves the selected kept copies to the Windows Recycle Bin, where you can get them back. Nothing is deleted permanently: a copy that cannot go to the bin stays here.");
        selectAll.Click += (_, _) => list.SelectAll();
        clean.Click += async (_, _) =>
        {
            var chosen = Selected();
            if (disposed || !model.CanClean(chosen.Length) || TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await new RecycleDialog(KeptCopiesViewModel.ConfirmText(chosen)).ShowDialog<bool?>(owner) == true && !disposed)
                await model.CleanAsync(chosen);
        };
        refresh.Click += async (_, _) => { if (!disposed) await model.RefreshAsync(); };
        openFolder.Click += (_, _) =>
        {
            if (Only() is { } copy && File.Exists(copy.Path))
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + copy.Path }, UseShellExecute = false });
            }
        };
        list.SelectionChanged += (_, _) => Render();
        model.PropertyChanged += ModelChanged;
        Render();
    }

    private KeptCopy[] Selected() => list.SelectedItems?.OfType<KeptCopy>().ToArray() ?? [];

    /// <summary>The selected copy when exactly one is selected.</summary>
    private KeptCopy? Only() => Selected() is [var copy] ? copy : null;

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) Render();
        else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed) return;
        if (!ReferenceEquals(list.ItemsSource, model.Copies)) list.ItemsSource = model.Copies;
        refresh.IsEnabled = !model.IsBusy;
        var selected = list.SelectedItems?.Count ?? 0;
        selectAll.IsEnabled = !model.IsBusy && model.Copies.Count > 0;
        clean.IsEnabled = model.CanClean(selected);
        restore.IsEnabled = model.CanRestore(Only());
        openFolder.IsEnabled = selected == 1;
        summary.Text = model.Summary;
        message.Text = model.Message;
        message.IsVisible = model.Message.Length > 0;
        message.Foreground = model.MessageIsProblem ? Brushes.LightSalmon : Brushes.WhiteSmoke;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= ModelChanged;
    }
}

/// <summary>Asks before kept copies go to the Recycle Bin. Cancel is the safe default.</summary>
internal sealed class RecycleDialog : Window
{
    public RecycleDialog(string question)
    {
        Title = "Move to the Recycle Bin?";
        Width = 460; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#1F2937"));
        Foreground = Brushes.WhiteSmoke;
        var cancel = new Button { Content = "Cancel", IsDefault = true, IsCancel = true };
        var move = new Button { Content = "Move to Recycle Bin" };
        AutomationProperties.SetName(cancel, "Cancel");
        AutomationProperties.SetName(move, "Move to Recycle Bin");
        cancel.Click += (_, _) => Close(false);
        move.Click += (_, _) => Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(move);
        buttons.Children.Add(cancel);
        var body = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = question });
        body.Children.Add(buttons);
        Content = body;
    }
}
