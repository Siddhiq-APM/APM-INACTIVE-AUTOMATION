using Microsoft.Data.Sqlite;

namespace ApmIa;

/// <summary>Once a day (IST) copies the follow-up database to data\backups\followup-YYYY-MM-DD.db with VACUUM INTO (a consistent copy while the
/// app is using it), never overwrites a day's copy, and keeps the newest 14. A damaged database is never copied over a good backup.</summary>
public sealed class FollowupBackup(FollowupDb db, IssueLog issues) : BackgroundService
{
    public const int Keep = 14;
    DateOnly failedDay;

    /// <returns>True when a new backup was written.</returns>
    public bool RunOnce(DateTimeOffset now)
    {
        var day = JournalStore.IstDay(now);
        var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(db.Path)!, "backups");
        var target = System.IO.Path.Combine(folder, $"followup-{day:yyyy-MM-dd}.db");
        if (File.Exists(target) || !File.Exists(db.Path)) return false;
        var partial = target + ".partial";
        try
        {
            Directory.CreateDirectory(folder);
            File.Delete(partial);
            using (var c = db.Open())
            {
                using var q = c.CreateCommand(); q.CommandText = "VACUUM INTO $path"; q.Parameters.AddWithValue("$path", partial);
                q.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            File.Move(partial, target);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            try { File.Delete(partial); } catch (IOException) { }
            if (failedDay != day) { failedDay = day; issues.Write("followup", "error", "Follow-up database backup failed: " + e.Message.Split('\n')[0]); }
            return false; // older backups stay: pruning happens only after a good one
        }
        foreach (var old in Directory.GetFiles(folder, "followup-*.db").OrderByDescending(f => f, StringComparer.Ordinal).Skip(Keep))
            try { File.Delete(old); } catch (IOException) { }
        issues.Write("followup", "info", $"Follow-up database backed up ({System.IO.Path.GetFileName(target)})");
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do { RunOnce(DateTimeOffset.UtcNow); } while (await timer.WaitForNextTickAsync(ct));
    }
}
