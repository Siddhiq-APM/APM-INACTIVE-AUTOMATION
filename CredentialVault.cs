using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

public sealed record PortalCredential(string Username, string Password);

/// <summary>Stores portal credentials encrypted with the current Windows user DPAPI key.</summary>
public sealed class CredentialVault
{
    private readonly string path;
    public CredentialVault(IOptions<MonitorOptions> options, IHostEnvironment environment) =>
        path = Path.Combine(Path.GetFullPath(options.Value.DataDirectory, environment.ContentRootPath), "credentials.dpapi");

    public async Task SaveAsync(Dictionary<string, PortalCredential> credentials, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        var encrypted = ProtectedData.Protect(plain, null, ProtectedData.DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(path, encrypted, ct);
        CryptographicOperations.ZeroMemory(plain);
    }

    public async Task<Dictionary<string, PortalCredential>> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(path)) return new();
        var encrypted = await File.ReadAllBytesAsync(path, ct);
        var plain = ProtectedData.Unprotect(encrypted, null, ProtectedData.DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Dictionary<string, PortalCredential>>(plain) ?? new(); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

internal static class ProtectedData
{
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptProtectData(ref Blob data, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, ref Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob data, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, ref Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    public enum DataProtectionScope { CurrentUser }
    public static byte[] Protect(byte[] input, byte[]? _, DataProtectionScope __) => Transform(input, true);
    public static byte[] Unprotect(byte[] input, byte[]? _, DataProtectionScope __) => Transform(input, false);
    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        Marshal.Copy(input, 0, source.Data, input.Length); var result = new Blob();
        try { if (!(protect ? CryptProtectData(ref source, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref result) : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref result))) throw new SecurityException("Windows credential encryption failed."); var output = new byte[result.Length]; Marshal.Copy(result.Data, output, 0, result.Length); return output; }
        finally { Marshal.FreeHGlobal(source.Data); if (result.Data != IntPtr.Zero) LocalFree(result.Data); }
    }
}
