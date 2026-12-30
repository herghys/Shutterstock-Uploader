using System.IO;
using System.Text.Json.Serialization;

namespace ShutterstockUploader.Models;

public sealed class AppConfig
{
    public string BaseFolder { get; set; } = @"D:\#Herghys\StockPhotos";
    public string CommercialFolder { get; set; } = "Commercial";
    public string EditorialFolder { get; set; } = "Editorial";
    public string ScrapFolder { get; set; } = "Scrap";
    public string FlaggedFolder { get; set; } = "Flagged_";
    public string AcceptedFolder { get; set; } = "Accepted";
    public string RejectedFolder { get; set; } = "Rejected";
    public string PendingFolder { get; set; } = "Pending";
    public string MetadataFolder { get; set; } = "Metadata";
    public string UploadedFolder { get; set; } = "Uploaded";
    public string UploadedCsvPath { get; set; } = "shutterstock_uploaded.csv";
    public bool AutoScanOnStartup { get; set; } = true;
    public bool HideAlreadyUploaded { get; set; } = false;
    public bool MoveToUploadedAfterUpload { get; set; } = true;
    public bool AutoMoveByStatus { get; set; } = true;

    [JsonIgnore]
    public string ResolvedCommercialPath => ResolvePath(CommercialFolder);

    [JsonIgnore]
    public string ResolvedEditorialPath => ResolvePath(EditorialFolder);

    [JsonIgnore]
    public string ResolvedScrapPath => ResolvePath(ScrapFolder);

    [JsonIgnore]
    public string ResolvedFlaggedPath => ResolvePath(FlaggedFolder);

    [JsonIgnore]
    public string ResolvedAcceptedPath => ResolvePath(AcceptedFolder);

    [JsonIgnore]
    public string ResolvedRejectedPath => ResolvePath(RejectedFolder);

    [JsonIgnore]
    public string ResolvedPendingPath => ResolvePath(PendingFolder);

    [JsonIgnore]
    public string ResolvedMetadataPath => ResolvePath(MetadataFolder);

    [JsonIgnore]
    public string ResolvedUploadedPath => ResolvePath(UploadedFolder);

    [JsonIgnore]
    public string ResolvedUploadedCsvPath
    {
        get
        {
            var direct = ResolvePath(UploadedCsvPath);
            if (File.Exists(direct))
                return direct;

            // Automatically check inside Metadata folder when given a relative filename
            if (!string.IsNullOrWhiteSpace(UploadedCsvPath) && !Path.IsPathRooted(UploadedCsvPath.Trim()))
            {
                var inMetadata = Path.Combine(ResolvedMetadataPath, UploadedCsvPath.Trim());
                if (File.Exists(inMetadata))
                    return inMetadata;
            }

            return direct;
        }
    }

    public string ResolvePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        if (Path.IsPathRooted(trimmed))
            return trimmed;

        return string.IsNullOrWhiteSpace(BaseFolder)
            ? trimmed
            : Path.Combine(BaseFolder.Trim(), trimmed);
    }
}
