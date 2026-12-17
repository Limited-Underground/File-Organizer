using System.Globalization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>The Backups page: a list of jobs, a form to edit one, Run now, progress and the report.</summary>
internal sealed class BackupsView : Grid, IDisposable
{
    private const string KeepOlder = "Copy the new version and keep the older copy (recommended)";
    private const string LeaveAlone = "Leave the backup copy alone and list the file as a problem";

    private readonly BackupsViewModel model;
    private readonly ListBox jobList = new() { SelectionMode = SelectionMode.Single };
    private readonly Button newJob = new() { Content = "New job" };
    private readonly Button deleteJob = new() { Content = "Delete job" };
    private readonly TextBox name = new() { PlaceholderText = "For example: USB backup", MaxLength = 64 };
    private readonly ObservableCollection<string> folders = [];
    private readonly ListBox folderList = new() { SelectionMode = SelectionMode.Single, Height = 120 };
    private readonly Button addFolder = new() { Content = "Add folder…" };
    private readonly Button removeFolder = new() { Content = "Remove folder" };
    private readonly TextBox destination = new() { PlaceholderText = "Folder or drive to back up to, for example E:\\Backup" };
    private readonly Button chooseDestination = new() { Content = "Choose…" };
    private readonly ComboBox onChanged = new() { ItemsSource = new[] { KeepOlder, LeaveAlone }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox skipBuild = new() { Content = "Skip build output, caches and Git folders (bin, obj, node__modules, .git and similar)", IsChecked = true };
    private static readonly DayOfWeek[] Days =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];
    private readonly ComboBox frequency = new()
    {
        ItemsSource = new[] { "Only when I press Run now", "Every day", "Every week" }, SelectedIndex = 0, MinWidth = 220,
    };
    private readonly ComboBox day = new() { ItemsSource = Days.Select(d => d.ToString()).ToArray(), SelectedIndex = 0, MinWidth = 140 };
    private readonly TimePicker time = new() { MinuteIncrement = 5, SelectedTime = new TimeSpan(2, 0, 0) };
    private readonly TextBlock nextRun = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly CheckBox startWhenPluggedIn = new() { Content = "Start this backup when its backup drive is plugged in" };
    private readonly TextBlock registeredDrive = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brushes.LightGray };
    private readonly Button save = new() { Content = "Save job" };
    private readonly Button run = new() { Content = "Run now", Classes = { "accent" } };
    private readonly Button stop = new() { Content = "Stop" };
    private readonly Button openDestination = new() { Content = "Open backup folder" };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false };
    private readonly TextBlock progressText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock headline = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock reportLines = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 20 };
    private readonly TextBlock problemsTitle = new() { Text = "Problems", FontWeight = FontWeight.SemiBold, Foreground = Brushes.LightSalmon };
    private readonly SelectableTextBlock problems = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Border reportPanel;
    private string? editing;
    private BackupJob? shown;
    private bool rendering;
    private bool disposed;

    public BackupsView(BackupsViewModel model)
    {
        this.model = model;
        ColumnDefinitions = new ColumnDefinitions("230,*");
        ColumnSpacing = 16;

        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8 };
        left.Children.Add(new TextBlock { Text = "Backup jobs", FontWeight = FontWeight.SemiBold });
        jobList.ItemTemplate = new FuncDataTemplate<BackupJob>((job, _) => job is null ? new TextBlock() : new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = job.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock
                {
                    Text = $"{job.Sources.Count} {(job.Sources.Count == 1 ? "folder" : "folders")} → {job.Destination}" +
                        (job.Schedule is { Frequency: not BackupFrequency.Manual } ? " · " + BackupScheduling.Describe(job.Schedule) : string.Empty),
                    FontSize = 11, Foreground = Brushes.LightGray, TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        });
        jobList.ContainerPrepared += (_, args) =>
        {
            if (args.Container.DataContext is BackupJob job)
                AutomationProperties.SetName(args.Container, $"{job.Name}, {job.Sources.Count} folders to {job.Destination}");
        };
        left.Children.Add(jobList); SetRow(jobList, 1);
        var jobButtons = new WrapPanel();
        foreach (var button in new[] { newJob, deleteJob }) { button.Margin = new Thickness(0, 0, 6, 0); jobButtons.Children.Add(button); }
        left.Children.Add(jobButtons); SetRow(jobButtons, 2);
        Children.Add(left);

        folderList.ItemsSource = folders;
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(new TextBlock { Text = "Job settings", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 16, 0, 0) });
        form.Children.Add(Label("Job name"));
        form.Children.Add(name);
        form.Children.Add(Label("Folders to back up"));
        form.Children.Add(folderList);
        form.Children.Add(Row(addFolder, removeFolder));
        form.Children.Add(Label("Back up to"));
        var destinationRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        destinationRow.Children.Add(destination);
        destinationRow.Children.Add(chooseDestination); SetColumn(chooseDestination, 1);
        form.Children.Add(destinationRow);
        form.Children.Add(startWhenPluggedIn);
        form.Children.Add(registeredDrive);
        form.Children.Add(new TextBlock
        {
            Text = "Each folder is copied into its own folder there. Nothing at the backup is ever deleted.",
            FontSize = 11, Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap,
        });
        form.Children.Add(Label("When a file has changed since the last backup"));
        form.Children.Add(onChanged);
        form.Children.Add(skipBuild);
        form.Children.Add(Label("When to run"));
        form.Children.Add(Row(frequency, day, time));
        form.Children.Add(new TextBlock
        {
            Text = "Scheduled backups run while File Organizer is open. If it was closed at that time, the backup runs once when you next open it.",
            FontSize = 11, Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap,
        });
        form.Children.Add(Row(save));

        var runPanel = new StackPanel { Spacing = 8 };
        runPanel.Children.Add(Row(run, stop, openDestination));
        runPanel.Children.Add(progress);
        runPanel.Children.Add(progressText);
        runPanel.Children.Add(nextRun);
        runPanel.Children.Add(message);
        var report = new StackPanel { Spacing = 6 };
        report.Children.Add(headline);
        report.Children.Add(reportLines);
        report.Children.Add(problemsTitle);
        report.Children.Add(problems);
        reportPanel = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1F2937")), Padding = new Thickness(14), CornerRadius = new CornerRadius(6),
            Child = report, IsVisible = false,
        };
        runPanel.Children.Add(reportPanel);
        var page = new StackPanel { Children = { runPanel, form } };
        var scroll = new ScrollViewer { Content = page, Padding = new Thickness(0, 0, 14, 0) };
        Children.Add(scroll); SetColumn(scroll, 1);

        AutomationProperties.SetName(jobList, "Backup jobs");
        AutomationProperties.SetName(name, "Job name");
        AutomationProperties.SetName(folderList, "Folders to back up");
        AutomationProperties.SetName(destination, "Back up to");
        AutomationProperties.SetName(chooseDestination, "Choose the folder to back up to");
        AutomationProperties.SetName(onChanged, "When a file has changed since the last backup");
        AutomationProperties.SetName(frequency, "When to run");
        AutomationProperties.SetName(startWhenPluggedIn, "Start this backup when its backup drive is plugged in");
        AutomationProperties.SetName(registeredDrive, "Registered backup drive");
        startWhenPluggedIn.IsCheckedChanged += (_, _) => Render();
        AutomationProperties.SetName(day, "Day of the week");
        AutomationProperties.SetName(time, "Time of day");
        AutomationProperties.SetName(nextRun, "Next scheduled backup");
        frequency.SelectionChanged += (_, _) => Render();
        AutomationProperties.SetName(progressText, "Backup progress");
        AutomationProperties.SetName(message, "Backup message");
        AutomationProperties.SetName(headline, "Backup result");
        AutomationProperties.SetName(reportLines, "Backup report");
        AutomationProperties.SetName(problems, "Backup problems");
        ToolTip.SetTip(run, "Saves the job if you changed it, then backs it up now.");
        ToolTip.SetTip(stop, "Stops after the file being copied. Files already copied are kept.");

        jobList.SelectionChanged += (_, _) =>
        {
            if (rendering || disposed) return;
            var job = jobList.SelectedItem as BackupJob;
            model.Select(job);
            Edit(job);
        };
        newJob.Click += (_, _) =>
        {
            if (disposed) return;
            jobList.SelectedItem = null;
            model.Select(null);
            Edit(null);
            name.Focus();
        };
        deleteJob.Click += async (_, _) => { if (!disposed && editing is not null) await model.DeleteAsync(editing); };
        addFolder.Click += async (_, _) =>
        {
            foreach (var folder in await PickFoldersAsync("Choose folders to back up", allowMany: true))
                if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
            Render();
        };
        removeFolder.Click += (_, _) =>
        {
            if (folderList.SelectedItem is string folder) folders.Remove(folder);
            Render();
        };
        folderList.SelectionChanged += (_, _) => Render();
        chooseDestination.Click += async (_, _) =>
        {
            var picked = await PickFoldersAsync("Choose where to back up to", allowMany: false);
            if (picked.Count > 0) destination.Text = picked[0];
        };
        save.Click += async (_, _) => await SaveAsync();
        run.Click += async (_, _) =>
        {
            if (disposed) return;
            if (IsDirty() && !await SaveAsync()) return;
            await model.RunSelectedAsync();
        };
        stop.Click += (_, _) => model.Stop();
        openDestination.Click += (_, _) => OpenFolder(model.SelectedJob?.Destination);
        model.PropertyChanged += ModelChanged;
        Render();
    }

    private BackupJobDraft Draft() => new(name.Text ?? string.Empty, folders.ToArray(), destination.Text ?? string.Empty,
        onChanged.SelectedIndex != 1, skipBuild.IsChecked == true, ScheduleDraft(), startWhenPluggedIn.IsChecked == true);

    private BackupSchedule ScheduleDraft()
    {
        var at = TimeOnly.FromTimeSpan(time.SelectedTime ?? new TimeSpan(2, 0, 0));
        return frequency.SelectedIndex switch
        {
            1 => new BackupSchedule(BackupFrequency.Daily, at),
            2 => new BackupSchedule(BackupFrequency.Weekly, at, Days[Math.Max(0, day.SelectedIndex)]),
            _ => new BackupSchedule(BackupFrequency.Manual),
        };
    }

    private bool IsDirty()
    {
        if (editing is null || model.SelectedJob is not { } job) return true;
        var saved = BackupJobDraft.From(job);
        var draft = Draft();
        return saved.Name != draft.Name.Trim() || saved.Destination != draft.Destination.Trim() ||
            saved.KeepOlderCopies != draft.KeepOlderCopies || saved.SkipBuildOutput != draft.SkipBuildOutput ||
            !saved.Folders.SequenceEqual(draft.Folders) ||
            BackupScheduling.Key(saved.Schedule) != BackupScheduling.Key(draft.Schedule) ||
            saved.StartWhenPluggedIn != draft.StartWhenPluggedIn;
    }

    private async Task<bool> SaveAsync()
    {
        if (disposed) return false;
        if (!await model.SaveAsync(Draft(), editing)) return false;
        Edit(model.SelectedJob);
        return true;
    }

    private void Edit(BackupJob? job)
    {
        shown = job;
        editing = job?.Name;
        var draft = job is null ? BackupJobDraft.Empty : BackupJobDraft.From(job);
        name.Text = draft.Name;
        folders.Clear();
        foreach (var folder in draft.Folders) folders.Add(folder);
        destination.Text = draft.Destination;
        onChanged.SelectedIndex = draft.KeepOlderCopies ? 0 : 1;
        skipBuild.IsChecked = draft.SkipBuildOutput;
        startWhenPluggedIn.IsChecked = draft.StartWhenPluggedIn;
        var schedule = draft.Schedule ?? new BackupSchedule(BackupFrequency.Manual);
        frequency.SelectedIndex = schedule.Frequency switch { BackupFrequency.Daily => 1, BackupFrequency.Weekly => 2, _ => 0 };
        if (schedule.Frequency != BackupFrequency.Manual) time.SelectedTime = schedule.At.ToTimeSpan();
        day.SelectedIndex = Math.Max(0, Array.IndexOf(Days, schedule.Day ?? DayOfWeek.Monday));
        Render();
    }

    private async Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool allowMany)
    {
        if (disposed || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage) return [];
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = allowMany });
        return picked.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
    }

    private static void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false });
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) Render();
        else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed || rendering) return;
        // Loading, saving or deleting can change the selected job; show that job's settings in the form.
        if (!ReferenceEquals(shown, model.SelectedJob) && model.SelectedJob is not null)
        {
            Edit(model.SelectedJob);
            return;
        }
        rendering = true;
        try
        {
            if (!ReferenceEquals(jobList.ItemsSource, model.Jobs)) jobList.ItemsSource = model.Jobs;
            if (!ReferenceEquals(jobList.SelectedItem, model.SelectedJob)) jobList.SelectedItem = model.SelectedJob;
            var editable = model.CanEdit;
            jobList.IsEnabled = editable;
            foreach (var control in new Control[] { newJob, name, folderList, addFolder, destination, chooseDestination, onChanged, skipBuild, frequency, day, time, startWhenPluggedIn, save })
                control.IsEnabled = editable;
            deleteJob.IsEnabled = editable && editing is not null;
            removeFolder.IsEnabled = editable && folderList.SelectedItem is not null;
            run.IsEnabled = editable && (model.SelectedJob is not null || editing is null);
            stop.IsEnabled = model.IsRunning;
            openDestination.IsEnabled = !string.IsNullOrWhiteSpace(model.SelectedJob?.Destination);
            day.IsVisible = frequency.SelectedIndex == 2;
            time.IsVisible = frequency.SelectedIndex != 0;
            var next = model.SelectedJob is { } job ? model.NextScheduledRun(job, DateTimeOffset.Now) : null;
            nextRun.Text = next is { } at
                ? $"{BackupScheduling.Describe(model.SelectedJob!.Schedule)}. Next: {at.ToString("dddd d MMMM", CultureInfo.CurrentCulture)} at {at.ToString("t", CultureInfo.CurrentCulture)}"
                    + (at <= DateTime.Now ? " (due now)." : ".")
                : string.Empty;
            nextRun.IsVisible = nextRun.Text.Length > 0;
            registeredDrive.Text = startWhenPluggedIn.IsChecked != true ? string.Empty
                : model.SelectedJob?.Drive is { } drive && editing is not null
                    ? $"Registered drive: {(drive.Label.Length > 0 ? drive.Label + ", " : string.Empty)}serial {drive.DisplaySerial}. " +
                      "It is recognised under any drive letter. Unlock it in Windows when you plug it in; the backup then starts while File Organizer is open."
                    : "When you save, the drive this backup folder is on is registered. Plug it in and unlock it first.";
            registeredDrive.IsVisible = registeredDrive.Text.Length > 0;
            progress.IsVisible = model.IsRunning;
            progress.IsIndeterminate = model.ProgressFraction is null;
            progress.Value = model.ProgressFraction ?? 0;
            progressText.Text = model.ProgressText;
            progressText.IsVisible = model.ProgressText.Length > 0;
            message.Text = model.Message;
            message.IsVisible = model.Message.Length > 0;
            message.Foreground = model.MessageIsProblem ? Brushes.LightSalmon : Brushes.WhiteSmoke;
            var report = model.Report;
            reportPanel.IsVisible = report is not null;
            if (report is not null)
            {
                headline.Text = report.Headline;
                headline.Foreground = report.HasProblems ? Brushes.LightSalmon : Brushes.LightGreen;
                reportLines.Text = string.Join(Environment.NewLine, report.Lines);
                problemsTitle.IsVisible = problems.IsVisible = report.Problems.Count > 0;
                problems.Text = string.Join(Environment.NewLine, report.Problems);
            }
        }
        finally { rendering = false; }
    }

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };

    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel();
        foreach (var control in controls) { control.Margin = new Thickness(0, 0, 8, 4); row.Children.Add(control); }
        return row;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= ModelChanged;
    }
}
