using System.IO.Compression;
using System.Security;
using System.Text;

namespace ApmIa;

/// <summary>Minimal OOXML workbook (package skeleton adapted from APM-DIMS ExcelReport). Every cell is an inline string, never a formula.</summary>
public static class Xlsx
{
    const string Decl = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";
    const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";

    // XML 1.0 forbids most control characters; drop them rather than corrupt the workbook.
    static string X(string s) => SecurityElement.Escape(string.Concat(s.Where(c => !char.IsControl(c) || c is '\t' or '\n' or '\r'))) ?? "";

    static string Col(int i) { var s = ""; for (i++; i > 0; i = (i - 1) / 26) s = (char)('A' + (i - 1) % 26) + s; return s; }

    static void Put(ZipArchive zip, string name, string body)
    {
        var entry = zip.CreateEntry(name);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(body);
    }

    public static byte[] Build(IReadOnlyList<(string Name, IReadOnlyList<string[]> Rows)> sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            var types = new StringBuilder(Decl + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
            var book = new StringBuilder(Decl + $"<workbook xmlns=\"{Main}\" xmlns:r=\"{Rel}\"><sheets>");
            var rels = new StringBuilder(Decl + $"<Relationships xmlns=\"{Pkg}\">");
            for (var n = 1; n <= sheets.Count; n++)
            {
                types.Append($"<Override PartName=\"/xl/worksheets/sheet{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                book.Append($"<sheet name=\"{X(sheets[n - 1].Name)}\" sheetId=\"{n}\" r:id=\"rId{n}\"/>");
                rels.Append($"<Relationship Id=\"rId{n}\" Type=\"{Rel}/worksheet\" Target=\"worksheets/sheet{n}.xml\"/>");
                var sb = new StringBuilder(Decl + $"<worksheet xmlns=\"{Main}\"><cols><col min=\"1\" max=\"20\" width=\"24\" customWidth=\"1\"/></cols><sheetData>");
                var r = 0;
                foreach (var row in sheets[n - 1].Rows)
                {
                    r++;
                    sb.Append($"<row r=\"{r}\">");
                    for (var c = 0; c < row.Length; c++)
                        sb.Append($"<c r=\"{Col(c)}{r}\" t=\"inlineStr\"{(r == 1 ? " s=\"1\"" : "")}><is><t xml:space=\"preserve\">{X(row[c] ?? "")}</t></is></c>");
                    sb.Append("</row>");
                }
                sb.Append("</sheetData></worksheet>");
                Put(zip, $"xl/worksheets/sheet{n}.xml", sb.ToString());
            }
            Put(zip, "[Content_Types].xml", types.Append("</Types>").ToString());
            Put(zip, "_rels/.rels", Decl + $"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Put(zip, "xl/workbook.xml", book.Append("</sheets></workbook>").ToString());
            Put(zip, "xl/_rels/workbook.xml.rels", rels.Append($"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"{Rel}/styles\" Target=\"styles.xml\"/></Relationships>").ToString());
            Put(zip, "xl/styles.xml", Decl + $"<styleSheet xmlns=\"{Main}\"><fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs></styleSheet>");
        }
        return ms.ToArray();
    }
}
