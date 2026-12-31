using System.IO;
using System.Text.Json.Serialization;

namespace ShutterstockUploader.Models;

public sealed class AppConfig
{
    public string BaseFolder { get; set; } = @"D:\#Herghys\StockPhotos";

    // Source / undecided folders
    public string UnprocessedFolder { get; set; } = "Unprocessed";
    public string CommercialFolder { get; set; } = "Commercial";
    public string EditorialFolder { get; set; } = "Editorial";

    // Workflow state folders
    public string UploadedFolder { get; set; } = "Uploaded";
    public string PendingFolder { get; set; } = "Pending";
    public string CorrectionFolder { get; set; } = "Correction";
    public string DataLicensingFolder { get; set; } = "DataLicensing";
    public string AcceptedFolder { get; set; } = "Accepted";
    public string RejectedFolder { get; set; } = "Rejected";
    public string ScrapFolder { get; set; } = "Scrap";
    public string FlaggedFolder { get; set; } = "Flagged_";

    // Metadata & sync files
    public string MetadataFolder { get; set; } = "Metadata";
    public string UploadedCsvPath { get; set; } = "shutterstock_uploaded.csv";

    public bool AutoScanOnStartup { get; set; } = true;
    public bool HideAlreadyUploaded { get; set; } = false;
    public bool MoveToUploadedAfterUpload { get; set; } = true;
    public bool AutoMoveByStatus { get; set; } = true;

    [JsonIgnore] public string ResolvedUnprocessedPath => ResolvePath(UnprocessedFolder);
    [JsonIgnore] public string ResolvedCommercialPath => ResolvePath(CommercialFolder);
    [JsonIgnore] public string ResolvedEditorialPath => ResolvePath(EditorialFolder);
    [JsonIgnore] public string ResolvedUploadedPath => ResolvePath(UploadedFolder);
    [JsonIgnore] public string ResolvedPendingPath => ResolvePath(PendingFolder);
    [JsonIgnore] public string ResolvedCorrectionPath => ResolvePath(CorrectionFolder);
    [JsonIgnore] public string ResolvedDataLicensingPath => ResolvePath(DataLicensingFolder);
    [JsonIgnore] public string ResolvedAcceptedPath => ResolvePath(AcceptedFolder);
    [JsonIgnore] public string ResolvedRejectedPath => ResolvePath(RejectedFolder);
    [JsonIgnore] public string ResolvedScrapPath => ResolvePath(ScrapFolder);
    [JsonIgnore] public string ResolvedFlaggedPath => ResolvePath(FlaggedFolder);
    [JsonIgnore] public string ResolvedMetadataPath => ResolvePath(MetadataFolder);

    [JsonIgnore]
    public string ResolvedUploadedCsvPath
    {
        get
        {
            var direct = ResolvePath(UploadedCsvPath);
            if (File.Exists(direct))
                return direct;

            if (!string.IsNullOrWhiteSpace(UploadedCsvPath) && !Path.IsPathRooted(UploadedCsvPath.Trim()))
            {
                var inMetadata = Path.Combine(ResolvedMetadataPath, UploadedCsvPath.Trim());
                if (File.Exists(inMetadata))
                    return inMetadata;
            }

            return direct;
        }
    }

    public string? GetTargetFolderForState(WorkflowState state) => state switch
    {
        WorkflowState.NeedsAttention => ResolvedUploadedPath,
        WorkflowState.ReadyToSubmit => ResolvedUploadedPath,
        WorkflowState.PendingReview => ResolvedPendingPath,
        WorkflowState.Resubmitted => ResolvedPendingPath,
        WorkflowState.CorrectionNeeded => ResolvedCorrectionPath,
        WorkflowState.Accepted => ResolvedAcceptedPath,
        WorkflowState.DataLicensingOnly => ResolvedDataLicensingPath,
        WorkflowState.Rejected => ResolvedRejectedPath,
        WorkflowState.Scrap => ResolvedScrapPath,
        WorkflowState.Flagged => ResolvedFlaggedPath,
        _ => null // Draft stays in Unprocessed / Commercial / Editorial
    };

    public void EnsureAllFoldersExist()
    {
        if (string.IsNullOrWhiteSpace(BaseFolder))
            return;

        string[] paths =
        [
            BaseFolder.Trim(),
            ResolvedUnprocessedPath,
            ResolvedCommercialPath,
            Path.Combine(ResolvedCommercialPath, "OnHold"),
            ResolvedEditorialPath,
            Path.Combine(ResolvedEditorialPath, "OnHold"),
            ResolvedUploadedPath,
            ResolvedPendingPath,
            ResolvedCorrectionPath,
            ResolvedDataLicensingPath,
            ResolvedAcceptedPath,
            ResolvedRejectedPath,
            ResolvedScrapPath,
            ResolvedFlaggedPath,
            ResolvedMetadataPath
        ];

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            try
            {
                if (!Directory.Exists(path))
                    Directory.CreateDirectory(path);
            }
            catch
            {
                // Skip paths on unavailable drives or without write permission
            }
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
