using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SSHDesk;

internal sealed class ServerProfile
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string AuthType { get; set; } = "password";
    public string Password { get; set; } = "";
    public string PrivateKey { get; set; } = "";
    public string KeyLabel { get; set; } = "";
    public string Passphrase { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string LastTab { get; set; } = "monitor";
    public bool AutoConnect { get; set; } = true;
    public bool Paused { get; set; }

    [JsonIgnore] public string Endpoint => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    [JsonIgnore] public string Target => $"{User}@{Endpoint}";
    public ServerProfile Clone() => (ServerProfile)MemberwiseClone();
}

internal sealed class ProfileData
{
    public int Version { get; set; } = 1;
    public string Theme { get; set; } = "system";
    public List<ServerProfile> Servers { get; set; } = [];
}

internal sealed class ProfileStore
{
    private static readonly byte[] Entropy = "SSHDesk.WinUI3.Profiles.V1"u8.ToArray();
    public string AppDataPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SSHDesk");
    private string ProfilePath => Path.Combine(AppDataPath, "profiles.dpapi");
    public ProfileData Load()
    {
        Directory.CreateDirectory(AppDataPath);
        if (!File.Exists(ProfilePath)) return new ProfileData();
        var encrypted = File.ReadAllBytes(ProfilePath);
        var plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var data = JsonSerializer.Deserialize<ProfileData>(plaintext) ?? throw new InvalidDataException("空配置");
            if (data.Version != 1 || data.Servers is null || data.Servers.Any(p => p is null || p.Id <= 0) ||
                data.Servers.Select(p => p.Id).Distinct().Count() != data.Servers.Count)
                throw new InvalidDataException("配置格式无法识别");
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    public void Save(ProfileData data)
    {
        Directory.CreateDirectory(AppDataPath);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(data);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        var temp = Path.Combine(AppDataPath, $"profiles-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, ProfilePath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
