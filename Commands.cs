using Microsoft.Data.Sqlite;

namespace ApmIa;

/// <summary>One command a person may send through APM Connect. Who = the lowest role that may send it (0 Support, 1 Lead, 2 Admin).</summary>
public sealed record AllowedCommand(int Id, string Label, string Text, int Who, bool TakesFile, bool Active);

/// <summary>Command text is sent as one token: no space, tab or line break of any kind, so it cannot be altered on the way.</summary>
public static class CommandText
{
    public const int MaxLength = 160;
    public const string FileMark = "{file}";
    /// <summary>The only spaces allowed: the fixed words of the two firmware commands, which the device wants written "SET FOTA ..." and "SET MOTA ...". Everything after them has none.</summary>
    public static readonly string[] SpacedStarts = ["SET FOTA ", "SET MOTA "];

    public static string? Check(string? text, bool takesFile = false)
    {
        if (string.IsNullOrEmpty(text)) return "Enter the command.";
        if (text.Length > MaxLength) return $"Command can be at most {MaxLength} characters.";
        var body = text;
        foreach (var p in SpacedStarts) if (text.StartsWith(p, StringComparison.Ordinal)) { body = text[p.Length..]; break; }
        foreach (var ch in body)
        {
            if (char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060') return "Command cannot contain spaces.";
            if (char.IsControl(ch)) return "Command cannot contain control characters.";
        }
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
        q.CommandText = "SELECT id, label, text, who, takes_file, active FROM allowed_commands WHERE who <= $r " + (activeOnly ? "AND active = 1 " : "") + "ORDER BY label";
        q.Parameters.AddWithValue("$r", (int)viewer);
        using var r = q.ExecuteReader(); var all = new List<AllowedCommand>();
        while (r.Read()) all.Add(Row(r));
        return all;
    }

    public AllowedCommand? Get(int id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, label, text, who, takes_file, active FROM allowed_commands WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader(); return r.Read() ? Row(r) : null;
    }

    /// <summary>Admin only: the one reserved "Custom (admin)" command, set to the text typed. Sending it then goes through the same checks, log and batch as any other command.</summary>
    public const string CustomLabel = "Custom (admin)";
    static readonly string[] Dangerous = ["MRESET", "VRESET", "SETDEFAULT", "SETDFTP"];
    public AllowedCommand SaveCustom(Session s, string? text)
    {
        if (s.Role != Role.Admin) throw new ForbiddenException("Only an admin can send a custom command.");
        text = (text ?? "").Trim();
        if (CommandText.Check(text) is { } err) throw new ClaimRefused(err);
        if (Dangerous.Any(d => text.Contains(d, StringComparison.OrdinalIgnoreCase))) throw new ClaimRefused("That command resets or re-programs the device and cannot be sent from here.");
        var id = List(Role.Admin).FirstOrDefault(x => x.Label == CustomLabel)?.Id ?? 0;
        return Save(s, new(id, CustomLabel, text, 2, false, true));
    }

    static void RequireManager(Session s) { if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or admin can manage commands."); }

    public AllowedCommand Save(Session s, AllowedCommand c)
    {
        RequireManager(s);
        var label = (c.Label ?? "").Trim();
        if (label.Length is 0 or > 60) throw new ClaimRefused("Label must be 1 to 60 characters.");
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
