using System.IO;
using System.Text;
using ShutterstockUploader.Models;

namespace ShutterstockUploader.Services;

public sealed record MediaMetadata(
    string FileName,
    string Description,
    List<string> Categories,
    List<string> Tags);

public sealed record UnprocessedImportRow(
    string OriginalFileName,
    string TargetFileName,
    string Description,
    List<string> Categories,
    List<string> Tags,
    string TargetType); // "Commercial", "Editorial", or ""

public sealed class LocalScannerService
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".eps", ".tif", ".tiff", ".mp4", ".mov"
    };

    public List<MediaItem> ScanMediaFolders(AppConfig config)
    {
        var items = new List<MediaItem>();

        ScanSingleFolder(config.ResolvedUnprocessedPath, "Unprocessed", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedCommercialPath, "Commercial", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedEditorialPath, "Editorial", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedScrapPath, "Scrap", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedFlaggedPath, "Flagged", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedAcceptedPath, "Accepted", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedDataLicensingPath, "DataLicensing", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedCorrectionPath, "Correction", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedRejectedPath, "Rejected", items, SearchOption.AllDirectories);
        ScanSingleFolder(config.ResolvedPendingPath, "Pending", items, SearchOption.AllDirectories);

        return items
            .OrderBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanSingleFolder(string folderPath, string category, List<MediaItem> items, SearchOption searchOption)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return;

        var dirInfo = new DirectoryInfo(folderPath);
        foreach (var file in dirInfo.EnumerateFiles("*", searchOption))
        {
            if (!SupportedExtensions.Contains(file.Extension))
                continue;

            items.Add(new MediaItem
            {
                FileName = file.Name,
                FullPath = file.FullName,
                Category = category,
                FileSizeBytes = file.Length,
                LastModified = file.LastWriteTime,
                Extension = file.Extension.ToLowerInvariant()
            });
        }
    }

    public List<UploadedRecord> ReadUploadedFolder(string uploadedFolderPath)
    {
        var records = new List<UploadedRecord>();
        if (string.IsNullOrWhiteSpace(uploadedFolderPath) || !Directory.Exists(uploadedFolderPath))
            return records;

        var dirInfo = new DirectoryInfo(uploadedFolderPath);
        foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!SupportedExtensions.Contains(file.Extension))
                continue;

            records.Add(new UploadedRecord(
                FileName: file.Name,
                Category: InferCategoryFromPath(file.FullName),
                FileSizeBytes: file.Length,
                RemotePath: string.Empty,
                Source: "Folder",
                UploadedAtUtc: file.LastWriteTimeUtc,
                Notes: file.FullName));
        }

        return records;
    }

    public List<UnprocessedImportRow> ReadUnprocessedRows(string path)
    {
        var results = new List<UnprocessedImportRow>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return results;

        var tables = ReadTablesFromFile(path);
        foreach (var rows in tables)
        {
            if (rows.Count <= 1) continue;
            var headers = rows[0];

            var oldNameIdx = FindColumnIndex(headers, "Original Filename", "Old Filename", "Source Filename", "Original", "Old Name");
            var newNameIdx = FindColumnIndex(headers, "New Filename", "Filename", "File Name", "File");
            var descIdx = FindColumnIndex(headers, "Description", "Title", "Caption");
            var keywordsIdx = FindColumnIndex(headers, "Keywords", "Tags");
            var categoriesIdx = FindColumnIndex(headers, "Categories", "Category", "Shutterstock Categories");
            var typeIdx = FindColumnIndex(headers, "Type", "Content Type", "Folder");
            var editorialIdx = FindColumnIndex(headers, "Editorial");

            if (newNameIdx < 0) continue;

            for (var i = 1; i < rows.Count; i++)
            {
                var row = rows[i];
                if (newNameIdx >= row.Count) continue;

                var targetName = Path.GetFileName(row[newNameIdx].Trim());
                if (string.IsNullOrWhiteSpace(targetName)) continue;

                var originalName = oldNameIdx >= 0 && oldNameIdx < row.Count
                    ? Path.GetFileName(row[oldNameIdx].Trim())
                    : targetName;
                if (string.IsNullOrWhiteSpace(originalName))
                    originalName = targetName;

                var desc = descIdx >= 0 && descIdx < row.Count ? row[descIdx].Trim() : string.Empty;
                var rawCats = categoriesIdx >= 0 && categoriesIdx < row.Count ? row[categoriesIdx] : string.Empty;
                var rawTags = keywordsIdx >= 0 && keywordsIdx < row.Count ? row[keywordsIdx] : string.Empty;

                var categories = rawCats
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var tags = rawTags
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var targetType = string.Empty;
                if (typeIdx >= 0 && typeIdx < row.Count)
                {
                    var t = row[typeIdx].Trim();
                    if (t.Equals("Editorial", StringComparison.OrdinalIgnoreCase)) targetType = "Editorial";
                    else if (t.Equals("Commercial", StringComparison.OrdinalIgnoreCase)) targetType = "Commercial";
                }
                if (string.IsNullOrEmpty(targetType) && editorialIdx >= 0 && editorialIdx < row.Count)
                {
                    var ed = row[editorialIdx].Trim();
                    if (ed.Equals("yes", StringComparison.OrdinalIgnoreCase) || ed.Equals("true", StringComparison.OrdinalIgnoreCase))
                        targetType = "Editorial";
                    else if (ed.Equals("no", StringComparison.OrdinalIgnoreCase) || ed.Equals("false", StringComparison.OrdinalIgnoreCase))
                        targetType = "Commercial";
                }

                results.Add(new UnprocessedImportRow(originalName, targetName, desc, categories, tags, targetType));
            }
        }

        return results;
    }

    public Dictionary<string, MediaMetadata> ReadMetadataFromSingleFile(string path)
    {
        var result = new Dictionary<string, MediaMetadata>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return result;

        var tables = ReadTablesFromFile(path);
        foreach (var rows in tables)
            ExtractMetadataRows(rows, result);

        return result;
    }

    public Dictionary<string, MediaMetadata> ReadMetadataFromCsvs(AppConfig config)
    {
        var result = new Dictionary<string, MediaMetadata>(StringComparer.OrdinalIgnoreCase);

        var candidateFiles = DiscoverDataFiles(config);

        foreach (var path in candidateFiles)
        {
            try
            {
                var tables = ReadTablesFromFile(path);
                foreach (var rows in tables)
                {
                    ExtractMetadataRows(rows, result);
                }
            }
            catch
            {
                // Skip unreadable file without failing scan
            }
        }

        return result;
    }

    public List<UploadedRecord> ReadAllUploadedFromMetadata(AppConfig config)
    {
        var records = new List<UploadedRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Explicit configured uploaded CSV/XLSX
        if (!string.IsNullOrWhiteSpace(config.ResolvedUploadedCsvPath) && File.Exists(config.ResolvedUploadedCsvPath))
        {
            foreach (var r in ReadUploadedFile(config.ResolvedUploadedCsvPath))
            {
                if (seen.Add(r.FileName))
                    records.Add(r);
            }
        }

        // 2. Auto-discover any *uploaded*.csv / .xlsx in Metadata (or BaseFolder)
        foreach (var path in DiscoverDataFiles(config))
        {
            var fileNameOnly = Path.GetFileName(path);
            if (!fileNameOnly.Contains("uploaded", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var r in ReadUploadedFile(path))
            {
                if (seen.Add(r.FileName))
                    records.Add(r);
            }
        }

        return records;
    }

    private static List<string> DiscoverDataFiles(AppConfig config)
    {
        var files = new List<string>();
        var dirs = new[] { config.ResolvedMetadataPath, config.BaseFolder }
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in dirs)
        {
            var dirInfo = new DirectoryInfo(dir);
            foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                if (file.Extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                    file.Extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file.FullName);
                }
            }
        }

        // Deduplicate and prefer shutterstock_metadata / tracker_updated / newest first
        return files
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => Path.GetFileName(p).Contains("metadata", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => Path.GetFileName(p).Contains("updated", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => File.GetLastWriteTimeUtc(p))
            .ToList();
    }

    private static List<List<List<string>>> ReadTablesFromFile(string path)
    {
        if (path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return XlsxReader.ReadAllSheets(path);

        var content = File.ReadAllText(path, Encoding.UTF8);
        var rows = ParseCsv(content);
        return rows.Count > 0 ? [rows] : [];
    }

    private static void ExtractMetadataRows(List<List<string>> rows, Dictionary<string, MediaMetadata> result)
    {
        if (rows.Count <= 1)
            return;

        var headers = rows[0];
        var filenameIdx = FindColumnIndex(headers, "Filename", "File Name", "File", "New Filename", "Original Filename");
        var descIdx = FindColumnIndex(headers, "Description", "Title", "Caption");
        var keywordsIdx = FindColumnIndex(headers, "Keywords", "Tags");
        var categoriesIdx = FindColumnIndex(headers, "Categories", "Category", "Shutterstock Categories");

        if (filenameIdx < 0)
            return;

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (filenameIdx >= row.Count)
                continue;

            var fileName = Path.GetFileName(row[filenameIdx].Trim());
            if (string.IsNullOrWhiteSpace(fileName))
                continue;

            var desc = descIdx >= 0 && descIdx < row.Count ? row[descIdx].Trim() : string.Empty;
            var rawCats = categoriesIdx >= 0 && categoriesIdx < row.Count ? row[categoriesIdx] : string.Empty;
            var rawTags = keywordsIdx >= 0 && keywordsIdx < row.Count ? row[keywordsIdx] : string.Empty;

            var categories = rawCats
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var tags = rawTags
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (result.TryGetValue(fileName, out var existing))
            {
                // Merge missing fields from additional CSV/XLSX tracker files
                result[fileName] = new MediaMetadata(
                    fileName,
                    string.IsNullOrWhiteSpace(existing.Description) ? desc : existing.Description,
                    existing.Categories.Count > 0 ? existing.Categories : categories,
                    existing.Tags.Count > 0 ? existing.Tags : tags);
            }
            else if (!string.IsNullOrWhiteSpace(desc) || categories.Count > 0 || tags.Count > 0)
            {
                result[fileName] = new MediaMetadata(fileName, desc, categories, tags);
            }
        }
    }

    public List<UploadedRecord> ReadUploadedCsv(string filePath) => ReadUploadedFile(filePath);

    private static List<UploadedRecord> ReadUploadedFile(string filePath)
    {
        var records = new List<UploadedRecord>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return records;

        var fileTimeUtc = File.GetLastWriteTimeUtc(filePath);
        var sourceLabel = filePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? "Excel" : "CSV";

        List<List<List<string>>> tables;
        try
        {
            tables = ReadTablesFromFile(filePath);
        }
        catch
        {
            return records;
        }

        foreach (var rows in tables)
        {
            if (rows.Count <= 1)
                continue;

            var headers = rows[0];
            var filenameIdx = FindColumnIndex(headers, "Filename", "File Name", "File", "New Filename", "Original Filename");
            var editorialIdx = FindColumnIndex(headers, "Editorial");

            if (filenameIdx < 0)
                continue;

            for (var i = 1; i < rows.Count; i++)
            {
                var row = rows[i];
                if (filenameIdx >= row.Count)
                    continue;

                var fileName = row[filenameIdx].Trim();
                if (string.IsNullOrWhiteSpace(fileName))
                    continue;

                var category = string.Empty;
                if (editorialIdx >= 0 && editorialIdx < row.Count)
                {
                    var editorialVal = row[editorialIdx].Trim();
                    category = editorialVal.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        ? "Editorial"
                        : "Commercial";
                }

                records.Add(new UploadedRecord(
                    FileName: Path.GetFileName(fileName),
                    Category: category,
                    FileSizeBytes: 0,
                    RemotePath: string.Empty,
                    Source: sourceLabel,
                    UploadedAtUtc: fileTimeUtc,
                    Notes: Path.GetFileName(filePath)));
            }
        }

        return records;
    }

    private static string InferCategoryFromPath(string path)
    {
        if (path.Contains("Editorial", StringComparison.OrdinalIgnoreCase))
            return "Editorial";
        if (path.Contains("Commercial", StringComparison.OrdinalIgnoreCase))
            return "Commercial";
        return string.Empty;
    }

    private static int FindColumnIndex(List<string> headers, params string[] names)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            var clean = headers[i].Trim().Trim('\uFEFF');
            foreach (var name in names)
            {
                if (clean.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static List<List<string>> ParseCsv(string content)
    {
        var rows = new List<List<string>>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\r')
                {
                    // Skip CR; handled on LF or standalone CR
                    if (i + 1 >= content.Length || content[i + 1] != '\n')
                    {
                        currentRow.Add(field.ToString());
                        field.Clear();
                        if (currentRow.Any(s => s.Length > 0))
                            rows.Add(currentRow);
                        currentRow = [];
                    }
                }
                else if (c == '\n')
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                    if (currentRow.Any(s => s.Length > 0))
                        rows.Add(currentRow);
                    currentRow = [];
                }
                else
                {
                    field.Append(c);
                }
            }
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            if (currentRow.Any(s => s.Length > 0))
                rows.Add(currentRow);
        }

        return rows;
    }
}
