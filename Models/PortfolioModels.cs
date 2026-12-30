using System.Text.Json.Serialization;

namespace ShutterstockUploader.Models;

public sealed class PortfolioSyncPayload
{
    [JsonPropertyName("pageUrl")]
    public string PageUrl { get; set; } = string.Empty;

    [JsonPropertyName("capturedAt")]
    public string CapturedAt { get; set; } = string.Empty;

    [JsonPropertyName("tab")]
    public string Tab { get; set; } = string.Empty;

    [JsonPropertyName("counts")]
    public Dictionary<string, int> Counts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("items")]
    public List<PortfolioSyncItem> Items { get; set; } = [];
}

public sealed class PortfolioSyncItem
{
    [JsonPropertyName("shutterstockId")]
    public string ShutterstockId { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("tabState")]
    public string TabState { get; set; } = string.Empty; // not_submitted, pending, accepted, rejected, catalog

    [JsonPropertyName("workflowState")]
    public string WorkflowState { get; set; } = string.Empty; // NeedsAttention, ReadyToSubmit, PendingReview, Accepted, Rejected

    [JsonPropertyName("statusText")]
    public string StatusText { get; set; } = string.Empty;

    [JsonPropertyName("rejectionReason")]
    public string RejectionReason { get; set; } = string.Empty;

    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "photo";
}

public sealed class PortfolioItemRow
{
    public string ShutterstockId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string TabState { get; set; } = string.Empty;
    public string WorkflowState { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string RejectionReason { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public bool MatchedLocally { get; set; }
    public string LocalPath { get; set; } = string.Empty;
    public DateTime LastSeenUtc { get; set; }

    public string StateLabel
    {
        get
        {
            var wf = (WorkflowState ?? string.Empty).Trim();
            var ts = (TabState ?? string.Empty).Trim().ToLowerInvariant();
            var st = (StatusText ?? string.Empty).Trim();

            if (wf.Equals("Rejected", StringComparison.OrdinalIgnoreCase) || ts == "rejected" ||
                st.Contains("reject", StringComparison.OrdinalIgnoreCase) || st.Contains("declin", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("not approved", StringComparison.OrdinalIgnoreCase))
                return "Rejected";

            if (wf.Equals("Accepted", StringComparison.OrdinalIgnoreCase) || ts is "accepted" or "catalog" ||
                st.Contains("accept", StringComparison.OrdinalIgnoreCase) || st.Contains("approv", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("live", StringComparison.OrdinalIgnoreCase))
                return ts == "catalog" ? "In Catalog" : "Accepted";

            if (wf.Equals("DataLicensingOnly", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("data licensing", StringComparison.OrdinalIgnoreCase))
                return "Data licensing only";

            if (wf.Equals("Resubmitted", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("resubmitted", StringComparison.OrdinalIgnoreCase))
                return "Resubmitted";

            if (wf.Equals("CorrectionNeeded", StringComparison.OrdinalIgnoreCase) ||
                ts == "correction" || st.Equals("returned", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("correction needed", StringComparison.OrdinalIgnoreCase))
                return "Correction needed";

            if (wf.Equals("PendingReview", StringComparison.OrdinalIgnoreCase) || ts == "pending" ||
                st.Contains("pending", StringComparison.OrdinalIgnoreCase) || st.Contains("in review", StringComparison.OrdinalIgnoreCase))
                return "Pending review";

            if (wf.Equals("ReadyToSubmit", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("ready to submit", StringComparison.OrdinalIgnoreCase))
                return "Ready to submit";

            if (wf.Equals("NeedsAttention", StringComparison.OrdinalIgnoreCase) ||
                st.Contains("needs attention", StringComparison.OrdinalIgnoreCase))
                return "Needs attention";

            return string.IsNullOrWhiteSpace(st) ? "Not submitted" : st;
        }
    }

    public string LastSeenDisplay => LastSeenUtc == DateTime.MinValue ? "—" : LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string LocalMatchDisplay => MatchedLocally ? "In Local" : "Portal Only";
}
