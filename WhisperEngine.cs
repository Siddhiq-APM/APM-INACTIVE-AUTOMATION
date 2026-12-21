using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ApmIa;

public interface IProcessRunner { Task<(int Exit, string Output)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct); }

/// <summary>Runs a program with no shell, at lower priority so the monitoring keeps its speed. Only standard output is returned.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    public async Task<(int Exit, string Output)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the program.");
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        using var kill = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var err = p.StandardError.ReadToEndAsync(ct); var outp = await p.StandardOutput.ReadToEndAsync(ct); await err; await p.WaitForExitAsync(ct);
        return (p.ExitCode, outp);
    }
}

/// <summary>whisper.cpp and ffmpeg from data\voice. Tamil and Hindi give two texts: the English (translate) and the original (transcribe). English gives the same text twice.</summary>
public sealed class WhisperEngine(string dataDir, IProcessRunner run) : IVoiceEngine
{
    public const string Model = "ggml-medium.bin";
    string Voice => Path.Combine(dataDir, "voice");
    string Ffmpeg => Path.Combine(Voice, "bin", "ffmpeg.exe");
    string Cli => Path.Combine(Voice, "bin", "whisper-cli.exe");
    string ModelPath => Path.Combine(Voice, Model);
    public bool Ready => File.Exists(Ffmpeg) && File.Exists(Cli) && File.Exists(ModelPath);

    public static IReadOnlyList<string> WhisperArgs(string model, string wav, string lang, bool translate)
    {
        List<string> a = ["-m", model, "-f", wav, "-l", lang, "-nt", "-t", Math.Clamp(Environment.ProcessorCount / 2, 2, 8).ToString(), "-mc", "0", "-et", "2.0"];
        if (translate) a.Add("-tr");
        return a;
    }

    // The model sometimes repeats one phrase to the end of the clip; keep it once.
    static readonly Regex Loop = new(@"(\S.{2,80}?)(\s+\1){2,}", RegexOptions.Compiled | RegexOptions.Singleline);
    public static string Clean(string text) => Loop.Replace(Regex.Replace(text.Trim(), @"\s+", " "), "$1").Trim();

    public async Task<VoiceText> TranscribeAsync(string audioPath, string lang, CancellationToken ct)
    {
        if (!Ready) throw new ClaimRefused("The voice engine is not installed. An admin installs it in Settings.");
        var wav = audioPath + ".wav";
        try
        {
            var (code, _) = await run.RunAsync(Ffmpeg, ["-y", "-loglevel", "error", "-t", "190", "-i", audioPath, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wav], ct);
            if (code != 0) throw new ClaimRefused("The recording could not be read.");
            async Task<string> Pass(bool translate)
            {
                var (c, o) = await run.RunAsync(Cli, WhisperArgs(ModelPath, wav, lang, translate), ct);
                if (c != 0) throw new ClaimRefused("The voice engine could not read this recording.");
                return Clean(o);
            }
            if (lang == "en" || lang.EndsWith("-same")) { lang = lang.Replace("-same", ""); var t = await Pass(false); return new(t, t); }
            var english = await Pass(true); var original = await Pass(false);
            return new(english, original);
        }
        finally { try { File.Delete(wav); } catch (IOException) { } }
    }
}

public sealed record VoicePart(string Name, string Url, string Sha256, long Bytes, string Kind); // Kind: "zip-whisper", "zip-ffmpeg", "file"

/// <summary>Downloads the voice program, ffmpeg and the model to data\voice, checking each against the SHA-256 written here (from the downloads checked on 20 Dec 2026).</summary>
public sealed class VoiceInstaller(string dataDir, HttpClient http, IReadOnlyList<VoicePart>? parts = null)
{
    public static readonly IReadOnlyList<VoicePart> Default =
    [
        new("Voice program (whisper.cpp)", "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip", "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b", 9_168_428, "zip-whisper"),
        new("Audio converter (ffmpeg)", "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.1-essentials_build.zip", "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd", 119_467_219, "zip-ffmpeg"),
        new("Language model (medium)", "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium.bin", "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", 1_533_763_059, WhisperEngine.Model),
    ];
    readonly IReadOnlyList<VoicePart> list = parts ?? Default;
    string Voice => Path.Combine(dataDir, "voice");
    readonly object gate = new(); string state = "absent"; Task? running;
    public long TotalBytes => list.Sum(p => p.Bytes);

    public string State { get { lock (gate) { if (running is { IsCompleted: false }) return state; return new WhisperEngine(dataDir, new ProcessRunner()).Ready ? "ready" : state.StartsWith("failed", StringComparison.Ordinal) ? state : "absent"; } } }

    public void Start()
    {
        lock (gate)
        {
            if (running is { IsCompleted: false }) throw new ClaimRefused("The voice engine is already being installed.");
            state = "downloading 0%"; running = Task.Run(Install);
        }
    }

    void SetState(string s) { lock (gate) state = s; }
    public Task Finished() { lock (gate) return running ?? Task.CompletedTask; }

    async Task Install()
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Voice, "bin"));
            long done = 0, total = TotalBytes;
            foreach (var p in list)
            {
                var part = Path.Combine(Voice, "download.part");
                using (var resp = await http.GetAsync(p.Url, HttpCompletionOption.ResponseHeadersRead))
                {
                    if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{p.Name}: the download server answered {(int)resp.StatusCode}.");
                    await using var src = await resp.Content.ReadAsStreamAsync(); await using var dst = File.Create(part);
                    var buf = new byte[81920]; int n;
                    while ((n = await src.ReadAsync(buf)) > 0) { await dst.WriteAsync(buf.AsMemory(0, n)); done += n; SetState($"downloading {Math.Min(99, done * 100 / Math.Max(1, total))}%"); }
                }
                string hash; await using (var f = File.OpenRead(part)) hash = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
                if (hash != p.Sha256) { File.Delete(part); throw new InvalidOperationException($"{p.Name}: the download does not match its checksum and was deleted."); }
                if (p.Kind == "zip-whisper") Extract(part, e => e.FullName.StartsWith("Release/", StringComparison.Ordinal) && !e.FullName.EndsWith('/') && Path.GetFileName(e.FullName) is var n2 && (n2.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || n2 == "whisper-cli.exe"));
                else if (p.Kind == "zip-ffmpeg") Extract(part, e => Path.GetFileName(e.FullName) == "ffmpeg.exe");
                else { File.Move(part, Path.Combine(Voice, p.Kind), true); continue; }
                File.Delete(part);
            }
            SetState("ready");
        }
        catch (Exception e) { SetState("failed: " + (e is InvalidOperationException or IOException or HttpRequestException or InvalidDataException ? e.Message : e.GetType().Name)); try { File.Delete(Path.Combine(Voice, "download.part")); } catch (IOException) { } }
    }

    void Extract(string zip, Func<ZipArchiveEntry, bool> want)
    {
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries.Where(want)) e.ExtractToFile(Path.Combine(Voice, "bin", Path.GetFileName(e.FullName)), true); // file name only: nothing in the zip can pick its own folder
    }
}
