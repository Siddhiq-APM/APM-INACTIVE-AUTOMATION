using System.IO.Compression;
using System.Security.Cryptography;
using ApmIa;

/// <summary>The Whisper engine's commands, the loop clean-up, and the installer's checksum rule.</summary>
static class VoiceEngineTests
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class Runner : IProcessRunner
    {
        public List<(string Exe, string[] Args)> Calls = []; public int FailExe = -1; public string Text = "hello"; public bool WavSeen;
        public Task<(int, string)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        {
            Calls.Add((Path.GetFileName(exe), [.. args]));
            if (Path.GetFileName(exe) == "ffmpeg.exe") { File.WriteAllText(args[^1], "wav"); WavSeen = true; }
            return Task.FromResult((Calls.Count == FailExe ? 1 : 0, Calls.Count == FailExe ? "" : Text + " " + Calls.Count));
        }
    }

    static byte[] Zip(params (string Name, string Body)[] files)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) foreach (var (n, b) in files) { var e = z.CreateEntry(n); using var w = new StreamWriter(e.Open()); w.Write(b); }
        return ms.ToArray();
    }
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    sealed class Serve(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue(r.RequestUri!.AbsoluteUri, out var b) ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(b) } : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    static async Task RunAsync()
    {
        T.Equal("The customer said it is not working.", WhisperEngine.Clean("The customer said it is not working. The customer said it is not working. The customer said it is not working."), "a phrase repeated to the end is kept once");
        T.Equal("not now but later", WhisperEngine.Clean("not now but   later"), "spaces are tidied, normal text is left alone");
        T.Equal("no no", WhisperEngine.Clean("no no"), "a short double is left alone");

        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "veng-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(dir, "voice", "bin"));
        var run = new Runner(); var eng = new WhisperEngine(dir, run);
        var audio = Path.Combine(dir, "a.audio"); File.WriteAllText(audio, "x");
        var notReady = false; try { await eng.TranscribeAsync(audio, "ta", default); } catch (ClaimRefused e) { notReady = e.Message.Contains("not installed"); }
        T.True(notReady, "not installed gives a plain message");
        foreach (var f in new[] { "bin\\ffmpeg.exe", "bin\\whisper-cli.exe", "ggml-medium.bin" }) File.WriteAllText(Path.Combine(dir, "voice", f), "x");

        var t = await eng.TranscribeAsync(audio, "ta", default);
        T.Equal(3, run.Calls.Count, "ffmpeg, translate, transcribe");
        T.True(run.Calls[1].Args.Contains("-tr") && run.Calls[1].Args.Contains("ta") && !run.Calls[2].Args.Contains("-tr") && run.Calls[2].Args.Contains("ta"), "Tamil: translate for English, transcribe for the original");
        T.True(t.English != t.Original, "two different texts"); T.False(File.Exists(audio + ".wav"), "the converted file is deleted");
        run.Calls.Clear(); var en = await eng.TranscribeAsync(audio, "en", default);
        T.Equal(2, run.Calls.Count, "English: ffmpeg and one pass"); T.True(!run.Calls[1].Args.Contains("-tr") && en.English == en.Original, "same text for both");
        run.Calls.Clear(); await eng.TranscribeAsync(audio, "hi", default); T.True(run.Calls[1].Args.Contains("hi") && run.Calls[1].Args.Contains("-tr"), "Hindi works like Tamil");
        run.Calls.Clear(); var same = await eng.TranscribeAsync(audio, "ta-same", default);
        T.Equal(2, run.Calls.Count, "Tamil to Tamil: ffmpeg and one pass"); T.True(!run.Calls[1].Args.Contains("-tr") && run.Calls[1].Args.Contains("ta") && !run.Calls[1].Args.Contains("ta-same") && same.English == same.Original, "spoken language kept, no translation");
        T.True(run.Calls.All(c => !c.Args.Any(a => a.Contains(' ') && a.StartsWith("-"))), "arguments go as a list, not a command line");

        run.Calls.Clear(); run.FailExe = 2; var failed = false;
        try { await eng.TranscribeAsync(audio, "ta", default); } catch (ClaimRefused e) { failed = !e.Message.Contains(dir); }
        T.True(failed, "a non-zero exit is a short refusal without paths"); T.False(File.Exists(audio + ".wav"), "and no converted file is left");

        // ---- installer ----
        var wz = Zip(("Release/whisper-cli.exe", "cli"), ("Release/ggml.dll", "dll"), ("Release/other.txt", "no"), ("../evil.dll", "no"));
        var fz = Zip(("ffmpeg-9/bin/ffmpeg.exe", "ff"), ("ffmpeg-9/bin/ffplay.exe", "no"));
        var model = new byte[] { 1, 2, 3, 4 };
        var files = new Dictionary<string, byte[]> { ["https://x/w.zip"] = wz, ["https://x/f.zip"] = fz, ["https://x/m.bin"] = model };
        VoicePart[] good = [new("w", "https://x/w.zip", Sha(wz), wz.Length, "zip-whisper"), new("f", "https://x/f.zip", Sha(fz), fz.Length, "zip-ffmpeg"), new("m", "https://x/m.bin", Sha(model), model.Length, WhisperEngine.Model)];
        var d2 = dir + "-install"; var inst = new VoiceInstaller(d2, new HttpClient(new Serve(files)), good);
        T.Equal("absent", inst.State, "starts absent"); inst.Start(); await inst.Finished();
        T.Equal("ready", inst.State, "installed");
        T.True(File.Exists(Path.Combine(d2, "voice", "bin", "whisper-cli.exe")) && File.Exists(Path.Combine(d2, "voice", "bin", "ggml.dll")) && File.Exists(Path.Combine(d2, "voice", "bin", "ffmpeg.exe")), "the program and converter are in place");
        T.False(File.Exists(Path.Combine(d2, "voice", "bin", "other.txt")) || File.Exists(Path.Combine(d2, "voice", "bin", "ffplay.exe")) || File.Exists(Path.Combine(d2, "evil.dll")), "only the needed files are taken from the zips");
        T.Equal(0, Directory.GetFiles(Path.Combine(d2, "voice")).Count(f => f.EndsWith(".part")), "no download left over");

        var d3 = dir + "-bad"; VoicePart[] bad = [good[0], good[1], good[2] with { Sha256 = new string('0', 64) }];
        var inst2 = new VoiceInstaller(d3, new HttpClient(new Serve(files)), bad); inst2.Start(); await inst2.Finished();
        T.True(inst2.State.StartsWith("failed") && inst2.State.Contains("checksum"), "a wrong checksum fails with a message");
        T.False(File.Exists(Path.Combine(d3, "voice", WhisperEngine.Model)) || File.Exists(Path.Combine(d3, "voice", "download.part")), "and the download is deleted");
        var inst3 = new VoiceInstaller(dir + "-404", new HttpClient(new Serve([])), good); inst3.Start(); await inst3.Finished();
        T.True(inst3.State.StartsWith("failed") && inst3.State.Contains("404"), "a missing file fails with the server's answer");
        T.True(VoiceInstaller.Default.All(p => p.Sha256.Length == 64 && p.Url.StartsWith("https://")), "the real list is https with a checksum each");
    }
}
