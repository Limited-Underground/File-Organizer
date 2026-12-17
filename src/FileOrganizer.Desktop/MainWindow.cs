using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Microsoft.Extensions.Logging;

namespace FileOrganizer.Desktop;

internal sealed class MainWindow : Window
{
    private readonly IClassicDesktopStyleApplicationLifetime lifetime;
    private readonly LaunchOptions options;
    private readonly CancellationTokenSource closing = new();
    private readonly TextBlock status = new() { Text = "Starting local application services…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock pageTitle = new() { Text = "Overview", FontSize = 26, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock pageBody = new() { Text = "Your file-management workspace begins here.", TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl inventoryHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl filesHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl backupsHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl keptHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly PaneViewModel leftPane;
    private readonly PaneViewModel rightPane;
    private readonly FilesView filesView;
    private readonly Border statusPanel;
    private InventoryView? inventoryView;
    private BackupsViewModel? backups;
    private BackupsView? backupsView;
    private BackupScheduler? scheduler;
    private BackupDriveWatcher? driveWatcher;
    private FilesTransferViewModel? fileTransfers;
    private KeptCopiesViewModel? kept;
    private KeptCopiesView? keptView;
    private DesktopRuntime? runtime;
    private AppDataPaths? paths;
    private StoreState? storeState;
    private Task startup = Task.CompletedTask;
    private bool shutdownStarted;
    private bool allowClose;
    private bool failed;

    public MainWindow(IClassicDesktopStyleApplicationLifetime lifetime, LaunchOptions options)
    {
        this.lifetime = lifetime;
        this.options = options;
        var initialLocation = options.DataRoot ?? AppContext.BaseDirectory;
        var panes = new DualPaneState(initialLocation, initialLocation);
        leftPane = new PaneViewModel(panes.Left, LocalDirectoryReader.ReadAsync);
        rightPane = new PaneViewModel(panes.Right, LocalDirectoryReader.ReadAsync);
        filesView = new FilesView(leftPane, rightPane);
        filesHost.Content = filesView;
        Title = "File Organizer by Limited Underground";
        Width = 1080; Height = 680; MinWidth = 960; MinHeight = 560;
        Background = new SolidColorBrush(Color.Parse("#111827"));
        Foreground = Brushes.WhiteSmoke;
        var navigation = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        navigation.Children.Add(new TextBlock { Text = "FILE ORGANIZER", FontWeight = FontWeight.Bold, FontSize = 16 });
        navigation.Children.Add(new TextBlock { Text = "by Limited Underground", Foreground = Brushes.LightGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 28) });
        AddNavigation(navigation, "Overview", "Your file-management workspace begins here. This development shell initializes local storage and safely manages its background lifecycle.");
        AddNavigation(navigation, "Files", "Browse local folders.");
        AddNavigation(navigation, "Transfers", "Copying and moving files between folders comes in a later step. To copy folders now, use Backups.");
        AddNavigation(navigation, "Backups", "Copy your folders to a backup folder or drive. Every copied file is checked against the original, and nothing at the backup is ever deleted.");
        // Inventory and Settings stay hidden until they do something useful (D-311).
        AddNavigation(navigation, "Kept copies", "When File Organizer moves a file or replaces a backup copy, it keeps the earlier file in a hidden .file-organizer-retained folder. Nothing is removed automatically. This page lists them; restoring and cleaning up come in later versions.");
        var sidebar = new Border { Background = new SolidColorBrush(Color.Parse("#1F2937")), Child = navigation };
        var main = new Grid { Margin = new Thickness(28), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"), RowSpacing = 14 };
        main.Children.Add(new TextBlock { Text = "V1 DEVELOPMENT FOUNDATION", Foreground = Brushes.LightSkyBlue, FontSize = 12 });
        main.Children.Add(pageTitle); Grid.SetRow(pageTitle, 1);
        main.Children.Add(pageBody); Grid.SetRow(pageBody, 2);
        statusPanel = new Border { Background = new SolidColorBrush(Color.Parse("#1F2937")), Padding = new Thickness(20), CornerRadius = new CornerRadius(8), Child = status };
        main.Children.Add(statusPanel); Grid.SetRow(statusPanel, 3);
        main.Children.Add(inventoryHost); Grid.SetRow(inventoryHost, 4);
        main.Children.Add(filesHost); Grid.SetRow(filesHost, 4);
        main.Children.Add(backupsHost); Grid.SetRow(backupsHost, 4);
        main.Children.Add(keptHost); Grid.SetRow(keptHost, 4);
        var footer = new TextBlock { Text = "Local first · Apache 2.0", Foreground = Brushes.LightGray, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        main.Children.Add(footer); Grid.SetRow(footer, 5);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        layout.Children.Add(sidebar); Grid.SetColumn(main, 1); layout.Children.Add(main);
        Content = layout;
        Opened += (_, _) => startup = StartServicesAsync();
        Closing += OnClosing;
    }

    private void AddNavigation(StackPanel panel, string title, string body)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(14, 10) };
        Avalonia.Automation.AutomationProperties.SetName(button, "Navigation " + title);
        button.Click += async (_, _) =>
        {
            if (shutdownStarted) return;
            pageTitle.Text = title;
            pageBody.Text = body;
            var inventory = title == "Inventory";
            var files = title == "Files";
            var backupsPage = title == "Backups";
            var keptPage = title == "Kept copies";
            keptHost.IsVisible = keptPage;
            inventoryHost.IsVisible = inventory;
            filesHost.IsVisible = files;
            backupsHost.IsVisible = backupsPage;
            if (!files)
            {
                leftPane.Cancel();
                rightPane.Cancel();
            }
            pageBody.IsVisible = !inventory && !files;
            statusPanel.IsVisible = !inventory && !files && !backupsPage && !keptPage;
            if (keptPage)
            {
                await startup;
                if (!closing.IsCancellationRequested && pageTitle.Text == "Kept copies" && kept is not null)
                    await kept.RefreshAsync(closing.Token);
                return;
            }
            if (backupsPage)
            {
                await startup;
                if (!closing.IsCancellationRequested && pageTitle.Text == "Backups" && backups is { IsLoaded: false })
                    await backups.LoadAsync(closing.Token);
                return;
            }
            if (!inventory)
            {
                if (runtime?.Inventory.IsLoading == true) runtime.Inventory.Cancel();
                return;
            }
            await startup;
            if (!closing.IsCancellationRequested && pageTitle.Text == "Inventory" && runtime is not null && storeState is not null)
                await runtime.Inventory.RefreshAsync(closing.Token);
        };
        panel.Children.Add(button);
    }

    private async Task StartServicesAsync()
    {
        try
        {
            paths = options.DataRoot is null ? AppDataPaths.CreateDefault() : new AppDataPaths(options.DataRoot);
            runtime = new DesktopRuntime(paths);
            storeState = await runtime.StartAsync(closing.Token);
            inventoryView = new InventoryView(runtime.Inventory);
            inventoryHost.Content = inventoryView;
            if (OperatingSystem.IsWindows())
            {
                var volumes = new WindowsVolumeSource();
                // Backups and copies from the Files page share one transfer queue; they take turns.
                var transferLock = new TransferLock();
                backups = new BackupsViewModel(new JsonBackupJobStore(paths), new QueueBackupRunService(paths, volumes, transferLock), volumes);
                fileTransfers = new FilesTransferViewModel(new QueueFileTransferService(paths, transferLock));
                filesView.AttachTransfers(fileTransfers);
                // Scheduled jobs run while the window is open; a run missed while it was closed runs once now.
                scheduler = new BackupScheduler(backups, new JsonBackupScheduleStore(paths),
                    logger: runtime.Loggers.CreateLogger("FileOrganizer.Desktop.BackupScheduler"));
                backupsView = new BackupsView(backups);
                backupsHost.Content = backupsView;
                kept = new KeptCopiesViewModel(new KeptCopyScanner(new SqliteTransferQueueStore(paths), new JsonBackupJobStore(paths)));
                keptView = new KeptCopiesView(kept);
                keptHost.Content = keptView;
                // A registered backup drive starts its job when it is plugged in (and unlocked) while the window is open.
                driveWatcher = new BackupDriveWatcher(backups, volumes,
                    logger: runtime.Loggers.CreateLogger("FileOrganizer.Desktop.BackupDriveWatcher"));
                if (!(options.SmokeTest && options.AutoClose))
                {
                    scheduler.Start();
                    driveWatcher.Start();
                }
            }
            status.Text = $"Ready · Database schema {storeState.SchemaVersion} · Successful startup {storeState.StartupCount}\nBackground host is running. Closing the window cancels and joins it.";
            if (options.SmokeTest && options.AutoClose)
            {
                await Task.Delay(800, closing.Token);
                using var image = new RenderTargetBitmap(new PixelSize((int)ClientSize.Width, (int)ClientSize.Height), new Vector(96, 96));
                image.Render(this);
                image.Save(Path.Combine(paths.RootDirectory, "shell.png"), PngBitmapEncoderOptions.Default);
                Close();
            }
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception exception)
        {
            failed = true;
            var code = exception is StoreInitializationException storeError ? storeError.ErrorCode : exception.GetType().Name;
            status.Text = $"Startup stopped safely ({code}). Retained application data was not reset. Close the window and inspect the local diagnostic event codes.";
            if (options.SmokeTest) Close();
        }
    }

    internal void ReportFatalError(Exception exception)
    {
        failed = true;
        status.Text = $"Application stopped safely ({exception.GetType().Name}).";
        Close();
    }

    private async Task StopRuntimeAsync()
    {
        try { await startup; }
        finally { if (runtime is not null) await runtime.DisposeAsync(); }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (allowClose) return;
        args.Cancel = true;
        if (shutdownStarted) return;
        shutdownStarted = true;
        inventoryView?.Dispose();
        filesView.Dispose();
        backupsView?.Dispose();
        keptView?.Dispose();
        var backupRunning = backups?.IsRunning == true;
        var stopPanes = Task.WhenAll(leftPane.StopAsync(), rightPane.StopAsync());
        // A running backup stops after its current file and must finish before the profile is released.
        // Stop the scheduler and the backup together: the scheduler waits for a run it started.
        var stopBackups = Task.WhenAll(
            scheduler?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            driveWatcher?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            fileTransfers?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            backups?.DisposeAsync().AsTask() ?? Task.CompletedTask);
        closing.Cancel();
        inventoryHost.IsVisible = filesHost.IsVisible = backupsHost.IsVisible = keptHost.IsVisible = pageBody.IsVisible = false;
        statusPanel.IsVisible = true;
        status.Text = backupRunning
            ? "Stopping the backup after the current file, then closing…"
            : "Closing Files and stopping background services…";
        try
        {
            await Task.WhenAll(stopPanes, stopBackups);
            await StopRuntimeAsync();
            if (options.SmokeTest && paths is not null)
            {
                var result = new { success = !failed, schemaVersion = storeState?.SchemaVersion, startupCount = storeState?.StartupCount, workerCompleted = runtime?.Worker.Completion.IsCompletedSuccessfully ?? false, cleanShutdown = true };
                await File.WriteAllTextAsync(Path.Combine(paths.RootDirectory, "smoke-result.json"), JsonSerializer.Serialize(result));
            }
        }
        catch (Exception exception)
        {
            failed = true;
            Console.Error.WriteLine($"FO_SHUTDOWN_FAILURE ({exception.GetType().Name})");
        }
        finally
        {
            closing.Dispose();
            allowClose = true;
            lifetime.Shutdown(failed ? 1 : 0);
        }
    }
}
