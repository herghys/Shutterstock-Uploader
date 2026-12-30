using System.IO;
using System.IO.Compression;
using System.Xml.Linq;

namespace ShutterstockUploader.Services;

/// <summary>
/// Lightweight, dependency-free reader for .xlsx OpenXML workbooks.
/// Reads shared strings and inline string cells from every worksheet.
/// </summary>
public static class XlsxReader
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    public static List<List<List<string>>> ReadAllSheets(string xlsxPath)
    {
        var sheets = new List<List<List<string>>>();
        if (string.IsNullOrWhiteSpace(xlsxPath) || !File.Exists(xlsxPath))
            return sheets;

        using var fs = new FileStream(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var sharedStrings = ReadSharedStrings(zip);

        var sheetEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var entry in sheetEntries)
        {
            var rows = ReadSheet(entry, sharedStrings);
            if (rows.Count > 0)
                sheets.Add(rows);
        }

        return sheets;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
            return list;

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        foreach (var si in doc.Descendants(MainNs + "si"))
        {
            // Concatenate all <t> nodes inside <si> (handles rich-text runs)
            var text = string.Concat(si.Descendants(MainNs + "t").Select(t => t.Value));
            list.Add(text);
        }
        return list;
    }

    private static List<List<string>> ReadSheet(ZipArchiveEntry entry, List<string> sharedStrings)
    {
        var rows = new List<List<string>>();
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);

        foreach (var rowEl in doc.Descendants(MainNs + "row"))
        {
            var cellValues = new Dictionary<int, string>();
            var maxCol = -1;

            foreach (var c in rowEl.Elements(MainNs + "c"))
            {
                var cellRef = c.Attribute("r")?.Value;
                var colIdx = cellRef is null ? (maxCol + 1) : ColumnIndexFromReference(cellRef);
                if (colIdx < 0) continue;

                var cellType = c.Attribute("t")?.Value;
                var value = string.Empty;

                if (cellType == "s")
                {
                    var v = c.Element(MainNs + "v")?.Value;
                    if (int.TryParse(v, out var strIdx) && strIdx >= 0 && strIdx < sharedStrings.Count)
                        value = sharedStrings[strIdx];
                }
                else if (cellType == "inlineStr")
                {
                    value = string.Concat(c.Descendants(MainNs + "t").Select(t => t.Value));
                }
                else
                {
                    value = c.Element(MainNs + "v")?.Value ?? string.Empty;
                }

                cellValues[colIdx] = value;
                if (colIdx > maxCol) maxCol = colIdx;
            }

            if (maxCol < 0)
                continue;

            var rowList = new List<string>(maxCol + 1);
            for (var i = 0; i <= maxCol; i++)
                rowList.Add(cellValues.GetValueOrDefault(i, string.Empty));

            if (rowList.Any(s => !string.IsNullOrWhiteSpace(s)))
                rows.Add(rowList);
        }

        return rows;
    }

    private static int ColumnIndexFromReference(string cellRef)
    {
        var col = 0;
        var hasLetter = false;
        foreach (var ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                hasLetter = true;
                col = col * 26 + (ch - 'A' + 1);
            }
            else if (ch is >= 'a' and <= 'z')
            {
                hasLetter = true;
                col = col * 26 + (ch - 'a' + 1);
            }
            else
            {
                break;
            }
        }
        return hasLetter ? col - 1 : -1;
    }
}
