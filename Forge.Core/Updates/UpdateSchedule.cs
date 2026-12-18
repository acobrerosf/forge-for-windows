namespace Forge.Core.Updates;

/// <summary>
/// When the next timed update check is due. A check is cheap (one request to GitHub) and is retried
/// an hour after it fails; a download that keeps failing costs the whole setup each time, so it backs
/// off further after each failure in a row, up to once a day.
/// </summary>
public static class UpdateSchedule
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(6);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxDownloadBackoff = TimeSpan.FromDays(1);

    /// <param name="lastFailed">Whether the last check (or download) failed.</param>
    /// <param name="downloadFailures">Downloads that failed in a row, without one that worked since.</param>
    /// <param name="unit">What an hour lasts (an hour unless given): a test build scales the whole schedule down with it.</param>
    public static TimeSpan Wait(bool lastFailed, int downloadFailures, TimeSpan? unit = null)
    {
        double hours;
        if (downloadFailures > 0)
        {
            // 1, 2, 4, 8, 16 hours, then a day.
            hours = Math.Min(RetryAfterFailure.TotalHours * Math.Pow(2, Math.Min(downloadFailures - 1, 10)), MaxDownloadBackoff.TotalHours);
        }
        else
        {
            hours = (lastFailed ? RetryAfterFailure : Every).TotalHours;
        }
        return hours * (unit ?? TimeSpan.FromHours(1));
    }

    /// <summary>Whether a timed check is due now: never checked yet, or <see cref="Wait"/> has passed since the last attempt.</summary>
    public static bool IsDue(DateTimeOffset? lastAttempt, DateTimeOffset now, bool lastFailed, int downloadFailures, TimeSpan? unit = null) =>
        lastAttempt is not { } last || now - last >= Wait(lastFailed, downloadFailures, unit);
}
