using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

internal sealed class FilesView : Grid, IDisposable
{
    private readonly PaneView left;
    private readonly PaneView right;
    private readonly PaneViewModel leftModel;
    private readonly PaneViewModel rightModel;
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false };
    private readonly TextBlock progressText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button stop = new() { Content = "Stop" };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly SelectableTextBlock details = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private FilesTransferViewModel? transfers;
    private bool disposed;

    public FilesView(PaneViewModel left, PaneViewModel right)
    {
        leftModel = left;
        rightModel = right;
        ColumnDefinitions = new ColumnDefinitions("*,*");
        RowDefinitions = new RowDefinitions("*,Auto");
        ColumnSpacing = 12;
        RowSpacing = 8;
        this.left = new PaneView(left, "Left");
        this.right = new PaneView(right, "Right");
        Children.Add(this.left);
        Children.Add(this.right);
        Grid.SetColumn(this.right, 1);
        var status = new StackPanel { Spacing = 6 };
        var progressRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        progressRow.Children.Add(progressText);
        progressRow.Children.Add(stop); Grid.SetColumn(stop, 1);
        status.Children.Add(progress);
        status.Children.Add(progressRow);
        status.Children.Add(message);
        status.Children.Add(details);
        Children.Add(status);
        Grid.SetRow(status, 1);
        Grid.SetColumnSpan(status, 2);
        AutomationProperties.SetName(progressText, "Copy or move progress");
        AutomationProperties.SetName(stop, "Stop copying or moving");
        AutomationProperties.SetName(message, "Copy or move result");
        AutomationProperties.SetName(details, "Files that need attention");
        ToolTip.SetTip(stop, "Stops after the current part of the file. Files already finished stay checked and kept.");
        stop.Click += (_, _) => transfers?.Stop();
        left.PropertyChanged += (_, _) => Post(RenderTransfers);
        right.PropertyChanged += (_, _) => Post(RenderTransfers);
        RenderTransfers();
    }

    /// <summary>Turns on Copy and Move once the app's services have started.</summary>
    public void AttachTransfers(FilesTransferViewModel model)
    {
        transfers = model;
        left.SetTransfer(mode => model.TransferAsync(mode, leftModel, rightModel), () => model.CanTransfer(leftModel, rightModel));
        right.SetTransfer(mode => model.TransferAsync(mode, rightModel, leftModel), () => model.CanTransfer(rightModel, leftModel));
        model.PropertyChanged += (_, _) => Post(RenderTransfers);
        RenderTransfers();
    }

    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private void RenderTransfers()
    {
        if (disposed) return;
        left.RenderTransfer();
        right.RenderTransfer();
        var model = transfers;
        progress.IsVisible = model?.IsRunning == true;
        progress.IsIndeterminate = model?.ProgressFraction is null;
        progress.Value = model?.ProgressFraction ?? 0;
        progressText.Text = model?.ProgressText ?? string.Empty;
        stop.IsVisible = model?.IsRunning == true;
        message.Text = model?.Message ?? string.Empty;
        message.IsVisible = message.Text.Length > 0;
        message.Foreground = model?.MessageIsProblem == true ? Brushes.LightSalmon : Brushes.WhiteSmoke;
        details.Text = model is null ? string.Empty : string.Join(Environment.NewLine, model.Details);
        details.IsVisible = details.Text.Length > 0;
    }

    public void Dispose()
    {
        disposed = true;
        left.Dispose();
        right.Dispose();
    }

    private sealed class PaneView : Border, IDisposable
    {
        private readonly PaneViewModel model;
        private readonly TextBox address = new() { PlaceholderText = "Full folder path" };
        private readonly Button go = new() { Content = "Go" };
        private readonly Button back = new() { Content = "Back" };
        private readonly Button forward = new() { Content = "Forward" };
        private readonly Button up = new() { Content = "Up" };
        private readonly Button refresh = new() { Content = "Refresh" };
        private readonly Button cancel = new() { Content = "Cancel" };
        private readonly Button open = new() { Content = "Open folder" };
        private readonly Button copyOut = new() { Content = "Copy to other pane", IsEnabled = false };
        private readonly Button moveOut = new() { Content = "Move to other pane", IsEnabled = false };
        private Func<OperationMode, Task>? transfer;
        private Func<bool>? canTransfer;
        private readonly ComboBox sort = new() { ItemsSource = new[] { "Name", "Size", "Modified" } };
        private readonly ComboBox direction = new() { ItemsSource = new[] { "Ascending", "Descending" } };
        private readonly ListBox rows = new() { SelectionMode = SelectionMode.Multiple };
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private readonly TextBlock currentFolder = new() { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
        private string displayedLocation;
        private bool rendering;
        private bool disposed;

        public PaneView(PaneViewModel model, string side)
        {
            this.model = model;
            displayedLocation = model.Location;
            address.Text = displayedLocation;
            BorderBrush = Brushes.SlateGray;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(6);
            Padding = new Thickness(10);

            var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,*"), RowSpacing = 8 };
            var title = new TextBlock { Text = $"{side} pane", FontWeight = FontWeight.SemiBold };
            var path = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            path.Children.Add(address);
            path.Children.Add(go);
            Grid.SetColumn(go, 1);

            var navigation = new WrapPanel();
            foreach (var button in new[] { back, forward, up, refresh, cancel })
            {
                button.Margin = new Thickness(0, 0, 6, 4);
                // Design: the right pane's navigation buttons are black.
                if (side == "Right") button.Background = new SolidColorBrush(Color.Parse("#000000"));
                navigation.Children.Add(button);
                AutomationProperties.SetName(button, $"{side} pane {button.Content}");
            }

            var listingTools = new WrapPanel();
            foreach (var control in new Control[] { sort, direction, open, copyOut, moveOut })
            {
                control.Margin = new Thickness(0, 0, 6, 4);
                listingTools.Children.Add(control);
            }

            ToolTip.SetTip(back, PaneKeys.BackHint);
            ToolTip.SetTip(forward, PaneKeys.ForwardHint);
            ToolTip.SetTip(up, PaneKeys.ParentHint);
            ToolTip.SetTip(refresh, PaneKeys.RefreshHint);
            ToolTip.SetTip(cancel, PaneKeys.CancelHint);
            ToolTip.SetTip(address, PaneKeys.AddressHint);
            AutomationProperties.SetName(address, $"{side} pane folder path");
            AutomationProperties.SetName(go, $"{side} pane go to path");
            AutomationProperties.SetName(open, $"{side} pane open selected folder");
            AutomationProperties.SetName(copyOut, $"{side} pane copy selected files to the other pane");
            AutomationProperties.SetName(moveOut, $"{side} pane move selected files to the other pane");
            ToolTip.SetTip(copyOut, "Copies the selected files and folders into the folder shown in the other pane. Every copy is checked against the original.");
            ToolTip.SetTip(moveOut, "Moves the selected files and folders into the folder shown in the other pane. Each original file is kept in a hidden .file-organizer-retained folder.");
            copyOut.Click += async (_, _) => { if (!disposed && transfer is not null) await transfer(OperationMode.Copy); };
            moveOut.Click += async (_, _) => { if (!disposed && transfer is not null) await transfer(OperationMode.Move); };
            AutomationProperties.SetName(sort, $"{side} pane sort column");
            AutomationProperties.SetName(direction, $"{side} pane sort order");
            AutomationProperties.SetName(rows, $"{side} pane folder entries");
            AutomationProperties.SetName(status, $"{side} pane status");

            rows.ItemTemplate = new FuncDataTemplate<PaneEntry>((entry, _) =>
                entry is null ? new TextBlock() : CreateEntry(entry));
            // Screen readers read a list row's own name; without one they read the internal record text.
            rows.ContainerPrepared += (_, args) =>
            {
                if (args.Container.DataContext is PaneEntry entry)
                    AutomationProperties.SetName(args.Container, AccessibleText.PaneEntryName(entry));
            };
            AutomationProperties.SetName(currentFolder, $"{side} pane current folder");
            var controls = new Control[] { title, path, navigation, listingTools, currentFolder, status, rows };
            for (var index = 0; index < controls.Length; index++)
            {
                layout.Children.Add(controls[index]);
                Grid.SetRow(controls[index], index);
            }
            Child = layout;

            go.Click += async (_, _) => { if (!disposed) await model.NavigateAsync(address.Text ?? string.Empty); };
            address.KeyDown += async (_, args) =>
            {
                if (disposed || args.Key != Key.Enter || !go.IsEnabled) return;
                args.Handled = true;
                await KeepFocusAsync(() => model.NavigateAsync(address.Text ?? string.Empty));
            };
            back.Click += async (_, _) => { if (!disposed) await model.BackAsync(); };
            forward.Click += async (_, _) => { if (!disposed) await model.ForwardAsync(); };
            up.Click += async (_, _) => { if (!disposed) await model.ParentAsync(); };
            refresh.Click += async (_, _) => { if (!disposed) await model.RefreshAsync(); };
            cancel.Click += (_, _) => { if (!disposed) model.Cancel(); };
            // Tunnel so Alt+arrow shortcuts work while the path box or the list has focus.
            AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
            open.Click += async (_, _) => { if (!disposed) await model.OpenSelectedFolderAsync(); };
            rows.KeyDown += async (_, args) =>
            {
                if (disposed || args.Key != Key.Enter || !open.IsEnabled) return;
                args.Handled = true;
                await KeepFocusAsync(model.OpenSelectedFolderAsync);
            };
            rows.SelectionChanged += (_, _) =>
            {
                if (rendering || disposed) return;
                var selection = rows.SelectedItems?.OfType<PaneEntry>().Select(entry => entry.Name).ToArray() ?? [];
                model.SetSelection(selection);
            };
            sort.SelectionChanged += (_, _) => ApplySort();
            direction.SelectionChanged += (_, _) => ApplySort();
            model.PropertyChanged += ModelChanged;
            Render();
        }

        private static Control CreateEntry(PaneEntry entry)
        {
            var name = new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(name, entry.Name);
            var details = new TextBlock
            {
                Text = AccessibleText.PaneEntryDetails(entry),
                FontSize = 11,
                Foreground = Brushes.LightGray,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(details, details.Text);
            return new StackPanel { Spacing = 2, Children = { name, details } };
        }

        private async void OnShortcut(object? sender, KeyEventArgs args)
        {
            if (disposed || args.Handled) return;
            var command = PaneKeys.Map(args.Key, args.KeyModifiers, args.Source is TextBox);
            var available = command switch
            {
                PaneCommand.Back => back.IsEnabled,
                PaneCommand.Forward => forward.IsEnabled,
                PaneCommand.Parent => up.IsEnabled,
                PaneCommand.Refresh => refresh.IsEnabled,
                PaneCommand.Cancel => cancel.IsEnabled,
                PaneCommand.FocusAddress => address.IsEnabled,
                _ => false,
            };
            if (!available) return;
            args.Handled = true;
            switch (command)
            {
                case PaneCommand.Back: await KeepFocusAsync(model.BackAsync); break;
                case PaneCommand.Forward: await KeepFocusAsync(model.ForwardAsync); break;
                case PaneCommand.Parent: await KeepFocusAsync(model.ParentAsync); break;
                case PaneCommand.Refresh: await KeepFocusAsync(model.RefreshAsync); break;
                case PaneCommand.Cancel: model.Cancel(); break;
                case PaneCommand.FocusAddress:
                    address.Focus();
                    address.SelectAll();
                    break;
            }
        }

        // Controls are disabled while a folder loads, which drops keyboard focus. Put it back
        // on the same control afterwards so keyboard users stay in this pane.
        private async Task KeepFocusAsync(Func<Task> action)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
            await action();
            if (!disposed && focused is not null && focused.IsEnabled && focused.IsEffectivelyVisible)
                focused.Focus();
        }

        private void ApplySort()
        {
            if (disposed || rendering || sort.SelectedIndex < 0 || direction.SelectedIndex < 0) return;
            model.SetSort(new PaneSort((PaneSortColumn)sort.SelectedIndex, direction.SelectedIndex == 1));
        }

        private void ModelChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (Dispatcher.UIThread.CheckAccess()) Render();
            else Dispatcher.UIThread.Post(Render);
        }

        public void SetTransfer(Func<OperationMode, Task> run, Func<bool> can)
        {
            transfer = run;
            canTransfer = can;
            RenderTransfer();
        }

        public void RenderTransfer()
        {
            if (disposed) return;
            copyOut.IsEnabled = moveOut.IsEnabled = canTransfer?.Invoke() == true;
        }

        private void Render()
        {
            if (disposed) return;
            rendering = true;
            try
            {
                if (!StringComparer.Ordinal.Equals(displayedLocation, model.Location))
                {
                    displayedLocation = model.Location;
                    address.Text = displayedLocation;
                }

                if (!ReferenceEquals(rows.ItemsSource, model.Rows)) rows.ItemsSource = model.Rows;
                var selection = rows.SelectedItems!;
                var names = new HashSet<string>(model.Selection, StringComparer.Ordinal);
                if (selection.Count != names.Count ||
                    selection.Cast<PaneEntry>().Any(entry => !names.Contains(entry.Name)))
                {
                    selection.Clear();
                    if (names.Count != 0)
                    {
                        foreach (var entry in model.Rows)
                            if (names.Contains(entry.Name)) selection.Add(entry);
                    }
                }

                currentFolder.Text = model.HasListing ? "Showing: " + model.Location : string.Empty;
                currentFolder.IsVisible = model.HasListing;
                ToolTip.SetTip(currentFolder, currentFolder.Text);
                sort.SelectedIndex = (int)model.Sort.Column;
                direction.SelectedIndex = model.Sort.Descending ? 1 : 0;
                address.IsEnabled = go.IsEnabled = !model.IsLoading;
                back.IsEnabled = !model.IsLoading && model.CanGoBack;
                forward.IsEnabled = !model.IsLoading && model.CanGoForward;
                up.IsEnabled = !model.IsLoading && model.CanGoToParent;
                refresh.IsEnabled = !model.IsLoading;
                cancel.IsEnabled = model.IsLoading;
                open.IsEnabled = !model.IsLoading && model.CanOpenFolder;
                sort.IsEnabled = direction.IsEnabled = rows.IsEnabled = model.HasListing && !model.IsLoading;
                status.Text = model.Error ?? (model.IsLoading ? "Loading folder…" :
                    model.HasListing ? $"{model.Rows.Count:N0} entries · {model.Selection.Count:N0} selected" :
                    "Enter a folder path and choose Go.");
                status.Foreground = model.Error is null ? Brushes.WhiteSmoke : Brushes.LightSalmon;
            }
            finally { rendering = false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            model.PropertyChanged -= ModelChanged;
        }
    }
}
