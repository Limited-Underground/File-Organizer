using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>The plain-English report shown after a backup run.</summary>
internal sealed record BackupReport(string Headline, bool HasProblems, IReadOnlyList<string> Lines, IReadOnlyList<string> Problems)
{
    public const int MaximumProblemsShown = 50;

    public static BackupReport From(BackupRunSummary summary, string destination, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var problems = summary.Problems.Concat(summary.FileProblems).ToList();
        var count = summary.Differs + summary.Failed + summary.Problems.Count;
        var finished = summary.FinishedUtc.ToLocalTime().ToString("g", culture);
        var headline = count == 0
            ? $"Backup finished {finished}. Every file is backed up and checked."
            : $"Backup finished {finished} with {Count(count, "problem", culture)}. See below.";

        var copied = summary.New + summary.Replaced;
        var lines = new List<string>
        {
            copied == 0
                ? "Copied: nothing new to copy."
                : $"Copied: {Count(copied, "file", culture)} ({Size(summary.BytesCopied, culture)}), each checked against the original"
                  + (summary.Replaced > 0 ? $". {Count(summary.Replaced, "changed file", culture)} replaced an older copy, which is kept." : "."),
            $"Already backed up and unchanged: {Count(summary.Unchanged, "file", culture)}.",
        };
        var skipped = new List<string>();
        var privateFiles = summary.SkippedKeys + summary.SkippedSecrets;
        if (privateFiles > 0) skipped.Add($"{Count(privateFiles, "private file", culture)} (keys or passwords)");
        if (summary.SkippedLinks > 0) skipped.Add(Count(summary.SkippedLinks, "link", culture) + " (not followed)");
        if (summary.SkippedExcluded > 0) skipped.Add(Count(summary.SkippedExcluded, "excluded folder or file", "excluded folders or files", culture));
        lines.Add(skipped.Count == 0 ? "Skipped: nothing." : "Skipped: " + string.Join(", ", skipped) + ".");
        if (summary.Differs > 0)
            lines.Add($"Left alone: {Count(summary.Differs, "file", culture)} changed since the last backup. This job keeps the old backup copy, so they were not copied.");
        if (summary.Failed > 0) lines.Add($"Not copied: {Count(summary.Failed, "file", culture)}.");
        lines.Add($"The full record of this run is in {Path.Combine(destination, BackupJob.RunsFolder)}.");

        var shown = problems.Take(MaximumProblemsShown).ToList();
        if (problems.Count > shown.Count)
            shown.Add($"…and {(problems.Count - shown.Count).ToString("N0", culture)} more in the full record.");
        return new BackupReport(headline, count > 0, lines, shown);
    }

    public static string Size(long bytes, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        if (bytes < 1024) return bytes == 1 ? "1 byte" : bytes.ToString("N0", culture) + " bytes";
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(value >= 100 ? "N0" : "N1", culture) + " " + units[unit];
    }

    private static string Count(int count, string one, IFormatProvider culture) => Count(count, one, one + "s", culture);

    private static string Count(int count, string one, string many, IFormatProvider culture) =>
        count.ToString("N0", culture) + " " + (count == 1 ? one : many);
}
