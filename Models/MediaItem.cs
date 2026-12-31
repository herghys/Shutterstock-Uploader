using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ShutterstockUploader.Models;

public enum UploadStatus
{
    Ready,
    Uploading,
    Uploaded,
    Failed
}

public enum WorkflowState
{
    Draft,
    OnHold,
    NeedsAttention,
    ReadyToSubmit,
    PendingReview,
    CorrectionNeeded,
    Resubmitted,
    Accepted,
    DataLicensingOnly,
    Rejected,
    Scrap,
    Flagged
}

public sealed class MediaItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private UploadStatus _status = UploadStatus.Ready;
    private string _statusDetail = "Ready";
    private string _uploadedSource = string.Empty;
    private DateTime? _uploadedAt;
    private double _progress;
    private string _errorMessage = string.Empty;
    private bool _existsOnRemoteFtps;
    private string _portalStatus = string.Empty;
    private string _rejectionReason = string.Empty;
    private WorkflowState _state = WorkflowState.Draft;

    public List<string> MetadataCategories { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public string Description { get; set; } = string.Empty;

    public string MetadataCategoriesDisplay => MetadataCategories.Count == 0 ? "—" : string.Join(", ", MetadataCategories);
    public string TagsDisplay => Tags.Count == 0 ? "—" : string.Join(", ", Tags);
    public bool HasCompleteMetadata =>
        !string.IsNullOrWhiteSpace(Description) &&
        MetadataCategories.Count > 0 &&
        Tags.Count > 0;

    /// <summary>Metadata can be edited when Draft, On hold, Needs attention, Ready to submit, or Correction needed.</summary>
    public bool IsMetadataEditable =>
        State is WorkflowState.Draft
              or WorkflowState.OnHold
              or WorkflowState.NeedsAttention
              or WorkflowState.ReadyToSubmit
              or WorkflowState.CorrectionNeeded;

    public required string FileName { get; init; }
    public required string FullPath { get; init; }
    public required string Category { get; init; } // "Commercial" or "Editorial"
    public long FileSizeBytes { get; init; }
    public DateTime LastModified { get; init; }
    public string Extension { get; init; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public UploadStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAlreadyUploaded));
            OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        set
        {
            if (_statusDetail == value) return;
            _statusDetail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public string UploadedSource
    {
        get => _uploadedSource;
        set
        {
            if (_uploadedSource == value) return;
            _uploadedSource = value;
            OnPropertyChanged();
        }
    }

    public DateTime? UploadedAt
    {
        get => _uploadedAt;
        set
        {
            if (_uploadedAt == value) return;
            _uploadedAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UploadedAtDisplay));
        }
    }

    public double Progress
    {
        get => _progress;
        set
        {
            if (Math.Abs(_progress - value) < 0.01) return;
            _progress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressDisplay));
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (_errorMessage == value) return;
            _errorMessage = value;
            OnPropertyChanged();
        }
    }

    public bool ExistsOnRemoteFtps
    {
        get => _existsOnRemoteFtps;
        set
        {
            if (_existsOnRemoteFtps == value) return;
            _existsOnRemoteFtps = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RemoteBadge));
        }
    }

    public string PortalStatus
    {
        get => _portalStatus;
        set
        {
            if (_portalStatus == value) return;
            _portalStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PortalBadge));
        }
    }

    public string RejectionReason
    {
        get => _rejectionReason;
        set
        {
            if (_rejectionReason == value) return;
            _rejectionReason = value;
            OnPropertyChanged();
        }
    }

    public WorkflowState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StateDisplay));
        }
    }

    public string StateDisplay => State switch
    {
        WorkflowState.OnHold => "On hold",
        WorkflowState.NeedsAttention => "Needs attention",
        WorkflowState.ReadyToSubmit => "Ready to submit",
        WorkflowState.PendingReview => "Pending review",
        WorkflowState.CorrectionNeeded => "Correction needed",
        WorkflowState.Resubmitted => "Resubmitted",
        WorkflowState.Accepted => "Accepted",
        WorkflowState.DataLicensingOnly => "Data licensing only",
        WorkflowState.Rejected => "Rejected",
        WorkflowState.Scrap => "Scrap",
        WorkflowState.Flagged => "Flagged",
        _ => Status == UploadStatus.Uploading
            ? $"Uploading {Progress:0}%"
            : Status == UploadStatus.Failed
                ? "Failed"
                : "Draft"
    };

    public string PortalBadge
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(PortalStatus))
                return PortalStatus;
            if (IsAlreadyUploaded)
                return HasCompleteMetadata ? "Ready to submit" : "Needs attention";
            return "—";
        }
    }

    public bool IsAlreadyUploaded => Status == UploadStatus.Uploaded;

    public string StatusLabel => Status switch
    {
        UploadStatus.Uploaded => string.IsNullOrEmpty(UploadedSource) ? "Uploaded" : $"Uploaded ({UploadedSource})",
        UploadStatus.Uploading => $"Uploading {Progress:0}%",
        UploadStatus.Failed => "Failed",
        _ => ExistsOnRemoteFtps ? "On FTPS" : "Ready"
    };

    public string RemoteBadge => ExistsOnRemoteFtps ? "Yes" : "—";
    public string ProgressDisplay => Status == UploadStatus.Uploading ? $"{Progress:0}%" : (Status == UploadStatus.Uploaded ? "100%" : "—");
    public string UploadedAtDisplay => UploadedAt.HasValue ? UploadedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "—";
    public string FileSizeDisplay => FormatBytes(FileSizeBytes);
    public string LastModifiedDisplay => LastModified.ToString("yyyy-MM-dd HH:mm");

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        var unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }
        return unitIndex == 0 ? $"{size:0} {units[unitIndex]}" : $"{size:0.0} {units[unitIndex]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
