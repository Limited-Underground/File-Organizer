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

    public FilesView(PaneViewModel left, PaneViewModel right)
    {
        ColumnDefinitions = new ColumnDefinitions("*,*");
        ColumnSpacing = 12;
        this.left = new PaneView(left, "Left");
        this.right = new PaneView(right, "Right");
        Children.Add(this.left);
        Children.Add(this.right);
        Grid.SetColumn(this.right, 1);
    }

    public void Dispose()
    {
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
            foreach (var control in new Control[] { sort, direction, open })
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
