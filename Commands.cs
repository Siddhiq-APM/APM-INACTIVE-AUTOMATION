using Microsoft.Data.Sqlite;

namespace ApmIa;

/// <summary>One command a person may send through APM Connect. Who = the lowest role that may send it (0 Support, 1 Lead, 2 Admin).</summary>
public sealed record AllowedCommand(int Id, string Label, string Text, int Who, bool TakesFile, bool Active, string? File = null);

/// <summary>Command text: ordinary spaces are fine (SET SLEEP 30,90); tabs, line breaks, odd or invisible spaces and control characters are not, so it cannot be altered on the way.</summary>
public static class CommandText
{
    public const int MaxLength = 160;
    public const string FileMark = "{file}";
    /// <summary>Never sent from here, with or without spaces inside the name.</summary>
    static readonly string[] Dangerous = ["MRESET", "VRESET", "SETDEFAULT", "SETDFTP"];
    /// <summary>The one reset-named command that is allowed: it restarts the device and keeps its settings. Exactly this name, for a lead or admin, one device at a time.</summary>
    public static bool IsRestart(string? text) => string.Equals(text, "SETVRESET", StringComparison.OrdinalIgnoreCase);

    public static string? Check(string? text, bool takesFile = false)
    {
        if (string.IsNullOrEmpty(text)) return "Enter the command.";
        if (text.Length > MaxLength) return $"Command can be at most {MaxLength} characters.";
        if (text[0] == ' ' || text[^1] == ' ') return "Command cannot start or end with a space.";
        foreach (var ch in text)
        {
            if (ch != ' ' && char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060') return "Command cannot contain tabs, line breaks or hidden spaces.";
            if (char.IsControl(ch)) return "Command cannot contain control characters.";
        }
        if (!IsRestart(text) && Dangerous.Any(d => text.Replace(" ", "").Contains(d, StringComparison.OrdinalIgnoreCase))) return "That command resets or re-programs the device and cannot be sent from here.";
        var marks = text.Split(FileMark).Length - 1;
        if (takesFile && marks != 1) return "A firmware command needs exactly one {file} where the file name goes.";
        if (!takesFile && marks != 0) return "{file} can only be used in a firmware command.";
        return null;
    }
}

public sealed class CommandStore(FollowupDb db, Audit audit)
{
    static AllowedCommand Row(SqliteDataReader r) => new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4) != 0, r.GetInt32(5) != 0);

    public List<AllowedCommand> List(Role viewer, bool activeOnly = false)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, label, text, who, takes_file, active FROM allowed_commands WHERE who <= $r " + (activeOnly ? "AND active = 1 " : "") + "AND label NOT LIKE 'Custom%' ORDER BY label";
        q.Parameters.AddWithValue("$r", (int)viewer);
        using var r = q.ExecuteReader(); var all = new List<AllowedCommand>();
        while (r.Read()) all.Add(Row(r));
        return all;
    }

    public AllowedCommand? Get(int id)
    {
        if (id < 0) return typed.GetValueOrDefault(id);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, label, text, who, takes_file, active FROM allowed_commands WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader(); return r.Read() ? Row(r) : null;
    }

    /// <summary>Anyone may type a command. Each distinct text is kept as its own command (labelled with the text, so the log says what went out);
    /// sending it then goes through the same checks, device rules, log and batch as any other. A typed firmware command carries the FTP login,
    /// so it is kept in memory only (negative id) and never written to the database.</summary>
    public const string CustomLabel = "Custom";
    // ponytail: typed firmware is lost on restart and never pruned; a queued SMS for it is then refused and typed again.
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, AllowedCommand> typed = new();
    public AllowedCommand SaveCustom(Session s, string? text)
    {
        text = (text ?? "").Trim();
        if (CommandText.Check(text) is { } err) throw new ClaimRefused(err);
        var squeezed = text.Replace(" ", "");
        var firmware = squeezed.Contains("FOTA", StringComparison.OrdinalIgnoreCase) || squeezed.Contains("MOTA", StringComparison.OrdinalIgnoreCase);
        // A firmware command carries the FTP login: the label, which is logged, never shows its text.
        // A long label is longer than "Custom: " plus any short text, so typing one command's label can never land on another command.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12];
        var label = firmware ? CustomLabel + " firmware: " + hash : CustomLabel + ": " + (text.Length <= 50 ? text : text[..38] + "… " + hash);
        if (firmware)
        {
            if (typed.Values.FirstOrDefault(c => c.Text == text) is { } same) return same;
            var made = new AllowedCommand(-System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue), label, text, 0, false, true);
            typed[made.Id] = made;
            return made;
        }
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO allowed_commands(label, text, who, takes_file, active) VALUES($l, $t, $w, 0, 1) ON CONFLICT(label) DO UPDATE SET active = 1 WHERE text = $t RETURNING id"; // never rewrites a command someone may have queued
        q.Parameters.AddWithValue("$l", label); q.Parameters.AddWithValue("$t", text); q.Parameters.AddWithValue("$w", 0);
        var id = q.ExecuteScalar() is long n ? (int)n : throw new ClaimRefused("Another command already has that name. Change the text slightly.");
        return new(id, label, text, 0, false, true);
    }

    /// <summary>A firmware command that carries its own file name, for the step before the normal target. Kept in memory like a typed one.</summary>
    public AllowedCommand WithFile(string text, string file)
    {
        if (typed.Values.FirstOrDefault(c => c.Text == text && c.File == file) is { } same) return same;
        var made = new AllowedCommand(-System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue), "Set GSM firmware, first step " + file, text, 0, true, true, file);
        typed[made.Id] = made;
        return made;
    }

    static void RequireManager(Session s) { if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or admin can manage commands."); }

    public AllowedCommand Save(Session s, AllowedCommand c)
    {
        RequireManager(s);
        var label = (c.Label ?? "").Trim();
        if (label.Length is 0 or > 60) throw new ClaimRefused("Label must be 1 to 60 characters.");
        if (label.StartsWith(CustomLabel, StringComparison.OrdinalIgnoreCase)) throw new ClaimRefused("A label cannot start with \"Custom\": that name is used for typed commands.");
        if (c.Who is < 0 or > 2) throw new ClaimRefused("Choose who may send it.");
        if (CommandText.Check(c.Text, c.TakesFile) is { } err) throw new ClaimRefused(err);
        // Only an admin may keep a command that no one else can send.
        if (c.Who == 2 && s.Role != Role.Admin) throw new ForbiddenException("Only an admin can make a command admin-only.");
        if (c.Id != 0 && Get(c.Id) is { Who: 2 } && s.Role != Role.Admin) throw new ForbiddenException("Only an admin can change an admin-only command.");
        try
        {
            using var cn = db.Open(); using var q = cn.CreateCommand();
            q.CommandText = c.Id == 0
                ? "INSERT INTO allowed_commands(label, text, who, takes_file, active) VALUES($l, $t, $w, $f, $a) RETURNING id"
                : "UPDATE allowed_commands SET label = $l, text = $t, who = $w, takes_file = $f, active = $a WHERE id = $id RETURNING id";
            q.Parameters.AddWithValue("$l", label); q.Parameters.AddWithValue("$t", c.Text); q.Parameters.AddWithValue("$w", c.Who);
            q.Parameters.AddWithValue("$f", c.TakesFile ? 1 : 0); q.Parameters.AddWithValue("$a", c.Active ? 1 : 0); q.Parameters.AddWithValue("$id", c.Id);
            var id = q.ExecuteScalar() is long l ? (int)l : throw new ClaimRefused("No such command.");
            audit.Write(s.UserId, c.Id == 0 ? "command.add" : "command.edit", null, label); // the label only, never the text
            return c with { Id = id, Label = label };
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new ClaimRefused("A command with that label already exists."); }
    }

    public void Delete(Session s, int id)
    {
        RequireManager(s);
        var c = Get(id) ?? throw new ClaimRefused("No such command.");
        if (c.Who == 2 && s.Role != Role.Admin) throw new ForbiddenException("Only an admin can delete an admin-only command.");
        using var cn = db.Open(); using var q = cn.CreateCommand(); q.CommandText = "DELETE FROM allowed_commands WHERE id = $i"; q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery();
        audit.Write(s.UserId, "command.delete", null, c.Label);
    }

    public void SetActive(Session s, int id, bool on)
    {
        RequireManager(s);
        var c = Get(id) ?? throw new ClaimRefused("No such command.");
        if (c.Who == 2 && s.Role != Role.Admin) throw new ForbiddenException("Only an admin can switch an admin-only command.");
        using var cn = db.Open(); using var q = cn.CreateCommand(); q.CommandText = "UPDATE allowed_commands SET active = $a WHERE id = $i"; q.Parameters.AddWithValue("$a", on ? 1 : 0); q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery();
        audit.Write(s.UserId, on ? "command.on" : "command.off", null, c.Label);
    }
}
