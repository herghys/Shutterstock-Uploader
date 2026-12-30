namespace ShutterstockUploader.Models;

public sealed class RemoteFtpItem
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; init; }
    public DateTime Modified { get; init; }
    public bool MatchedLocally { get; set; }

    public string TypeDisplay => IsDirectory ? "Folder" : "File";
    public string SizeDisplay => IsDirectory ? "—" : MediaItem.FormatBytes(SizeBytes);
    public string ModifiedDisplay => Modified == DateTime.MinValue ? "—" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string LocalMatchDisplay => IsDirectory ? "—" : (MatchedLocally ? "In Local" : "Remote Only");
}
