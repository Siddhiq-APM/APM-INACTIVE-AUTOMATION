using Microsoft.Data.Sqlite;

namespace ApmIa;

public sealed record VoiceText(string English, string Original);
public sealed record VoiceState(string Id, string State, string Lang, string? English, string? Original, string? Error);

public interface IVoiceEngine { Task<VoiceText> TranscribeAsync(string audioPath, string lang, CancellationToken ct); }

/// <summary>Voice notes: a person records on their own PC, the audio travels in small chunks (the relay allows 8 KB bodies), and one job at a time turns it into text on the monitoring PC.
/// The audio file is deleted as soon as the text is made. Only devices the person holds.</summary>
public sealed class VoiceService
{
    public const int ChunkMax = 5 * 1024, ChunksMax = 150; // 150 x 5 KB covers 3 minutes of speech at about 16 kbit/s
    public static readonly string[] Languages = ["ta", "ta-same", "hi", "hi-same", "en"]; // "-same": write it in the language spoken, no English
    readonly FollowupDb db; readonly AssignmentService assignments; readonly IVoiceEngine engine; readonly string dir; readonly Func<DateTimeOffset> clock;
    readonly object gate = new(); Task worker = Task.CompletedTask; bool pumping;

    public VoiceService(FollowupDb db, AssignmentService assignments, IVoiceEngine engine, string dataDir, Func<DateTimeOffset>? clock = null)
    {
        (this.db, this.assignments, this.engine) = (db, assignments, engine);
        dir = Path.Combine(dataDir, "voice", "audio"); this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Directory.CreateDirectory(dir);
        using var c = db.Open(); using var q = c.CreateCommand(); // anything the server stopped under is not resumed
        q.CommandText = "UPDATE voice_notes SET state = 'failed', error = 'The app restarted. Record it again.' WHERE state IN ('uploading', 'queued', 'working')"; q.ExecuteNonQuery();
        foreach (var f in Directory.GetFileSystemEntries(dir)) { try { if (Directory.Exists(f)) Directory.Delete(f, true); else File.Delete(f); } catch (IOException) { } }
    }

    static bool Held(AssignmentService a, Session s, string imei) => s.Role is Role.Lead or Role.Admin || a.OpenFor(imei)?.AssigneeId == s.UserId;
    string Folder(string id) => Path.Combine(dir, id);

    (string Imei, long UserId, string State, int Chunks, long Bytes, string Lang)? Row(string id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT imei, user_id, state, chunks, bytes, lang FROM voice_notes WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader(); return r.Read() ? (r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4), r.GetString(5)) : null;
    }

    (string Imei, long UserId, string State, int Chunks, long Bytes, string Lang) Mine(Session s, string id)
    {
        var r = Row(id) ?? throw new ClaimRefused("No such voice note.");
        if (r.UserId != s.UserId) throw new ForbiddenException("That voice note belongs to someone else.");
        return r;
    }

    void Sweep()
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id FROM voice_notes WHERE state = 'uploading' AND created_at < $t"; q.Parameters.AddWithValue("$t", FollowupDb.Stamp(clock().AddMinutes(-10)));
        var old = new List<string>(); using (var r = q.ExecuteReader()) while (r.Read()) old.Add(r.GetString(0));
        foreach (var id in old)
        {
            try { if (Directory.Exists(Folder(id))) Directory.Delete(Folder(id), true); } catch (IOException) { }
            using var u = c.CreateCommand(); u.CommandText = "UPDATE voice_notes SET state = 'failed', error = 'The upload took too long. Record it again.' WHERE id = $i"; u.Parameters.AddWithValue("$i", id); u.ExecuteNonQuery();
        }
    }

    public string Begin(Session s, string imei, string lang)
    {
        if (!Languages.Contains(lang)) throw new ClaimRefused("Choose Tamil, Hindi or English.");
        if (!Imports.IsImei(imei) || !Held(assignments, s, imei)) throw new ForbiddenException("Voice notes are for the devices you hold.");
        Sweep();
        using (var c0 = db.Open()) using (var q0 = c0.CreateCommand())
        {
            q0.CommandText = "SELECT COUNT(*) FROM voice_notes WHERE user_id = $u AND state IN ('uploading', 'queued', 'working')"; q0.Parameters.AddWithValue("$u", s.UserId);
            if ((long)q0.ExecuteScalar()! >= 2) throw new ClaimRefused("You already have recordings being sent or written down. Wait for them to finish.");
        }
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Folder(id));
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO voice_notes(id, user_id, imei, lang, state, created_at) VALUES($i, $u, $m, $l, 'uploading', $t)";
        q.Parameters.AddWithValue("$i", id); q.Parameters.AddWithValue("$u", s.UserId); q.Parameters.AddWithValue("$m", imei); q.Parameters.AddWithValue("$l", lang); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(clock()));
        q.ExecuteNonQuery();
        return id;
    }

    public void Chunk(Session s, string id, int index, byte[] data)
    {
        var r = Mine(s, id);
        if (!Held(assignments, s, r.Imei)) throw new ForbiddenException("Voice notes are for the devices you hold.");
        if (r.State != "uploading") throw new ClaimRefused("This recording is no longer being uploaded.");
        if (data.Length is 0 or > ChunkMax) throw new ClaimRefused($"Each part must be 1 byte to {ChunkMax / 1024} KB.");
        if (index != r.Chunks) throw new ClaimRefused("A part is missing or out of order. Record it again.");
        if (index >= ChunksMax) throw new ClaimRefused("A recording can be at most 3 minutes.");
        File.WriteAllBytes(Path.Combine(Folder(id), index.ToString("D4") + ".part"), data);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE voice_notes SET chunks = chunks + 1, bytes = bytes + $b WHERE id = $i"; q.Parameters.AddWithValue("$b", data.Length); q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery();
    }

    public void Finish(Session s, string id, int chunkCount)
    {
        var r = Mine(s, id);
        if (!Held(assignments, s, r.Imei)) throw new ForbiddenException("Voice notes are for the devices you hold.");
        if (r.State != "uploading") throw new ClaimRefused("This recording is no longer being uploaded.");
        if (chunkCount != r.Chunks || chunkCount == 0) throw new ClaimRefused("Some parts did not arrive. Record it again.");
        var file = Path.Combine(dir, id + ".audio");
        using (var o = File.Create(file)) for (var i = 0; i < chunkCount; i++) { var p = Path.Combine(Folder(id), i.ToString("D4") + ".part"); if (!File.Exists(p)) { o.Close(); File.Delete(file); throw new ClaimRefused("Some parts did not arrive. Record it again."); } o.Write(File.ReadAllBytes(p)); }
        Directory.Delete(Folder(id), true);
        if (!LooksLikeAudio(file)) { File.Delete(file); Set(id, "failed", null, null, "That is not a recording the page made. Record it again."); throw new ClaimRefused("That is not a recording the page made. Record it again."); }
        using (var c = db.Open()) using (var q = c.CreateCommand()) { q.CommandText = "UPDATE voice_notes SET state = 'queued' WHERE id = $i"; q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery(); }
        Pump();
    }

    /// <summary>Only what a browser's recorder produces: WebM/Matroska, Ogg, MP4/M4A or WAV. Anything else (a playlist, a script) never reaches the converter.</summary>
    public static bool LooksLikeAudio(string file)
    {
        var h = new byte[12]; using var f = File.OpenRead(file); if (f.Read(h) < 12) return false;
        return h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3 || h[0] == 'O' && h[1] == 'g' && h[2] == 'g' && h[3] == 'S' || h[4] == 'f' && h[5] == 't' && h[6] == 'y' && h[7] == 'p' || h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F';
    }

    void Pump()
    {
        lock (gate) { if (pumping) return; pumping = true; worker = Task.Run(Loop); }
    }

    async Task Loop()
    {
        while (true)
        {
            string? id = null, lang = null;
            using (var c = db.Open()) using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT id, lang FROM voice_notes WHERE state = 'queued' ORDER BY created_at, rowid LIMIT 1";
                using var r = q.ExecuteReader(); if (r.Read()) { id = r.GetString(0); lang = r.GetString(1); }
            }
            if (id is null) { lock (gate) { pumping = false; } return; }
            Set(id, "working", null, null, null);
            var file = Path.Combine(dir, id + ".audio");
            try { using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10)); var t = await engine.TranscribeAsync(file, lang!, limit.Token); Set(id, "done", t.English, t.Original, null); }
            catch (Exception e) { Set(id, "failed", null, null, e is ClaimRefused ? e.Message : "The voice engine could not read this recording."); }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }
    }

    void Set(string id, string state, string? en, string? orig, string? err)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE voice_notes SET state = $s, text_en = $e, text_orig = $o, error = $x WHERE id = $i";
        q.Parameters.AddWithValue("$s", state); q.Parameters.AddWithValue("$e", (object?)en ?? DBNull.Value); q.Parameters.AddWithValue("$o", (object?)orig ?? DBNull.Value);
        q.Parameters.AddWithValue("$x", (object?)err ?? DBNull.Value); q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery();
    }

    public VoiceState State(Session s, string id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT user_id, state, lang, text_en, text_orig, error FROM voice_notes WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader();
        if (!r.Read()) throw new ClaimRefused("No such voice note.");
        if (r.GetInt64(0) != s.UserId && s.Role == Role.Support) throw new ForbiddenException("That voice note belongs to someone else.");
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new(id, r.GetString(1), r.GetString(2), S(r, 3), S(r, 4), S(r, 5));
    }

    /// <summary>Waits until the queue is empty (tests).</summary>
    public Task Idle() { lock (gate) return worker; }
}

/// <summary>Testing only: a fixed answer, so the Record button can be tried without the model.</summary>
public sealed class CannedVoiceEngine : IVoiceEngine
{
    public Task<VoiceText> TranscribeAsync(string audioPath, string lang, CancellationToken ct) => Task.FromResult(new VoiceText("Customer says the device was removed for service.", "Canned original text (" + lang + ")"));
}
