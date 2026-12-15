namespace GameTune.Storage;

internal static class HistoryDatabase
{
    private const int RetainedRuns = 500;

    public static void AddRun(string path, ScanRun run)
    {
        using var db = Sqlite.Open(path, create: true);
        db.Execute("PRAGMA synchronous = EXTRA;");
        db.Execute("BEGIN IMMEDIATE;");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS scan_runs (
                id INTEGER PRIMARY KEY,
                timestamp_utc_ticks INTEGER NOT NULL CHECK (timestamp_utc_ticks BETWEEN 0 AND 3155378975999999999),
                components_checked INTEGER NOT NULL CHECK (components_checked BETWEEN 0 AND 2147483647),
                findings INTEGER NOT NULL CHECK (findings BETWEEN 0 AND 2147483647),
                status TEXT NOT NULL CHECK (status IN ('completed', 'cancelled', 'failed'))
            );
            """);
        db.Execute("""
            CREATE INDEX IF NOT EXISTS scan_runs_newest ON scan_runs (timestamp_utc_ticks DESC, id DESC);
            """);

        using (var insert = db.Prepare("""
            INSERT INTO scan_runs (timestamp_utc_ticks, components_checked, findings, status)
            VALUES (?1, ?2, ?3, ?4);
            """))
        {
            insert.BindInt64(1, run.Timestamp.UtcTicks);
            insert.BindInt64(2, run.ComponentsChecked);
            insert.BindInt64(3, run.Findings);
            insert.BindText(4, run.Status);
            insert.Execute();
        }

        using (var trim = db.Prepare("""
            DELETE FROM scan_runs WHERE id IN (
                SELECT id FROM scan_runs ORDER BY timestamp_utc_ticks DESC, id DESC LIMIT -1 OFFSET ?1
            );
            """))
        {
            trim.BindInt64(1, RetainedRuns);
            trim.Execute();
        }

        // Closing the connection rolls back if any part of the write or trim fails.
        db.Execute("COMMIT;");
    }

    public static IReadOnlyList<ScanRun> ReadRuns(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Array.Empty<ScanRun>();
        }

        // Use a writable connection for hot-journal recovery, but never create a history file here.
        using var db = Sqlite.Open(path, create: false);
        using (var schema = db.Prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'scan_runs';"))
        {
            // The first writer can create the file before committing its schema and first row.
            if (!schema.Read())
                return Array.Empty<ScanRun>();
        }

        using var rows = db.Prepare("""
            SELECT timestamp_utc_ticks, components_checked, findings, status
            FROM scan_runs ORDER BY timestamp_utc_ticks DESC, id DESC LIMIT ?1;
            """);
        rows.BindInt64(1, RetainedRuns);
        var runs = new List<ScanRun>();
        while (rows.Read())
        {
            runs.Add(new ScanRun(
                new DateTimeOffset(rows.GetInt64(0), TimeSpan.Zero),
                checked((int)rows.GetInt64(1)),
                checked((int)rows.GetInt64(2)),
                rows.GetText(3)));
        }

        return runs.AsReadOnly();
    }

    public static void AddOptimizationRun(string path, OptimizationRun run)
    {
        using var db = Sqlite.Open(path, create: true);
        db.Execute("PRAGMA synchronous = EXTRA;");
        db.Execute("BEGIN IMMEDIATE;");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS optimization_runs (
                id INTEGER PRIMARY KEY,
                timestamp_utc_ticks INTEGER NOT NULL CHECK (timestamp_utc_ticks BETWEEN 0 AND 3155378975999999999),
                stage TEXT NOT NULL CHECK (length(stage) BETWEEN 1 AND 48),
                decision TEXT NOT NULL CHECK (length(decision) BETWEEN 1 AND 48),
                outcome TEXT NOT NULL CHECK (length(outcome) BETWEEN 1 AND 48),
                before_us INTEGER NOT NULL CHECK (before_us BETWEEN -1 AND 60000000),
                after_us INTEGER NOT NULL CHECK (after_us BETWEEN -1 AND 60000000)
            );
            """);

        using (var insert = db.Prepare("""
            INSERT INTO optimization_runs (timestamp_utc_ticks, stage, decision, outcome, before_us, after_us)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6);
            """))
        {
            insert.BindInt64(1, run.Timestamp.UtcTicks);
            insert.BindText(2, run.Stage);
            insert.BindText(3, run.Decision);
            insert.BindText(4, run.Outcome);
            insert.BindInt64(5, run.BeforeMicroseconds);
            insert.BindInt64(6, run.AfterMicroseconds);
            insert.Execute();
        }
        using (var trim = db.Prepare("""
            DELETE FROM optimization_runs WHERE id IN (
                SELECT id FROM optimization_runs ORDER BY timestamp_utc_ticks DESC, id DESC LIMIT -1 OFFSET ?1
            );
            """))
        {
            trim.BindInt64(1, RetainedRuns);
            trim.Execute();
        }
        db.Execute("COMMIT;");
    }

    public static IReadOnlyList<OptimizationRun> ReadOptimizationRuns(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        using var db = Sqlite.Open(path, create: false);
        using (var schema = db.Prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'optimization_runs';"))
        {
            if (!schema.Read())
                return [];
        }

        using var rows = db.Prepare("""
            SELECT timestamp_utc_ticks, stage, decision, outcome, before_us, after_us
            FROM optimization_runs ORDER BY timestamp_utc_ticks DESC, id DESC LIMIT ?1;
            """);
        rows.BindInt64(1, RetainedRuns);
        var runs = new List<OptimizationRun>();
        while (rows.Read())
            runs.Add(new(new DateTimeOffset(rows.GetInt64(0), TimeSpan.Zero), rows.GetText(1), rows.GetText(2),
                rows.GetText(3), rows.GetInt64(4), rows.GetInt64(5)));
        return runs.AsReadOnly();
    }
}
