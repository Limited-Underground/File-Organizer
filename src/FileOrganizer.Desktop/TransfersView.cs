using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace FileOrganizer.Desktop;

/// <summary>The Transfers page: waiting copies and moves from the Files page, with a choice for each.</summary>
internal sealed class TransfersView : Grid, IDisposable
{
    private readonly TransfersViewModel model;
    private readonly Button refresh = new() { Content = "Refresh" };
    private readonly Button skip = new() { Content = "Skip" };
    private readonly Button keepBoth = new() { Content = "Keep both" };
    private readonly Button replace = new() { Content = "Replace" };
    private readonly Button retry = new() { Content = "Retry" };
    private readonly Button resume = new() { Content = "Continue" };
    private readonly Button remove = new() { Content = "Remove from list" };
    private readonly Button pause = new() { Content = "Pause" };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock progressText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 6 };
    private readonly ListBox list = new() { SelectionMode = SelectionMode.Multiple };
    private bool disposed;

    public TransfersView(TransfersViewModel model)
    {
        this.model = model;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*");
        RowSpacing = 8;
        var tools = new WrapPanel();
        foreach (var button in new[] { refresh, skip, keepBoth, replace, retry, resume, remove, pause })
        {
            button.Margin = new Thickness(0, 0, 8, 8);
            tools.Children.Add(button);
        }
        Children.Add(tools);
        Children.Add(summary); SetRow(summary, 1);
        Children.Add(progressText); SetRow(progressText, 2);
        Children.Add(progress); SetRow(progress, 3);
        Children.Add(message); SetRow(message, 4);
        list.ItemTemplate = new FuncDataTemplate<WaitingTransfer>((item, _) => item is null ? new TextBlock() : new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock
                {
                    Text = TransfersViewModel.Details(item), FontSize = 11, Foreground = Brushes.LightGray,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        });
        list.ContainerPrepared += (_, args) =>
        {
            if (args.Container.DataContext is WaitingTransfer item)
                AutomationProperties.SetName(args.Container, $"{item.Name}, {TransfersViewModel.Details(item)}");
        };
        Children.Add(list); SetRow(list, 5);

        AutomationProperties.SetName(refresh, "Refresh transfers");
        AutomationProperties.SetName(skip, "Skip the selected files");
        AutomationProperties.SetName(keepBoth, "Keep both: copy the selected files under a new name");
        AutomationProperties.SetName(replace, "Replace the existing files; the earlier ones are kept");
        AutomationProperties.SetName(retry, "Retry the selected files");
        AutomationProperties.SetName(resume, "Continue the selected paused files");
        AutomationProperties.SetName(remove, "Remove the selected files from the list");
        AutomationProperties.SetName(pause, "Pause");
        AutomationProperties.SetName(summary, "Transfers summary");
        AutomationProperties.SetName(message, "Transfers message");
        AutomationProperties.SetName(progressText, "Transfer progress");
        AutomationProperties.SetName(list, "Waiting transfers");
        ToolTip.SetTip(skip, "Leaves the file that is already there, and the selected file, as they are.");
        ToolTip.SetTip(keepBoth, "Copies or moves the file next to the existing one under a new name, such as \"report (2).txt\".");
        ToolTip.SetTip(replace, "Puts the new file in place. The file it replaces is kept in the hidden .file-organizer-retained folder.");
        ToolTip.SetTip(remove, "Takes the selected files off this list. No file is deleted or changed.");
        ToolTip.SetTip(pause, "Stops after the current part of the file. Paused files stay here; press Continue to go on.");

        refresh.Click += async (_, _) => { if (!disposed) await model.RefreshAsync(); };
        skip.Click += async (_, _) => await Act(TransferAction.Skip);
        keepBoth.Click += async (_, _) => await Act(TransferAction.KeepBoth);
        replace.Click += async (_, _) => await Act(TransferAction.Replace);
        retry.Click += async (_, _) => await Act(TransferAction.Retry);
        resume.Click += async (_, _) => await Act(TransferAction.Continue);
        remove.Click += async (_, _) => await Act(TransferAction.Remove);
        pause.Click += (_, _) => model.Pause();
        list.SelectionChanged += (_, _) => Render();
        model.PropertyChanged += ModelChanged;
        Render();
    }

    private IReadOnlyList<WaitingTransfer> Selected => list.SelectedItems?.OfType<WaitingTransfer>().ToArray() ?? [];

    private Task Act(TransferAction action) => disposed ? Task.CompletedTask : model.ActAsync(action, Selected);

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) Render();
        else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed) return;
        if (!ReferenceEquals(list.ItemsSource, model.Items)) list.ItemsSource = model.Items;
        var selected = Selected;
        refresh.IsEnabled = !model.IsLoading && !model.IsRunning;
        skip.IsEnabled = model.CanAct(TransferAction.Skip, selected);
        keepBoth.IsEnabled = model.CanAct(TransferAction.KeepBoth, selected);
        replace.IsEnabled = model.CanAct(TransferAction.Replace, selected);
        retry.IsEnabled = model.CanAct(TransferAction.Retry, selected);
        resume.IsEnabled = model.CanAct(TransferAction.Continue, selected);
        remove.IsEnabled = model.CanAct(TransferAction.Remove, selected);
        pause.IsEnabled = model.IsRunning;
        list.IsEnabled = !model.IsRunning;
        summary.Text = model.Summary;
        progressText.Text = model.ProgressText;
        progressText.IsVisible = model.IsRunning;
        progress.IsVisible = model.IsRunning;
        progress.IsIndeterminate = model.ProgressFraction is null;
        progress.Value = model.ProgressFraction ?? 0;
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
