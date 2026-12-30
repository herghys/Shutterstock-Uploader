namespace ShutterstockUploader.Models;

public sealed class FtpCredentials
{
    public string Host { get; set; } = "ftps.shutterstock.com";
    public int Port { get; set; } = 21;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseExplicitTls { get; set; } = true;
    public bool TrustUnknownCertificate { get; set; } = true;
    public string RemoteDirectory { get; set; } = "/";

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(Host) &&
        !string.IsNullOrWhiteSpace(Username) &&
        !string.IsNullOrEmpty(Password);
}
