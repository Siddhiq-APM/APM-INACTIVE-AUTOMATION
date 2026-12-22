using System.Text;
using System.Text.RegularExpressions;

namespace ApmIa;

/// <summary>Strict device-list import: IMEIs stay strings and any invalid line rejects the whole paste.</summary>
public static partial class Imports
{
    public const int MaxDevices = 20000;
    [GeneratedRegex(@"^\d{15}$", RegexOptions.CultureInvariant)]
    private static partial Regex ImeiPattern();

    public static bool IsImei(string? s) => s is not null && ImeiPattern().IsMatch(s);

    // Copied from APM-DIMS Imports.Csv; the header/min-rows rule is dropped because a paste may be bare IMEIs.
    public static Result<List<string[]>> Csv(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Result<List<string[]>>.Fail("Paste at least one IMEI.");
        if (text.Length > 2_000_000) return Result<List<string[]>>.Fail("Paste exceeds the 2 MB limit.");
        var rows = new List<string[]>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var closed = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else { quoted = false; closed = true; }
                }
                else cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0 && !closed) quoted = true;
            else if (c == ',' || c == '\n' || c == '\r')
            {
                cells.Add(cell.ToString().Trim()); cell.Clear(); closed = false;
                if (c != ',')
                {
                    if (cells.Any(x => x.Length > 0)) rows.Add(cells.ToArray());
                    cells.Clear();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                }
            }
            else if (closed && !char.IsWhiteSpace(c)) return Result<List<string[]>>.Fail("Malformed CSV: text after closing quote.");
            else if (c == '"') return Result<List<string[]>>.Fail("Malformed CSV quote.");
            else cell.Append(c);
        }
        if (quoted) return Result<List<string[]>>.Fail("Malformed CSV: unclosed quote.");
        cells.Add(cell.ToString().Trim());
        if (cells.Any(x => x.Length > 0)) rows.Add(cells.ToArray());
        if (rows.Count == 0) return Result<List<string[]>>.Fail("Paste at least one IMEI.");
        rows[0][0] = rows[0][0].TrimStart('﻿');
        return Result<List<string[]>>.Ok(rows);
    }

    /// <summary>Lines of "imei" or "imei,vehicle"; rows whose first cell is "imei" (header) are skipped. Returns devices added.</summary>
    public static Result<int> ApplyDevicePaste(AppState s, string text)
    {
        var parsed = Csv(text);
        if (!parsed.IsSuccess) return Result<int>.Fail(parsed.Error!);
        var fresh = new Dictionary<string, string>();
        foreach (var row in parsed.Value!)
        {
            if (row[0].Equals("imei", StringComparison.OrdinalIgnoreCase)) continue;
            if (!ImeiPattern().IsMatch(row[0])) return Result<int>.Fail($"Invalid IMEI \"{row[0]}\": expected 15 digits.");
            if (!fresh.ContainsKey(row[0]) && !s.Status.ContainsKey(row[0]))
                fresh[row[0]] = row.Length > 1 ? row[1] : "";
        }
        if (s.Devices.Count + fresh.Count > MaxDevices) return Result<int>.Fail($"At most {MaxDevices:N0} devices are allowed.");
        var now = DateTimeOffset.UtcNow;
        foreach (var (imei, vehicle) in fresh)
        {
            s.Devices.Add(new Device(imei, vehicle, now));
            s.Status[imei] = DeviceState.New(imei);
        }
        return Result<int>.Ok(fresh.Count);
    }
}
