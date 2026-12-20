using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Voice notes: chunked upload, one job at a time, audio removed after, only for the person who recorded it.</summary>
static class VoiceTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static readonly byte[] Magic = [0x1A, 0x45, 0xDF, 0xA3];
    const string Imei = "861329084271502", Other = "861329084271503";
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class FakeEngine : IVoiceEngine
    {
        public List<string> Order = []; public int Running, MaxRunning; public bool Fail; public List<string> Files = [];
        public async Task<VoiceText> TranscribeAsync(string audioPath, string lang, CancellationToken ct)
        {
            Files.Add(audioPath); T.True(File.Exists(audioPath), "the audio exists while it is transcribed");
            MaxRunning = Math.Max(MaxRunning, ++Running); Order.Add(((char)File.ReadAllBytes(audioPath)[4]).ToString()); await Task.Delay(30, ct); Running--;
            if (Fail) throw new InvalidOperationException("secret path " + audioPath);
            return new("English " + lang, "Original " + lang);
        }
    }

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "voice-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { foreach (var i in new[] { Imei, Other }) { s.Devices.Add(new Device(i, "V", T0)); s.Categories[i] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var assign = new AssignmentService(db, store, new AlertService(db));
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sue", Role.Support); var lead = U("lena", Role.Lead);
        assign.AssignDevice(lead, Imei, a.UserId, T0);
        var now = T0; var eng = new FakeEngine(); var svc = new VoiceService(db, assign, eng, dir, () => now);
        async Task<string> Note(Session s, string text, string lang = "ta")
        { var id = svc.Begin(s, Imei, lang); svc.Chunk(s, id, 0, [.. Magic, .. System.Text.Encoding.UTF8.GetBytes(text.PadRight(10, (char)95))]); svc.Finish(s, id, 1); return id; }
        string? Refused(Action f) { try { f(); return null; } catch (ClaimRefused e) { return e.Message; } }

        var denied = false; try { svc.Begin(b, Imei, "ta"); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "support cannot record for a device they do not hold");
        T.True(Refused(() => svc.Begin(a, Imei, "fr")) is not null, "only Tamil, Hindi and English");

        var id1 = svc.Begin(a, Imei, "ta");
        T.True(Refused(() => svc.Chunk(a, id1, 1, [1])) is not null, "a chunk out of order is refused");
        T.True(Refused(() => svc.Chunk(a, id1, 0, new byte[6 * 1024])) is not null, "a 6 KB chunk is refused");
        T.True(Refused(() => svc.Chunk(a, id1, 0, [])) is not null, "an empty chunk is refused");
        svc.Chunk(a, id1, 0, [.. Magic, 65]); svc.Chunk(a, id1, 1, [66, 67, 68, 69, 70, 71, 72, 73]);
        T.True(Refused(() => svc.Finish(a, id1, 3)) is not null, "a missing chunk is refused at finish");
        var forbidden = false; try { svc.Chunk(b, id1, 2, [1]); } catch (ForbiddenException) { forbidden = true; }
        T.True(forbidden, "another person cannot add to someone's upload");
        svc.Finish(a, id1, 2); await svc.Idle();
        var s1 = svc.State(a, id1);
        T.Equal("done", s1.State, "done"); T.Equal("English ta", s1.English, "English text"); T.Equal("Original ta", s1.Original, "original text");
        T.True(!Directory.GetFiles(Path.Combine(dir, "voice", "audio")).Any() && !Directory.GetDirectories(Path.Combine(dir, "voice", "audio")).Any(), "no audio is left behind");
        var peek = false; try { svc.State(b, id1); } catch (ForbiddenException) { peek = true; }
        T.True(peek, "another support user cannot read it");
        T.Equal("done", svc.State(lead, id1).State, "a lead can");

        // two queued notes run one after the other, oldest first
        var n1 = await Note(a, "1x", "hi"); var n2 = await Note(a, "2x", "en"); await svc.Idle();
        T.Equal(1, eng.MaxRunning, "one job at a time"); T.Equal("12", string.Join("", eng.Order.TakeLast(2)), "in the order recorded");
        T.Equal("English en", svc.State(a, n2).English, "English note");

        // a failing engine gives a short message, never the path, and leaves no audio
        eng.Fail = true; var f = await Note(a, "3x"); await svc.Idle();
        var fs = svc.State(a, f); T.Equal("failed", fs.State, "failed"); T.False((fs.Error ?? "").Contains("secret"), "no path in the message");
        T.False(File.Exists(eng.Files[^1]), "no audio after a failure");

        // an old unfinished upload is dropped
        var old = svc.Begin(a, Imei, "ta"); now = T0.AddMinutes(11); svc.Begin(a, Imei, "ta");
        T.Equal("failed", svc.State(a, old).State, "an unfinished upload older than 10 minutes is dropped");
        T.True(Refused(() => svc.Chunk(a, old, 0, [1])) is not null, "and takes no more parts");

        // only recordings the page makes; a playlist never reaches the converter
        var evil = svc.Begin(a, Imei, "ta"); svc.Chunk(a, evil, 0, System.Text.Encoding.ASCII.GetBytes("#EXTM3U\nfile /etc/passwd extra")); 
        T.True(Refused(() => svc.Finish(a, evil, 1)) is not null, "a file that is not audio is refused"); T.Equal("failed", svc.State(a, evil).State, "and marked failed");
        T.False(Directory.GetFiles(Path.Combine(dir, "voice", "audio")).Any(), "nothing left on disk");
        // at most two at a time per person
        now = T0.AddMinutes(30); var p1 = svc.Begin(a, Imei, "ta"); var p2 = svc.Begin(a, Imei, "ta");
        T.True(Refused(() => svc.Begin(a, Imei, "ta")) is not null, "a third unfinished recording is refused");
        // losing the device ends the upload
        assign.AssignDevice(lead, Imei, b.UserId, T0);
        var lost = false; try { svc.Chunk(a, p1, 0, [.. Magic, 1, 2, 3, 4, 5, 6, 7, 8]); } catch (ForbiddenException) { lost = true; }
        T.True(lost, "a person who no longer holds the device cannot add parts");

        // a restart does not resume anything
        var ghost = svc.Begin(b, Imei, "ta"); var again = new VoiceService(db, assign, eng, dir, () => now);
        T.Equal("failed", again.State(b, ghost).State, "an upload cut by a restart is marked failed");
    }
}
