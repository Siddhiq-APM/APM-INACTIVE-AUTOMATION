namespace ApmIa;

/// <summary>Windows auto-start via a .cmd in the user's Startup folder (no registry, no admin).</summary>
public static class AutoStart
{
    const string FileName = "APM Inactive Automation.cmd";

    static string FilePath(string? folder) =>
        Path.Combine(folder ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup), FileName);

    public static void Set(bool enabled, string launchCommand, string? folder = null)
    {
        var path = FilePath(folder);
        if (!enabled) { if (File.Exists(path)) File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"start \"\" {launchCommand}\r\n");
    }

    public static bool IsSet(string? folder = null) => File.Exists(FilePath(folder));
}
