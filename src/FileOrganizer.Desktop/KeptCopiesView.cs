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

/// <summary>The Kept copies page: lists kept older copies and puts one back; nothing here removes or overwrites a file.</summary>
internal sealed class KeptCopiesView : Grid, IDisposable
{
    private readonly KeptCopiesViewModel model;
    private readonly Button refresh = new() { Content = "Refresh" };
    private readonly Button openFolder = new() { Content = "Open folder", IsEnabled = false };
    private readonly Button restore = new() { Content = "Put back", IsEnabled = false };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly ListBox list = new() { SelectionMode = SelectionMode.Single };
    private bool disposed;

    public KeptCopiesView(KeptCopiesViewModel model)
    {
        this.model = model;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*");
        RowSpacing = 8;
        var tools = new WrapPanel();
        foreach (var button in new[] { refresh, restore, openFolder }) { button.Margin = new Thickness(0, 0, 8, 0); tools.Children.Add(button); }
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
        restore.Click += async (_, _) => { if (!disposed && list.SelectedItem is KeptCopy copy) await model.RestoreAsync(copy); };
        refresh.Click += async (_, _) => { if (!disposed) await model.RefreshAsync(); };
        openFolder.Click += (_, _) =>
        {
            if (list.SelectedItem is KeptCopy copy && File.Exists(copy.Path))
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + copy.Path }, UseShellExecute = false });
            }
        };
        list.SelectionChanged += (_, _) => Render();
        model.PropertyChanged += ModelChanged;
        Render();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) Render();
        else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed) return;
        if (!ReferenceEquals(list.ItemsSource, model.Copies)) list.ItemsSource = model.Copies;
        refresh.IsEnabled = !model.IsLoading && !model.IsRestoring;
        restore.IsEnabled = model.CanRestore(list.SelectedItem as KeptCopy);
        openFolder.IsEnabled = list.SelectedItem is KeptCopy;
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
