using System.Globalization;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>Scheduled backup jobs: which job is due, the saved scheduler marks, and the in-app scheduler.</summary>
public sealed class BackupScheduleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static DateTimeOffset Local(int day, int hour, int minute = 0) =>
        new(new DateTime(2026, 12, day, hour, minute, 0, DateTimeKind.Local));

    private static BackupJob Job(string name, BackupSchedule? schedule) =>
        new(name, [new("Work", @"C:\Work")], @"F:\Backup", Schedule: schedule);

    private static readonly BackupSchedule DailyAtTwo = new(BackupFrequency.Daily, new TimeOnly(2, 0));

    [Fact]
    public void ANewScheduleCountsFromNowSoItNeverRunsAtOnce()
    {
        var now = Local(16, 9);
        var marks = BackupScheduling.Reconcile([Job("USB", DailyAtTwo)], new Dictionary<string, BackupScheduleMark>(), now);

        Assert.Equal(now, marks["USB"].Since);
        Assert.Null(BackupScheduling.NextDue([Job("USB", DailyAtTwo)], marks, now));
        Assert.Equal(Local(17, 2).DateTime, BackupScheduling.NextRun(Job("USB", DailyAtTwo), marks, now));
    }

    [Fact]
    public void ARunMissedWhileTheAppWasClosedIsDueOnceNotOncePerMissedDay()
    {
        var job = Job("USB", DailyAtTwo);
        var marks = new Dictionary<string, BackupScheduleMark> { ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(10, 2)) };
        var now = Local(16, 9);

        Assert.Same(job, BackupScheduling.NextDue([job], marks, now));
        marks["USB"] = marks["USB"] with { Since = now };
        Assert.Null(BackupScheduling.NextDue([job], marks, now));
        Assert.Null(BackupScheduling.NextDue([job], marks, Local(17, 1, 59)));
        Assert.Same(job, BackupScheduling.NextDue([job], marks, Local(17, 2)));
    }

    [Fact]
    public void ChangingAScheduleStartsCountingAgainAndManualJobsAreDropped()
    {
        var old = new Dictionary<string, BackupScheduleMark>
        {
            ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(1, 2)),
            ["Manual"] = new(BackupScheduling.Key(DailyAtTwo), Local(1, 2)),
            ["Gone"] = new(BackupScheduling.Key(DailyAtTwo), Local(1, 2)),
        };
        var now = Local(16, 9);
        var weekly = new BackupSchedule(BackupFrequency.Weekly, new TimeOnly(3, 0), DayOfWeek.Sunday);

        var marks = BackupScheduling.Reconcile([Job("USB", weekly), Job("Manual", null)], old, now);

        Assert.Equal(["USB"], marks.Keys);
        Assert.Equal(now, marks["USB"].Since);
        Assert.Equal(BackupScheduling.Key(weekly), marks["USB"].Schedule);
    }

    [Fact]
    public void AMarkFromTheFutureIsResetSoAClockChangeCannotBlockASchedule()
    {
        var now = Local(16, 9);
        var old = new Dictionary<string, BackupScheduleMark> { ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(30, 9)) };

        Assert.Equal(now, BackupScheduling.Reconcile([Job("USB", DailyAtTwo)], old, now)["USB"].Since);
    }

    [Fact]
    public void TheMostOverdueJobRunsFirstAndWeeklyJobsWaitForTheirDay()
    {
        var weekly = new BackupSchedule(BackupFrequency.Weekly, new TimeOnly(1, 0), DayOfWeek.Monday);
        var daily = Job("Daily", DailyAtTwo);
        var week = Job("Weekly", weekly);
        var marks = new Dictionary<string, BackupScheduleMark>
        {
            ["Daily"] = new(BackupScheduling.Key(DailyAtTwo), Local(15, 3)),   // next: 16th 02:00
            ["Weekly"] = new(BackupScheduling.Key(weekly), Local(13, 12)),     // 13th is a Sunday; next: Monday 14th 01:00
        };

        Assert.Same(week, BackupScheduling.NextDue([daily, week], marks, Local(16, 9)));
        Assert.Null(BackupScheduling.NextDue([week], marks, Local(14, 0, 59)));
    }

    [Theory]
    [InlineData(BackupFrequency.Manual, null, "Only when you press Run now")]
    [InlineData(BackupFrequency.Daily, null, "Every day at 2:30 AM")]
    [InlineData(BackupFrequency.Weekly, DayOfWeek.Sunday, "Every Sunday at 2:30 AM")]
    public void SchedulesAreDescribedInPlainWords(BackupFrequency frequency, DayOfWeek? day, string expected) =>
        Assert.Equal(expected, BackupScheduling.Describe(new BackupSchedule(frequency, new TimeOnly(2, 30), day), CultureInfo.GetCultureInfo("en-US")));

    [Fact]
    public void TheDraftCarriesTheScheduleAndManualIsSavedAsNoSchedule()
    {
        var weekly = new BackupSchedule(BackupFrequency.Weekly, new TimeOnly(3, 0), DayOfWeek.Friday);
        var job = new BackupJobDraft("USB", [@"C:\Work"], @"F:\Backup", Schedule: weekly).ToJob();
        Assert.Equal(weekly, job.Schedule);
        Assert.Equal(weekly, BackupJobDraft.From(job).Schedule);

        var manual = (BackupJobDraft.From(job) with { Schedule = new BackupSchedule(BackupFrequency.Manual) }).ToJob(job);
        Assert.Null(manual.Schedule);
        Assert.Equal(BackupFrequency.Manual, BackupJobDraft.From(manual).Schedule?.Frequency);
    }

    [Fact]
    public async Task SavedMarksSurviveARestartAndADamagedFileFallsBackOrLoadsEmpty()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        var store = new JsonBackupScheduleStore(paths);
        Assert.Empty(await store.LoadAsync(CancellationToken.None));

        var first = new Dictionary<string, BackupScheduleMark> { ["USB"] = new("Daily|02:00|", Local(15, 2)) };
        var second = new Dictionary<string, BackupScheduleMark> { ["USB"] = new("Daily|02:00|", Local(16, 2)) };
        await store.SaveAsync(first, CancellationToken.None);
        await store.SaveAsync(second, CancellationToken.None);
        Assert.Equal(Local(16, 2), (await new JsonBackupScheduleStore(paths).LoadAsync(CancellationToken.None))["usb"].Since);

        var file = Path.Combine(paths.DataDirectory, "backup-schedule.json");
        File.WriteAllText(file, "{ not json");
        Assert.Equal(Local(15, 2), (await store.LoadAsync(CancellationToken.None))["USB"].Since);
        File.WriteAllText(file + ".bak", "also damaged");
        Assert.Empty(await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TheSchedulerRunsADueJobOnceAndMarksItBeforeRunning()
    {
        var job = Job("USB", DailyAtTwo);
        var events = new List<string>();
        var marks = new MemoryMarks(events, new Dictionary<string, BackupScheduleMark> { ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(10, 2)) });
        var runner = new FakeRunner(events);
        await using var model = new BackupsViewModel(new MemoryJobs(job), runner);
        var clock = new FixedClock(Local(16, 9));
        await using var scheduler = new BackupScheduler(model, marks, clock);

        Assert.True(await scheduler.CheckAsync(CancellationToken.None).WaitAsync(Deadline));
        Assert.False(await scheduler.CheckAsync(CancellationToken.None).WaitAsync(Deadline));

        Assert.Equal(["save", "run USB"], events);
        Assert.Equal(Local(16, 9), marks.Saved["USB"].Since);
        Assert.NotNull(model.NextScheduledRun(job, clock.GetUtcNow()));
        Assert.Equal(Local(17, 2).DateTime, model.NextScheduledRun(job, clock.GetUtcNow()));
    }

    [Fact]
    public async Task TheSchedulerWaitsWhileAnotherBackupIsRunningAndNeverRunsOnDemandJobs()
    {
        var scheduled = Job("Nightly", DailyAtTwo);
        var onDemand = Job("Manual", null);
        var events = new List<string>();
        var release = new TaskCompletionSource<BackupRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(events) { Wait = release.Task };
        var marks = new MemoryMarks(events, new Dictionary<string, BackupScheduleMark> { ["Nightly"] = new(BackupScheduling.Key(DailyAtTwo), Local(10, 2)) });
        await using var model = new BackupsViewModel(new MemoryJobs(onDemand, scheduled), runner);
        await model.LoadAsync();
        await using var scheduler = new BackupScheduler(model, marks, new FixedClock(Local(16, 9)));

        model.Select(onDemand);
        var manualRun = model.RunSelectedAsync();
        Assert.True(model.IsRunning);
        Assert.False(await scheduler.CheckAsync(CancellationToken.None).WaitAsync(Deadline));
        release.SetResult(Summary());
        await manualRun.WaitAsync(Deadline);

        Assert.True(await scheduler.CheckAsync(CancellationToken.None).WaitAsync(Deadline));
        Assert.Equal(["run Manual", "save", "run Nightly"], events);
        Assert.DoesNotContain("Manual", marks.Saved.Keys);
    }

    [Fact]
    public async Task ASaveCancelledBeforeTheSwapLeavesNoTemporaryFileAndKeepsTheOldMarks()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        var first = new Dictionary<string, BackupScheduleMark> { ["USB"] = new("Daily|02:00|", Local(15, 2)) };
        await new JsonBackupScheduleStore(paths).SaveAsync(first, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var store = new JsonBackupScheduleStore(paths) { BeforeSwap = cancel.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(
            new Dictionary<string, BackupScheduleMark> { ["USB"] = new("Daily|02:00|", Local(16, 2)) }, cancel.Token));

        Assert.Empty(Directory.GetFiles(paths.DataDirectory, "*.tmp"));
        Assert.Equal(Local(15, 2), (await new JsonBackupScheduleStore(paths).LoadAsync(CancellationToken.None))["USB"].Since);
    }

    [Fact]
    public async Task AFailedSwapAlsoLeavesNoTemporaryFile()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "backup-schedule.json"));

        await Assert.ThrowsAnyAsync<Exception>(() => new JsonBackupScheduleStore(paths).SaveAsync(
            new Dictionary<string, BackupScheduleMark> { ["USB"] = new("Daily|02:00|", Local(16, 2)) }, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(paths.DataDirectory, "*.tmp"));
    }

    [Fact]
    public async Task TheSchedulerLogsAnUnexpectedErrorAndKeepsCheckingSoTheNextRunStillHappens()
    {
        var job = Job("USB", DailyAtTwo);
        var events = new List<string>();
        var marks = new MemoryMarks(events, new Dictionary<string, BackupScheduleMark> { ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(10, 2)) })
        {
            FailNextSave = new NotSupportedException("unexpected"),
        };
        var runner = new FakeRunner(events);
        var logger = new ListLogger();
        await using var model = new BackupsViewModel(new MemoryJobs(job), runner);
        await using var scheduler = new BackupScheduler(model, marks, new FixedClock(Local(16, 9)), TimeSpan.FromMilliseconds(50), logger);

        scheduler.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!Contains(events, "run USB") && clock.Elapsed < Deadline) await Task.Delay(20);

        Assert.Contains("run USB", Snapshot(events));
        var (id, error) = Assert.Single(logger.Entries);
        Assert.Equal(2001, id.Id);
        Assert.IsType<NotSupportedException>(error);
    }

    [Fact]
    public async Task TheSchedulerLogLineNamesTheErrorTypeButNeverItsMessageOrPath()
    {
        var job = Job("USB", DailyAtTwo);
        var events = new List<string>();
        const string privatePath = @"C:\Users\someone\Documents\secret-plan.txt";
        var marks = new MemoryMarks(events, new Dictionary<string, BackupScheduleMark> { ["USB"] = new(BackupScheduling.Key(DailyAtTwo), Local(10, 2)) })
        {
            FailNextSave = new NotSupportedException($"Could not read {privatePath}"),
        };
        var logs = Path.Combine(new TestWorkspace().Root, "logs");
        using (var provider = new JsonLineLoggerProvider(logs))
        {
            await using var model = new BackupsViewModel(new MemoryJobs(job), new FakeRunner(events));
            await using var scheduler = new BackupScheduler(model, marks, new FixedClock(Local(16, 9)), TimeSpan.FromMilliseconds(50),
                provider.CreateLogger("FileOrganizer.Desktop.BackupScheduler"));
            scheduler.Start();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!Contains(events, "run USB") && clock.Elapsed < Deadline) await Task.Delay(20);
            Assert.Contains("run USB", Snapshot(events));
        }

        var line = Assert.Single(File.ReadAllLines(Path.Combine(logs, "application.jsonl")));
        using var entry = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal(2001, entry.RootElement.GetProperty("eventId").GetInt32());
        Assert.Equal(typeof(NotSupportedException).FullName, entry.RootElement.GetProperty("exceptionType").GetString());
        Assert.DoesNotContain("secret-plan", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("someone", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Could not read", line, StringComparison.Ordinal);
    }

    private static bool Contains(List<string> events, string item) { lock (events) return events.Contains(item); }

    private static string[] Snapshot(List<string> events) { lock (events) return [.. events]; }

    private sealed class ListLogger : ILogger
    {
        private readonly List<(EventId, Exception?)> entries = [];
        public IReadOnlyList<(EventId Id, Exception? Error)> Entries { get { lock (entries) return [.. entries]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((eventId, exception));
        }
    }

    private static BackupRunSummary Summary() =>
        new("USB", "20261216-090000", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private sealed class MemoryJobs(params BackupJob[] jobs) : IBackupJobStore
    {
        public Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<BackupJob>>(jobs);
        public Task SaveAsync(IReadOnlyList<BackupJob> updated, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class MemoryMarks(List<string> events, Dictionary<string, BackupScheduleMark> initial) : IBackupScheduleStore
    {
        public IReadOnlyDictionary<string, BackupScheduleMark> Saved { get; private set; } = initial;
        public Task<IReadOnlyDictionary<string, BackupScheduleMark>> LoadAsync(CancellationToken token) => Task.FromResult(Saved);

        public Exception? FailNextSave { get; set; }

        public Task SaveAsync(IReadOnlyDictionary<string, BackupScheduleMark> marks, CancellationToken token)
        {
            if (FailNextSave is { } failure)
            {
                FailNextSave = null;
                return Task.FromException(failure);
            }
            lock (events) events.Add("save");
            Saved = new Dictionary<string, BackupScheduleMark>(marks);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunner(List<string> events) : IBackupRunService
    {
        public Task<BackupRunSummary>? Wait { get; set; }

        public Task<BackupRunSummary> RunAsync(BackupJob job, IProgress<BackupRunProgress> progress, CancellationToken token)
        {
            lock (events) events.Add("run " + job.Name);
            var wait = Wait;
            Wait = null;
            return wait ?? Task.FromResult(Summary());
        }
    }
}
