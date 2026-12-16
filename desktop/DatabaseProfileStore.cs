using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RmsCollector.SqlRegistry;

namespace RmsCollector.Desktop;

internal sealed record DatabaseProfile(DatabaseOptions Options, string? ProtectedPassword);

internal sealed class DatabaseProfileStore(string directory)
{
    private readonly string path = Path.Combine(directory, "database.json");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ADM.RMSCollector.Database.v2.1");
    public DatabaseOptions Options { get; private set; } = new();
    public string Password { get; private set; } = "";
    public bool Remember { get; private set; }
    public string? LoadProblem { get; private set; }

    public void Load()
    {
        if (!File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length > 100000) throw new InvalidDataException("File profil SQL terlalu besar.");
            var profile = JsonSerializer.Deserialize<DatabaseProfile>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Profil SQL kosong.");
            Options = profile.Options ?? new();
            if (profile.ProtectedPassword is { Length: > 0 } encrypted)
            {
                byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), Entropy, DataProtectionScope.CurrentUser);
                try { Password = Encoding.UTF8.GetString(clear); Remember = true; }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or CryptographicException or FormatException or UnauthorizedAccessException)
        { LoadProblem = "Profil SQL tidak dapat dibaca/didekripsi pada akun Windows ini. Isi pengaturan dan password kembali."; Password = ""; Remember = false; }
    }

    public void Save(DatabaseOptions options, string password, bool remember)
    {
        _ = options.ConnectionString(password);
        string? encrypted = null;
        if (remember)
        {
            byte[] clear = Encoding.UTF8.GetBytes(password);
            try { encrypted = Convert.ToBase64String(ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        string content = JsonSerializer.Serialize(new DatabaseProfile(options, encrypted), new JsonSerializerOptions { WriteIndented = true });
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak"); else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        Options = options; Password = password; Remember = remember; LoadProblem = null;
    }
}
