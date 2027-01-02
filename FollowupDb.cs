using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>The follow-up database (followup.db in the data directory): accounts, sessions, audit and, in later tasks, the follow-up work.</summary>
public sealed class FollowupDb(IOptions<MonitorOptions> options, IWebHostEnvironment environment)
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetFullPath(options.Value.DataDirectory, environment.ContentRootPath), "followup.db");

    // Numbered migrations, applied in order inside one transaction each; PRAGMA user_version records how far this file has got.
    static readonly string[] Migrations =
    [
        """
        CREATE TABLE users(id INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT NOT NULL UNIQUE COLLATE NOCASE, display_name TEXT NOT NULL,
            role INTEGER NOT NULL, active INTEGER NOT NULL DEFAULT 1, must_change INTEGER NOT NULL DEFAULT 1, pw_hash TEXT NOT NULL, created_at TEXT NOT NULL);
        CREATE TABLE sessions(token_hash TEXT PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users(id), created_at TEXT NOT NULL, last_seen_at TEXT NOT NULL);
        CREATE INDEX sessions_user ON sessions(user_id);
        CREATE TABLE login_attempts(id INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT NOT NULL COLLATE NOCASE, at TEXT NOT NULL, ok INTEGER NOT NULL);
        CREATE INDEX login_attempts_user ON login_attempts(username, at);
        CREATE TABLE audit(id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, user_id INTEGER, action TEXT NOT NULL, imei TEXT, detail TEXT);
        CREATE TRIGGER audit_no_update BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT, 'audit is append-only'); END;
        CREATE TRIGGER audit_no_delete BEFORE DELETE ON audit BEGIN SELECT RAISE(ABORT, 'audit is append-only'); END;
        CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """,
        """
        CREATE TABLE batches(id INTEGER PRIMARY KEY AUTOINCREMENT, category TEXT NOT NULL, assignee_id INTEGER NOT NULL REFERENCES users(id),
            by_id INTEGER NOT NULL REFERENCES users(id), mode TEXT NOT NULL, day TEXT NOT NULL, size INTEGER NOT NULL);
        CREATE TABLE assignments(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, category TEXT NOT NULL, assignee_id INTEGER NOT NULL REFERENCES users(id),
            batch_id INTEGER REFERENCES batches(id), mode TEXT NOT NULL, assigned_by INTEGER NOT NULL REFERENCES users(id), assigned_at TEXT NOT NULL,
            released_at TEXT, release_reason TEXT, hold_until TEXT);
        CREATE UNIQUE INDEX one_open_per_imei ON assignments(imei) WHERE released_at IS NULL;
        CREATE INDEX assignments_assignee ON assignments(assignee_id) WHERE released_at IS NULL;
        CREATE TABLE alerts(id INTEGER PRIMARY KEY AUTOINCREMENT, to_user_id INTEGER NOT NULL REFERENCES users(id), kind TEXT NOT NULL, subject TEXT NOT NULL,
            imei TEXT, created_at TEXT NOT NULL, due_at TEXT, read_at TEXT);
        CREATE INDEX alerts_user ON alerts(to_user_id, read_at);
        """,
        """
        CREATE TABLE sop_versions(version INTEGER PRIMARY KEY, created_at TEXT NOT NULL, created_by INTEGER REFERENCES users(id), note TEXT NOT NULL);
        CREATE TABLE sop_steps(version INTEGER NOT NULL REFERENCES sop_versions(version), category TEXT NOT NULL, code TEXT NOT NULL, text TEXT NOT NULL,
            sort INTEGER NOT NULL, kind TEXT NOT NULL DEFAULT 'tick', optional INTEGER NOT NULL DEFAULT 0, choices TEXT, PRIMARY KEY(version, category, code));
        CREATE TRIGGER sop_steps_no_update BEFORE UPDATE ON sop_steps BEGIN SELECT RAISE(ABORT, 'checklist versions are never edited'); END;
        CREATE TRIGGER sop_steps_no_delete BEFORE DELETE ON sop_steps BEGIN SELECT RAISE(ABORT, 'checklist versions are never edited'); END;
        """,
        """
        CREATE TABLE followups(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, assignee_id INTEGER NOT NULL REFERENCES users(id), category TEXT NOT NULL,
            categories TEXT NOT NULL, sop_version INTEGER NOT NULL, opened_by INTEGER NOT NULL REFERENCES users(id), opened_at TEXT NOT NULL,
            closed_at TEXT, final_status TEXT, next_followup TEXT);
        CREATE UNIQUE INDEX one_open_followup ON followups(imei) WHERE closed_at IS NULL;
        CREATE INDEX followups_imei ON followups(imei);
        CREATE TABLE followup_steps(followup_id INTEGER NOT NULL REFERENCES followups(id), step_code TEXT NOT NULL, done INTEGER NOT NULL, note TEXT, choice TEXT,
            by_id INTEGER NOT NULL REFERENCES users(id), at TEXT NOT NULL, PRIMARY KEY(followup_id, step_code));
        CREATE TABLE followup_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, followup_id INTEGER NOT NULL REFERENCES followups(id), at TEXT NOT NULL,
            by_id INTEGER NOT NULL REFERENCES users(id), call_outcome TEXT, customer_said TEXT, device_status TEXT, pending_status TEXT, final_status TEXT,
            remarks TEXT, next_followup TEXT);
        CREATE TRIGGER entries_no_update BEFORE UPDATE ON followup_entries BEGIN SELECT RAISE(ABORT, 'entries are append-only'); END;
        CREATE TRIGGER entries_no_delete BEFORE DELETE ON followup_entries BEGIN SELECT RAISE(ABORT, 'entries are append-only'); END;
        """,
        """
        CREATE TABLE pauses(id INTEGER PRIMARY KEY AUTOINCREMENT, followup_id INTEGER NOT NULL REFERENCES followups(id), by_id INTEGER NOT NULL REFERENCES users(id),
            reason TEXT NOT NULL, remind_at TEXT NOT NULL, created_at TEXT NOT NULL, resumed_at TEXT, due_alerted_at TEXT, late_alerted_at TEXT);
        CREATE INDEX pauses_followup ON pauses(followup_id);
        """,
        """
        CREATE TABLE escalations(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, followup_id INTEGER NOT NULL REFERENCES followups(id),
            raised_by INTEGER NOT NULL REFERENCES users(id), to_user_id INTEGER NOT NULL REFERENCES users(id), cause TEXT NOT NULL, message TEXT NOT NULL,
            created_at TEXT NOT NULL, answered_by INTEGER REFERENCES users(id), answered_at TEXT, result TEXT);
        CREATE INDEX escalations_open ON escalations(to_user_id) WHERE answered_at IS NULL;
        """,
        """
        CREATE TABLE watches(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, owner_id INTEGER NOT NULL REFERENCES users(id), started_at TEXT NOT NULL,
            until TEXT NOT NULL, ended_at TEXT, outcome TEXT);
        CREATE UNIQUE INDEX one_open_watch ON watches(imei) WHERE ended_at IS NULL;
        """,
        """
        ALTER TABLE followup_entries ADD COLUMN sub_category TEXT;
        ALTER TABLE followup_entries ADD COLUMN solution TEXT;
        """,
        """
        CREATE TABLE tn_contacts(imei TEXT PRIMARY KEY, owner TEXT NOT NULL, address TEXT NOT NULL, mobile TEXT NOT NULL, read_at TEXT NOT NULL);
        """,
        """
        ALTER TABLE followup_entries ADD COLUMN action_bucket TEXT;
        ALTER TABLE followup_entries ADD COLUMN letter_status TEXT;
        ALTER TABLE followup_entries ADD COLUMN letter_date TEXT;
        CREATE TABLE category_confirm(imei TEXT PRIMARY KEY, category TEXT NOT NULL, by_user INTEGER NOT NULL REFERENCES users(id), at TEXT NOT NULL);
        """,
        """
        CREATE TABLE allowed_commands(id INTEGER PRIMARY KEY AUTOINCREMENT, label TEXT NOT NULL UNIQUE, text TEXT NOT NULL, who INTEGER NOT NULL, takes_file INTEGER NOT NULL, active INTEGER NOT NULL);
        CREATE TABLE command_batches(id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INTEGER NOT NULL, command_id INTEGER NOT NULL, at TEXT NOT NULL, total INTEGER NOT NULL, sent INTEGER NOT NULL DEFAULT 0, skipped INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, results TEXT NOT NULL DEFAULT '[]');
        CREATE TABLE command_log(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, user_id INTEGER NOT NULL, batch_id INTEGER, command_id INTEGER, label TEXT NOT NULL, at TEXT NOT NULL, outcome TEXT NOT NULL);
        CREATE INDEX command_log_imei ON command_log(imei, at);
        -- Reads from the SMS command reference, spaces removed. They ship switched off until one live test on a named device.
        INSERT INTO allowed_commands(label, text, who, takes_file, active) VALUES
          ('Get vehicle status', 'GETVSTATUS', 0, 0, 0), ('Get vehicle detail', 'GETVDETAIL', 0, 0, 0), ('Get vehicle info', 'GETVINFO', 0, 0, 0),
          ('Get server detail', 'GETSERVERDETAIL', 0, 0, 0), ('Get location', 'GETLOCATION', 0, 0, 0), ('Get operator', 'GETOPERATOR', 0, 0, 0),
          ('Set firmware (FOTA)', 'SETFOTA{fota},{file}', 1, 1, 0);
        """,
        """
        CREATE TABLE voice_notes(id TEXT PRIMARY KEY, user_id INTEGER NOT NULL, imei TEXT NOT NULL, lang TEXT NOT NULL, state TEXT NOT NULL, created_at TEXT NOT NULL,
            chunks INTEGER NOT NULL DEFAULT 0, bytes INTEGER NOT NULL DEFAULT 0, text_en TEXT, text_orig TEXT, error TEXT);
        ALTER TABLE followup_entries ADD COLUMN voice_en TEXT;
        ALTER TABLE followup_entries ADD COLUMN voice_orig TEXT;
        ALTER TABLE followup_entries ADD COLUMN voice_lang TEXT;
        """,
        """
        ALTER TABLE followup_entries ADD COLUMN tomorrow_category TEXT;
        CREATE TABLE device_first_seen(imei TEXT PRIMARY KEY, first_at TEXT NOT NULL);
        """,
        """
        -- You asked to use the Send command API: the six read commands (no reset, no firmware) are switched on. Admin can still turn any off in Settings.
        UPDATE allowed_commands SET active = 1 WHERE text IN ('GETVSTATUS', 'GETVDETAIL', 'GETVINFO', 'GETSERVERDETAIL', 'GETLOCATION', 'GETOPERATOR');
        """,
        """
        -- Two firmware updates, one command format: GSM = SETFOTA, GPS = SETMOTA. Both ship switched off.
        UPDATE allowed_commands SET label = 'Set GSM firmware (FOTA)' WHERE text = 'SETFOTA{fota},{file}';
        INSERT INTO allowed_commands(label, text, who, takes_file, active) VALUES('Set GPS firmware (MOTA)', 'SETMOTA{fota},{file}', 1, 1, 0);
        """,
        """
        -- The packets around a device's change (closed as live, went offline again, came online by itself), kept 30 days for the person following it up.
        CREATE TABLE device_snapshots(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, kind TEXT NOT NULL, at TEXT NOT NULL, owner_id INTEGER, summary TEXT, packets TEXT);
        CREATE INDEX ix_snap_imei ON device_snapshots(imei, at);
        """,
        """
        -- Pages an admin lets a Support person open (comma list: devices, reports, dealers, overview).
        ALTER TABLE users ADD COLUMN access TEXT NOT NULL DEFAULT '';
        """,
        """
        -- The device wants the firmware commands written with a space: SET FOTA ... and SET MOTA ... (still switched off or on as they were).
        UPDATE allowed_commands SET text = 'SET FOTA {fota},{file}' WHERE text = 'SETFOTA{fota},{file}';
        UPDATE allowed_commands SET text = 'SET MOTA {fota},{file}' WHERE text = 'SETMOTA{fota},{file}';
        """,
        """
        -- Commands sent by SMS from the company Android phone: paired phones (token kept as a hash), one-time pairing codes, and the queue of jobs.
        CREATE TABLE phones(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, token_hash TEXT NOT NULL UNIQUE, paired_by INTEGER NOT NULL, paired_at TEXT NOT NULL, last_seen TEXT, removed INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE phone_codes(code_hash TEXT PRIMARY KEY, created_by INTEGER NOT NULL, expires_at TEXT NOT NULL);
        CREATE TABLE sms_queue(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT NOT NULL, user_id INTEGER NOT NULL, command_id INTEGER NOT NULL, label TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, state TEXT NOT NULL, phone_id INTEGER, delivered_at TEXT, reply TEXT);
        CREATE INDEX ix_sms_state ON sms_queue(state, id);
        """,
    "ALTER TABLE sms_queue ADD COLUMN sim_slot INTEGER;",
    "ALTER TABLE sms_queue ADD COLUMN batch_id TEXT;",
    "ALTER TABLE users ADD COLUMN pending INTEGER NOT NULL DEFAULT 0;",
        "UPDATE allowed_commands SET who = 0 WHERE takes_file = 1;", // firmware updates are for every role; an admin still switches each command on // registered, waiting for an admin
        """
        -- Options people added to the follow-up dropdowns. status: 0 waiting for a lead or admin, 1 live, 2 removed.
        CREATE TABLE dropdown_options(id INTEGER PRIMARY KEY AUTOINCREMENT, list TEXT NOT NULL, value TEXT NOT NULL COLLATE NOCASE, scope TEXT NOT NULL,
            status INTEGER NOT NULL, added_by INTEGER NOT NULL, added_at TEXT NOT NULL, decided_by INTEGER, UNIQUE(list, scope, value));
        """,
        // one phone can be shared with the whole team; via_user is whose phone a queued SMS goes to
        "ALTER TABLE phones ADD COLUMN team INTEGER NOT NULL DEFAULT 0; ALTER TABLE sms_queue ADD COLUMN via_user INTEGER;",
        """
        -- Bulk firmware update: one row per run, per device, per thing that happened, and the newest version a device itself reported.
        CREATE TABLE update_runs(id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INTEGER NOT NULL, at TEXT NOT NULL, kind TEXT NOT NULL, parts TEXT NOT NULL, channel TEXT NOT NULL, state TEXT NOT NULL, finished_at TEXT);
        CREATE TABLE update_devices(run_id INTEGER NOT NULL REFERENCES update_runs(id), imei TEXT NOT NULL, state TEXT NOT NULL, step TEXT NOT NULL, part TEXT NOT NULL, slot INTEGER,
            attempts INTEGER NOT NULL DEFAULT 1, reason TEXT, gsm_before TEXT, gsm_after TEXT, mcu_before TEXT, mcu_after TEXT, files TEXT, job_id INTEGER, asks INTEGER NOT NULL DEFAULT 0,
            step_at TEXT, started_at TEXT, finished_at TEXT, PRIMARY KEY(run_id, imei));
        CREATE TABLE update_events(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id INTEGER NOT NULL, imei TEXT NOT NULL, at TEXT NOT NULL, source TEXT NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL, job_id INTEGER);
        CREATE INDEX ix_update_events ON update_events(run_id, imei, id);
        CREATE TABLE device_versions(imei TEXT NOT NULL, part TEXT NOT NULL, version TEXT NOT NULL, at TEXT NOT NULL, source TEXT NOT NULL, PRIMARY KEY(imei, part));
        INSERT OR IGNORE INTO allowed_commands(label, text, who, takes_file, active) VALUES('Firmware update: GSM version', 'GETVDETAILS', 1, 0, 1);
        INSERT OR IGNORE INTO allowed_commands(label, text, who, takes_file, active) VALUES('Firmware update: MCU version', 'GETMCU', 1, 0, 1);
        """,
        // the make of each SIM card already looked up, for showing it (a firmware send still asks the service)
        "CREATE TABLE sim_makes(iccid TEXT PRIMARY KEY, make TEXT NOT NULL);",
        // keys of the read-only data API: only the hash of a key is kept
        "CREATE TABLE api_keys(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, key_hash TEXT NOT NULL UNIQUE, created_at TEXT NOT NULL, created_by INTEGER, last_used TEXT, removed INTEGER NOT NULL DEFAULT 0);",
        // firmware runs: the file a device older than it gets first, before the target (null = one step)
        "ALTER TABLE update_runs ADD COLUMN first_file TEXT;",
        // help requests: replies that keep one open, and how it ended ('fixed' or 'closed'; older answered ones have none)
        "CREATE TABLE escalation_replies(id INTEGER PRIMARY KEY AUTOINCREMENT, escalation_id INTEGER NOT NULL, user_id INTEGER NOT NULL, at TEXT NOT NULL, text TEXT NOT NULL); ALTER TABLE escalations ADD COLUMN ended TEXT;",
    ];

    bool ready; // set once the database exists and is migrated: from then on a vanished file is an error, never a quiet new empty database

    public SqliteConnection Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = ready ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate }.ToString());
        try
        {
            c.Open();
            using var p = c.CreateCommand();
            p.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            p.ExecuteNonQuery();
            return c;
        }
        catch { c.Dispose(); SqliteConnection.ClearAllPools(); throw; } // a damaged file must not stay held open
    }

    /// <summary>Why the database could not be opened, in words for a person; null while it works.</summary>
    public string? Problem { get; private set; }

    /// <summary>Opens and migrates without throwing. A damaged or locked file is left exactly as it is (a person decides what to do with it),
    /// the follow-up features answer 503, and monitoring carries on.</summary>
    public bool TryMigrate()
    {
        try { Migrate(); Problem = null; return true; }
        catch (SqliteException e)
        {
            Problem = "The follow-up database could not be opened (" + e.Message.Split('\n')[0] + "). Monitoring is not affected. " +
                      "The file is untouched; restore the newest copy from the data\\backups folder (stop the app first) or ask whoever looks after this PC.";
            return false;
        }
    }

    public void Migrate()
    {
        var backups = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "backups");
        if (!File.Exists(Path) && Directory.Exists(backups) && Directory.GetFiles(backups, "followup-*.db").Length > 0)
            throw new SqliteException("followup.db is missing but backup copies exist in data\\backups: nothing was created, restore the newest copy (stop the app first)", 14);
        using var c = Open();
        using var v = c.CreateCommand(); v.CommandText = "PRAGMA user_version";
        var have = Convert.ToInt32(v.ExecuteScalar(), CultureInfo.InvariantCulture);
        for (var i = have; i < Migrations.Length; i++)
        {
            using var tx = c.BeginTransaction();
            using var m = c.CreateCommand(); m.Transaction = tx; m.CommandText = Migrations[i]; m.ExecuteNonQuery();
            using var u = c.CreateCommand(); u.Transaction = tx; u.CommandText = $"PRAGMA user_version = {i + 1}"; u.ExecuteNonQuery();
            tx.Commit();
        }
        ready = true;
    }

    public string Setting(string key, string fallback)
    {
        using var c = Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT value FROM settings WHERE key = $k"; q.Parameters.AddWithValue("$k", key);
        return q.ExecuteScalar() as string ?? fallback;
    }

    public void SetSetting(string key, string value)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v";
        q.Parameters.AddWithValue("$k", key); q.Parameters.AddWithValue("$v", value);
        q.ExecuteNonQuery();
    }

    /// <summary>Sortable UTC text for every time column.</summary>
    public static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}

/// <summary>One line per data-changing action. The table refuses UPDATE and DELETE.</summary>
public sealed class Audit(FollowupDb db)
{
    public void Write(long? userId, string action, string? imei, string? detail, DateTimeOffset? at = null)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO audit(at, user_id, action, imei, detail) VALUES($at, $u, $a, $i, $d)";
        q.Parameters.AddWithValue("$at", FollowupDb.Stamp(at ?? DateTimeOffset.UtcNow));
        q.Parameters.AddWithValue("$u", (object?)userId ?? DBNull.Value);
        q.Parameters.AddWithValue("$a", action);
        q.Parameters.AddWithValue("$i", (object?)imei ?? DBNull.Value);
        q.Parameters.AddWithValue("$d", (object?)detail ?? DBNull.Value);
        q.ExecuteNonQuery();
    }
}
