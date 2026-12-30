using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShutterstockUploader.Models;

namespace ShutterstockUploader.Services;

/// <summary>
/// Saves FTPS credentials inside credentials.json with Windows DPAPI encryption
/// plus byte-level obfuscation before Base64 encoding so no plaintext appears on disk.
/// </summary>
public sealed class EncryptedCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ShutterstockUploader.FTPS.v2");
    private static readonly byte[] ObfKey = SHA256.HashData(Encoding.UTF8.GetBytes("SSU::obf::mask::2026"));

    private readonly string _legacyCredentialsPath;

    public string CredentialsFilePath { get; }

    private sealed class CredentialEnvelope
    {
        [JsonPropertyName("v")]
        public int Version { get; set; } = 2;

        [JsonPropertyName("enc")]
        public string Encoding { get; set; } = "dpapi-obf";

        [JsonPropertyName("payload")]
        public string Payload { get; set; } = string.Empty;
    }

    public EncryptedCredentialStore(string appDataFolder)
    {
        Directory.CreateDirectory(appDataFolder);
        CredentialsFilePath = Path.Combine(appDataFolder, "credentials.json");
        _legacyCredentialsPath = Path.Combine(appDataFolder, "credentials.dat");
    }

    public bool Exists => File.Exists(CredentialsFilePath) || File.Exists(_legacyCredentialsPath);

    public void Save(FtpCredentials credentials)
    {
        var json = JsonSerializer.Serialize(credentials);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var encryptedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        var obfuscated = Obfuscate(encryptedBytes);

        var envelope = new CredentialEnvelope
        {
            Version = 2,
            Encoding = "dpapi-obf",
            Payload = Convert.ToBase64String(obfuscated)
        };

        var outJson = JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(CredentialsFilePath, outJson, Encoding.UTF8);

        if (File.Exists(_legacyCredentialsPath))
        {
            try { File.Delete(_legacyCredentialsPath); } catch { }
        }
    }

    public FtpCredentials? Load()
    {
        if (File.Exists(CredentialsFilePath))
        {
            try
            {
                var raw = File.ReadAllText(CredentialsFilePath, Encoding.UTF8);
                var envelope = JsonSerializer.Deserialize<CredentialEnvelope>(raw);
                if (envelope is not null && !string.IsNullOrWhiteSpace(envelope.Payload))
                {
                    var obfuscated = Convert.FromBase64String(envelope.Payload);
                    var encryptedBytes = Deobfuscate(obfuscated);
                    var plainBytes = ProtectedData.Unprotect(encryptedBytes, Entropy, DataProtectionScope.CurrentUser);
                    var json = Encoding.UTF8.GetString(plainBytes);
                    return JsonSerializer.Deserialize<FtpCredentials>(json);
                }
            }
            catch
            {
                return null;
            }
        }

        // Backward compatibility for legacy v1 binary credentials.dat
        if (File.Exists(_legacyCredentialsPath))
        {
            try
            {
                var legacyEntropy = Encoding.UTF8.GetBytes("ShutterstockUploader.FTPS.v1");
                var encryptedBytes = File.ReadAllBytes(_legacyCredentialsPath);
                var plainBytes = ProtectedData.Unprotect(encryptedBytes, legacyEntropy, DataProtectionScope.CurrentUser);
                var json = Encoding.UTF8.GetString(plainBytes);
                return JsonSerializer.Deserialize<FtpCredentials>(json);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    public void Delete()
    {
        if (File.Exists(CredentialsFilePath))
            File.Delete(CredentialsFilePath);
        if (File.Exists(_legacyCredentialsPath))
            File.Delete(_legacyCredentialsPath);
    }

    private static byte[] Obfuscate(byte[] data)
    {
        var output = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            var src = data[data.Length - 1 - i];
            output[i] = (byte)(src ^ ObfKey[i % ObfKey.Length] ^ (i & 0xFF));
        }
        return output;
    }

    private static byte[] Deobfuscate(byte[] data)
    {
        var output = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            var unmasked = (byte)(data[i] ^ ObfKey[i % ObfKey.Length] ^ (i & 0xFF));
            output[data.Length - 1 - i] = unmasked;
        }
        return output;
    }
}
