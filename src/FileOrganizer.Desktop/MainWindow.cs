using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Microsoft.Extensions.Logging;

namespace FileOrganizer.Desktop;

internal sealed class MainWindow : Window
{
    private const string MyPcPage = "My PC";
    private readonly IClassicDesktopStyleApplicationLifetime lifetime;
    private readonly LaunchOptions options;
    private readonly CancellationTokenSource closing = new();
    private readonly TextBlock status = new() { Text = "Starting local application services…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock pageTitle = new() { Text = MyPcPage, FontSize = 26, FontWeight = FontWeight.SemiBold, IsVisible = false };
    private readonly TextBlock pageBody = new() { TextWrapping = TextWrapping.Wrap, Foreground = Palette.Soft, IsVisible = false };
    private readonly ContentControl inventoryHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl filesHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl backupsHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl transfersHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl keptHost = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ContentControl myPcHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Dictionary<string, Button> navigationButtons = [];
    private readonly TextBlock checkedText = new() { Foreground = Palette.Soft, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button checkAgain = Palette.Link("Check again");
    private readonly StackPanel checkPanel;
    private readonly MyPcViewModel? myPc;
    private readonly MyPcView? myPcView;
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
    private TransfersViewModel? transfersModel;
    private TransfersView? transfersView;
    private KeptCopiesViewModel? kept;
    private KeptCopiesView? keptView;
    private DesktopRuntime? runtime;
    private AppDataPaths? paths;
    private StoreState? storeState;
    private Task startup = Task.CompletedTask;
    private bool shutdownStarted;
    private bool allowClose;
    private bool failed;
    private bool started;
    private bool asking;
    private readonly string? instancePipe;
    private SingleInstance? instance;
    private TrayIcon? tray;
    private NativeMenuItem? signInItem;
    private IStartupRegistration? registration;
    private SignInPreference? signInPreference;

    public MainWindow(IClassicDesktopStyleApplicationLifetime lifetime, LaunchOptions options, string? instancePipe = null)
    {
        this.lifetime = lifetime;
        this.options = options;
        this.instancePipe = instancePipe;
        lifetime.ShutdownRequested += (_, args) =>
        {
            // Windows is signing out or shutting down (or Exit below has finished). Never hold up Windows:
            // ask a running backup to stop and let the app end. A backup cut off here is finished or
            // reported on the next start by the transfer queue's journal, the same as after a crash.
            if (allowClose) return;
            allowClose = true;
            shutdownStarted = true;
            backups?.Stop();
            closing.Cancel();
            RemoveTrayIcon();
        };
        var initialLocation = options.DataRoot ?? AppContext.BaseDirectory;
        var panes = new DualPaneState(initialLocation, initialLocation);
        leftPane = new PaneViewModel(panes.Left, LocalDirectoryReader.ReadAsync);
        rightPane = new PaneViewModel(panes.Right, LocalDirectoryReader.ReadAsync);
        filesView = new FilesView(leftPane, rightPane);
        filesHost.Content = filesView;
        Title = "File Organizer by Limited Underground";
        Width = 1240; Height = 800; MinWidth = 960; MinHeight = 600;
        Background = Palette.Background;
        Foreground = Palette.Ink;
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        navigation.Children.Add(new TextBlock { Text = "File Organizer", FontWeight = FontWeight.Bold, FontSize = 17, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) });
        AddNavigation(navigation, MyPcPage, string.Empty);
        AddNavigation(navigation, "Files", "Browse local folders.");
        AddNavigation(navigation, "Transfers", "Copies and moves from the Files page that wait for a choice, failed or were paused. Select files, then choose what to do. Nothing is overwritten without a choice, and a replaced file is kept.");
        AddNavigation(navigation, "Backups", "Copy your folders to a backup folder or drive. Every copied file is checked against the original, and nothing at the backup is ever deleted.");
        // Inventory and Settings stay hidden until they do something useful (D-311).
        AddNavigation(navigation, "Kept copies", "When File Organizer moves a file or replaces a backup copy, it keeps the earlier file in a hidden .file-organizer-retained folder. Nothing is removed automatically. Put one back where it came from, or move the ones you no longer need to the Recycle Bin.");
        checkPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { checkedText, checkAgain } };
        Avalonia.Automation.AutomationProperties.SetName(checkAgain, "Check this PC again");
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(28, 0) };
        top.Children.Add(navigation);
        top.Children.Add(checkPanel); Grid.SetColumn(checkPanel, 1);
        var header = new Border { Height = 58, BorderBrush = Palette.Line, BorderThickness = new Thickness(0, 0, 0, 1), Child = top };
        var main = new Grid { Margin = new Thickness(28, 18, 28, 22), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        pageTitle.Margin = new Thickness(0, 0, 0, 6);
        pageBody.Margin = new Thickness(0, 0, 0, 14);
        main.Children.Add(pageTitle);
        main.Children.Add(pageBody); Grid.SetRow(pageBody, 1);
        // Shown only when starting takes a problem, or while the app closes.
        statusPanel = new Border { Background = Palette.Panel, Padding = new Thickness(20), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 14), IsVisible = false, Child = status };
        main.Children.Add(statusPanel); Grid.SetRow(statusPanel, 2);
        foreach (var host in new[] { myPcHost, inventoryHost, filesHost, backupsHost, keptHost, transfersHost }) { main.Children.Add(host); Grid.SetRow(host, 3); }
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(header); Grid.SetRow(main, 1); layout.Children.Add(main);
        Content = layout;
        if (OperatingSystem.IsWindows())
        {
            // A run with its own data folder is a test: it must never look through the real files.
            myPc = new MyPcViewModel(new WindowsPcDriveSource(), new WindowsUserFolderSource(), UsesRealProfile ? new WindowsStorageScanner() : null);
            myPcView = new MyPcView(myPc);
            myPcHost.Content = myPcView;
            myPc.PropertyChanged += (_, _) => ShowChecked();
            checkAgain.Click += async (_, _) => { if (!shutdownStarted) await myPc.CheckAsync(); };
            // Looked at when the window is first seen, not while it is hidden at sign-in.
            Opened += async (_, _) => { if (!shutdownStarted && !myPc.HasStarted) await myPc.CheckAsync(); };
        }
        ShowChecked();
        MarkNavigation(MyPcPage);
        Opened += (_, _) => EnsureStarted();
        Closing += OnClosing;
    }

    private void ShowChecked()
    {
        checkPanel.IsVisible = myPc is not null && pageTitle.Text == MyPcPage && !shutdownStarted;
        checkedText.Text = myPc?.StatusText;
        checkAgain.IsEnabled = myPc is { IsChecking: false };
    }

    private void MarkNavigation(string title)
    {
        foreach (var (name, button) in navigationButtons)
        {
            button.BorderBrush = name == title ? Palette.Yellow : Brushes.Transparent;
            button.Resources["ButtonBorderBrushPointerOver"] = button.Resources["ButtonBorderBrushPressed"] = button.BorderBrush;
            button.FontWeight = name == title ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private void AddNavigation(StackPanel panel, string title, string body)
    {
        var button = Palette.Flat(new Button { Content = title, FontSize = 15, Height = 57, CornerRadius = new CornerRadius(0), Padding = new Thickness(12, 0), VerticalContentAlignment = VerticalAlignment.Center },
            Brushes.Transparent, Palette.Ink, Palette.Panel);
        button.BorderThickness = new Thickness(0, 0, 0, 3);
        navigationButtons[title] = button;
        Avalonia.Automation.AutomationProperties.SetName(button, "Navigation " + title);
        button.Click += async (_, _) =>
        {
            if (shutdownStarted) return;
            pageTitle.Text = title;
            pageBody.Text = body;
            var home = title == MyPcPage;
            myPcHost.IsVisible = home;
            pageTitle.IsVisible = !home;
            MarkNavigation(title);
            ShowChecked();
            var inventory = title == "Inventory";
            var files = title == "Files";
            var backupsPage = title == "Backups";
            var keptPage = title == "Kept copies";
            var transfersPage = title == "Transfers";
            keptHost.IsVisible = keptPage;
            transfersHost.IsVisible = transfersPage;
            inventoryHost.IsVisible = inventory;
            filesHost.IsVisible = files;
            backupsHost.IsVisible = backupsPage;
            if (!files)
            {
                leftPane.Cancel();
                rightPane.Cancel();
            }
            pageBody.IsVisible = !home && !inventory && !files;
            statusPanel.IsVisible = failed;
            if (transfersPage)
            {
                await startup;
                if (!closing.IsCancellationRequested && pageTitle.Text == "Transfers" && transfersModel is not null)
                    await transfersModel.RefreshAsync(closing.Token);
                return;
            }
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

    private void EnsureStarted()
    {
        if (started) return;
        started = true;
        startup = StartServicesAsync();
    }

    /// <summary>Started at Windows sign-in: run the backup services with the window hidden (D-329).</summary>
    internal void StartHidden() => EnsureStarted();

    /// <summary>Shows the window, for the tray icon or a second launch. Safe from any thread.</summary>
    internal void ShowWindow() => Dispatcher.UIThread.Post(() =>
    {
        if (shutdownStarted) return;
        if (lifetime.MainWindow is null) lifetime.MainWindow = this;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    });

    private bool UsesRealProfile => !options.SmokeTest && options.DataRoot is null;

    /// <summary>Keeps the Windows sign-in entry in step with the jobs and the owner's choice. Never throws.</summary>
    private void SyncSignIn()
    {
        if (registration is null || signInPreference is null || backups is not { IsLoaded: true }) return;
        try
        {
            var active = SignInStartup.Sync(registration, signInPreference.Load(), backups.Jobs, Environment.ProcessPath);
            if (signInItem is not null) signInItem.IsChecked = active;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            runtime?.Loggers.CreateLogger("FileOrganizer.Desktop.SignIn").LogError(new EventId(2003, "signin.sync_failed"), ex, "The sign-in entry could not be updated.");
        }
    }

    private void AttachBackground(AppDataPaths profile)
    {
        if (!OperatingSystem.IsWindows() || !UsesRealProfile) return;
        registration = new WindowsStartupRegistration();
        signInPreference = new SignInPreference(profile);
        if (instancePipe is not null) instance = SingleInstance.Listen(instancePipe, ShowWindow);
        var open = new NativeMenuItem("Open File Organizer");
        open.Click += (_, _) => ShowWindow();
        signInItem = new NativeMenuItem("Start at Windows sign-in (for backups that start by themselves)") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = registration.Current() is not null };
        signInItem.Click += (_, _) =>
        {
            // The tick follows the real Windows entry, not the menu's own toggle state.
            try { signInPreference.Save(registration.Current() is null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
            SyncSignIn();
        };
        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) => { if (!shutdownStarted) _ = ShutdownAsync(); };
        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(signInItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);
        tray = new TrayIcon { Icon = TrayIconImage.Create(), ToolTipText = "File Organizer: backups", Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => ShowWindow();
        // Avalonia creates the Windows icon only for a TrayIcon registered on the Application;
        // a TrayIcon that is only constructed never appears next to the clock.
        if (Avalonia.Application.Current is { } app) TrayIcon.SetIcons(app, [tray]);
    }

    private void RemoveTrayIcon()
    {
        if (tray is null) return;
        tray.IsVisible = false;
        if (Avalonia.Application.Current is { } app) TrayIcon.SetIcons(app, null);
        tray.Dispose();
        tray = null;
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
                var ledger = new FilesTransferLedger(paths);
                fileTransfers = new FilesTransferViewModel(new QueueFileTransferService(paths, transferLock, ledger));
                transfersModel = new TransfersViewModel(new QueueTransfersService(paths, transferLock, ledger));
                transfersView = new TransfersView(transfersModel);
                transfersHost.Content = transfersView;
                filesView.AttachTransfers(fileTransfers);
                // Scheduled jobs run while the app runs (window open or hidden); a run missed while it was closed runs once now.
                scheduler = new BackupScheduler(backups, new JsonBackupScheduleStore(paths),
                    logger: runtime.Loggers.CreateLogger("FileOrganizer.Desktop.BackupScheduler"));
                backupsView = new BackupsView(backups);
                backupsHost.Content = backupsView;
                kept = new KeptCopiesViewModel(new KeptCopyScanner(new SqliteTransferQueueStore(paths), new JsonBackupJobStore(paths)),
                    new KeptCopyRestorer(new QueueFileTransferService(paths, transferLock, ledger)),
                    new KeptCopyCleaner(new SqliteTransferQueueStore(paths), transferLock));
                keptView = new KeptCopiesView(kept);
                keptHost.Content = keptView;
                // A registered backup drive starts its job when it is plugged in (and unlocked) while the app runs.
                driveWatcher = new BackupDriveWatcher(backups, volumes,
                    logger: runtime.Loggers.CreateLogger("FileOrganizer.Desktop.BackupDriveWatcher"));
                if (!(options.SmokeTest && options.AutoClose))
                {
                    scheduler.Start();
                    driveWatcher.Start();
                }
                AttachBackground(paths);
                if (UsesRealProfile)
                {
                    await backups.LoadAsync(closing.Token);
                    SyncSignIn();
                }
            }
            status.Text = $"Ready · Database schema {storeState.SchemaVersion} · Successful startup {storeState.StartupCount}\nBackground host is running.";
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
            statusPanel.IsVisible = true;
            var code = exception is StoreInitializationException storeError ? storeError.ErrorCode : exception.GetType().Name;
            status.Text = $"Startup stopped safely ({code}). Retained application data was not reset. Close the window and inspect the local diagnostic event codes.";
            if (options.SmokeTest) Close();
            // Hidden at sign-in, nobody would see the message: end instead of lingering invisibly.
            else if (!IsVisible && !shutdownStarted) _ = ShutdownAsync();
        }
    }

    internal void ReportFatalError(Exception exception)
    {
        failed = true;
        statusPanel.IsVisible = true;
        status.Text = $"Application stopped safely ({exception.GetType().Name}).";
        // Straight to shutdown, never through the keep-running question: the window may be hidden.
        if (!shutdownStarted) _ = ShutdownAsync();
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
        if (shutdownStarted || asking) return;
        if (tray is not null && IsVisible && !failed && backups is { IsLoaded: true } && SignInStartup.HasAutomaticJobs(backups.Jobs))
        {
            // D-020: an explicit choice between keeping backups running and exiting.
            asking = true;
            bool? keep;
            try { keep = await new KeepRunningDialog().ShowDialog<bool?>(this); }
            finally { asking = false; }
            if (keep is null || shutdownStarted) return;
            if (keep.Value)
            {
                SyncSignIn();
                Hide();
                return;
            }
        }
        await ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        if (shutdownStarted) return;
        shutdownStarted = true;
        SyncSignIn();
        RemoveTrayIcon();
        var stopInstance = instance?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        ShowChecked();
        var stopMyPc = myPc?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        myPcView?.Dispose();
        inventoryView?.Dispose();
        filesView.Dispose();
        backupsView?.Dispose();
        keptView?.Dispose();
        transfersView?.Dispose();
        var backupRunning = backups?.IsRunning == true;
        var stopPanes = Task.WhenAll(leftPane.StopAsync(), rightPane.StopAsync());
        // A running backup stops after its current file and must finish before the profile is released.
        // Stop the scheduler and the backup together: the scheduler waits for a run it started.
        var stopBackups = Task.WhenAll(
            scheduler?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            driveWatcher?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            fileTransfers?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            transfersModel?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            backups?.DisposeAsync().AsTask() ?? Task.CompletedTask);
        closing.Cancel();
        myPcHost.IsVisible = pageTitle.IsVisible = inventoryHost.IsVisible = filesHost.IsVisible = backupsHost.IsVisible = keptHost.IsVisible = transfersHost.IsVisible = pageBody.IsVisible = false;
        statusPanel.IsVisible = true;
        status.Text = backupRunning
            ? "Stopping the backup after the current file, then closing…"
            : "Closing Files and stopping background services…";
        try
        {
            await Task.WhenAll(stopPanes, stopBackups, stopInstance, stopMyPc);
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

/// <summary>Asks, when the window closes, whether backups keep running in the background (D-020).</summary>
internal sealed class KeepRunningDialog : Window
{
    public KeepRunningDialog()
    {
        Title = "Keep backups running?";
        Width = 460; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Palette.Panel;
        Foreground = Brushes.WhiteSmoke;
        var keep = new Button { Content = "Keep running in the background", IsDefault = true };
        var exit = new Button { Content = "Exit" };
        Avalonia.Automation.AutomationProperties.SetName(keep, "Keep running in the background");
        Avalonia.Automation.AutomationProperties.SetName(exit, "Exit File Organizer");
        keep.Click += (_, _) => Close(true);
        exit.Click += (_, _) => Close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(exit);
        buttons.Children.Add(keep);
        var body = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Some backups start by themselves: on a schedule, or when their backup drive is plugged in. " +
                "If File Organizer keeps running, they still start with the window closed. " +
                "It stays as an icon next to the clock; click it to open the window, or right-click it to exit."
        });
        body.Children.Add(buttons);
        Content = body;
    }
}

/// <summary>The tray icon, drawn in code so the app ships no image file: a blue rounded square.</summary>
internal static class TrayIconImage
{
    public static WindowIcon Create()
    {
        const int size = 32;
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var buffer = bitmap.Lock())
        {
            var row = new byte[buffer.RowBytes];
            for (var y = 0; y < size; y++)
            {
                Array.Clear(row);
                for (var x = 0; x < size; x++)
                {
                    var dx = Math.Max(Math.Max(4 - x, x - (size - 5)), 0);
                    var dy = Math.Max(Math.Max(4 - y, y - (size - 5)), 0);
                    if (dx * dx + dy * dy > 16) continue;
                    var white = x is >= 9 and <= 22 && y is >= 9 and <= 22 && (y <= 12 || x <= 12);
                    var i = x * 4;
                    (row[i], row[i + 1], row[i + 2], row[i + 3]) = white ? ((byte)255, (byte)255, (byte)255, (byte)255) : ((byte)0xEB, (byte)0x63, (byte)0x25, (byte)255);
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
            }
        }
        return new WindowIcon(bitmap);
    }
}
