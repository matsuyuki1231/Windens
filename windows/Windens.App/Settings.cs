using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;
using Windens.Core;

namespace Windens.App;

/// <summary>%APPDATA%\Windens に、DPAPI で現在のユーザー専用に暗号化して保存する。</summary>
internal sealed class Settings : IPairingStore
{
    private sealed record Secrets(string ServerId, byte[] Pfx, List<PairedClient> Clients);

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Windens");
    public static readonly string DisplayPath = Path.Combine(Folder, "display.json");
    public static readonly string AudioPath = Path.Combine(Folder, "audio.json");
    public static readonly string MicrophonePath = Path.Combine(Folder, "microphone.json");
    private static readonly string SecretsPath = Path.Combine(Folder, "secrets.bin");

    private Secrets _secrets;

    public Settings()
    {
        Directory.CreateDirectory(Folder);
        if (TryRead() is { } secrets) _secrets = secrets;
        else Write(_secrets = new Secrets(Guid.NewGuid().ToString(), ServerIdentity.CreatePfx(), []));
    }

    public ServerIdentity Identity =>
        new(_secrets.ServerId, Environment.MachineName, X509CertificateLoader.LoadPkcs12(_secrets.Pfx, null));

    public IReadOnlyList<PairedClient> Load() => _secrets.Clients;
    public void Save(IReadOnlyList<PairedClient> clients) => Write(_secrets = _secrets with { Clients = [.. clients] });

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Windens") is not null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Windens", $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue("Windens", false);
        }
    }

    private static Secrets? TryRead()
    {
        try
        {
            if (!File.Exists(SecretsPath)) return null;
            var data = ProtectedData.Unprotect(File.ReadAllBytes(SecretsPath), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Secrets>(data);
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            return null; // 壊れている場合は作り直す (再ペアリングが必要になる)
        }
    }

    private static void Write(Secrets secrets)
    {
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(secrets), null, DataProtectionScope.CurrentUser);
        var temp = SecretsPath + ".tmp";
        File.WriteAllBytes(temp, data);
        File.Move(temp, SecretsPath, true);
    }
}
