using System.IO;
using System.Net.Security;
using FluentFTP;
using ShutterstockUploader.Models;

namespace ShutterstockUploader.Services;

public sealed class FtpsService
{
    private static AsyncFtpClient CreateClient(FtpCredentials creds)
    {
        var client = new AsyncFtpClient(creds.Host.Trim(), creds.Username.Trim(), creds.Password, creds.Port);
        client.Config.EncryptionMode = creds.UseExplicitTls
            ? FtpEncryptionMode.Explicit
            : FtpEncryptionMode.None;
        client.Config.ValidateAnyCertificate = creds.TrustUnknownCertificate;
        client.Config.DataConnectionEncryption = creds.UseExplicitTls;
        client.Config.ConnectTimeout = 20000;
        client.Config.ReadTimeout = 60000;
        client.Config.DataConnectionConnectTimeout = 20000;

        if (creds.TrustUnknownCertificate)
        {
            client.ValidateCertificate += (_, e) =>
            {
                if (e.PolicyErrors == SslPolicyErrors.None || creds.TrustUnknownCertificate)
                    e.Accept = true;
            };
        }

        return client;
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(FtpCredentials creds, CancellationToken ct = default)
    {
        if (!creds.HasCredentials)
            return (false, "Host, username, and password are required.");

        await using var client = CreateClient(creds);
        try
        {
            await client.Connect(ct);
            var workingDir = await client.GetWorkingDirectory(ct);
            await client.Disconnect(ct);
            return (true, $"Connected to {creds.Host}:{creds.Port} (Working dir: {workingDir})");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<List<RemoteFtpItem>> ListRemoteItemsAsync(
        FtpCredentials creds,
        string? remoteDirectory = null,
        CancellationToken ct = default)
    {
        var items = new List<RemoteFtpItem>();
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        var dir = NormalizeRemoteDir(string.IsNullOrWhiteSpace(remoteDirectory) ? creds.RemoteDirectory : remoteDirectory);
        var listing = await client.GetListing(dir, FtpListOption.Auto, ct);

        foreach (var entry in listing)
        {
            if (entry.Type is not (FtpObjectType.File or FtpObjectType.Directory))
                continue;
            if (entry.Name is "." or "..")
                continue;

            items.Add(new RemoteFtpItem
            {
                Name = entry.Name,
                FullPath = entry.FullName,
                IsDirectory = entry.Type == FtpObjectType.Directory,
                SizeBytes = entry.Size,
                Modified = entry.Modified
            });
        }

        await client.Disconnect(ct);

        return items
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<string> UploadFileAsync(
        FtpCredentials creds,
        string localPath,
        string remoteFileName,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        var remoteDir = NormalizeRemoteDir(creds.RemoteDirectory).TrimEnd('/');
        var remotePath = string.IsNullOrEmpty(remoteDir) ? $"/{remoteFileName}" : $"{remoteDir}/{remoteFileName}";

        var ftpProgress = progress is null
            ? null
            : new Progress<FtpProgress>(p =>
            {
                if (p.Progress >= 0)
                    progress.Report(Math.Min(100, p.Progress));
            });

        var status = await client.UploadFile(
            localPath,
            remotePath,
            FtpRemoteExists.Overwrite,
            createRemoteDir: false,
            verifyOptions: FtpVerify.None,
            progress: ftpProgress,
            token: ct);

        await client.Disconnect(ct);

        if (status == FtpStatus.Failed)
            throw new IOException($"FTPS upload failed for {remoteFileName}.");

        return remotePath;
    }

    public async Task DownloadFileAsync(
        FtpCredentials creds,
        string remotePath,
        string localPath,
        CancellationToken ct = default)
    {
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        var status = await client.DownloadFile(
            localPath,
            remotePath,
            FtpLocalExists.Overwrite,
            FtpVerify.None,
            token: ct);

        await client.Disconnect(ct);

        if (status == FtpStatus.Failed)
            throw new IOException($"Download failed for {remotePath}.");
    }

    public async Task DeleteItemAsync(
        FtpCredentials creds,
        string remotePath,
        bool isDirectory,
        CancellationToken ct = default)
    {
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        if (isDirectory)
            await client.DeleteDirectory(remotePath, ct);
        else
            await client.DeleteFile(remotePath, ct);

        await client.Disconnect(ct);
    }

    public async Task RenameItemAsync(
        FtpCredentials creds,
        string oldRemotePath,
        string newRemotePath,
        CancellationToken ct = default)
    {
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        await client.Rename(oldRemotePath, newRemotePath, ct);

        await client.Disconnect(ct);
    }

    public async Task CreateDirectoryAsync(
        FtpCredentials creds,
        string remotePath,
        CancellationToken ct = default)
    {
        await using var client = CreateClient(creds);
        await client.Connect(ct);

        await client.CreateDirectory(remotePath, ct);

        await client.Disconnect(ct);
    }

    public static string NormalizeRemoteDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "/";
        var normalized = path.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        return normalized.Length > 1 ? normalized.TrimEnd('/') : "/";
    }

    public static string GetParentRemoteDir(string path)
    {
        var norm = NormalizeRemoteDir(path);
        if (norm == "/")
            return "/";
        var idx = norm.LastIndexOf('/');
        return idx <= 0 ? "/" : norm[..idx];
    }

    public static string CombineRemotePath(string dir, string name)
    {
        var norm = NormalizeRemoteDir(dir).TrimEnd('/');
        return string.IsNullOrEmpty(norm) ? $"/{name}" : $"{norm}/{name}";
    }
}
