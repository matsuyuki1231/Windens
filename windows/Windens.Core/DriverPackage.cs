using System.IO.Compression;
using System.Security.Cryptography;

namespace Windens.Core;

/// <summary>
/// 公式の配布ページから取得する Virtual Display Driver。動作を確かめた版だけを使うよう、中身のハッシュを固定する。
/// 版を上げるときは、Url と Sha256 を一緒に変える。
/// </summary>
public sealed record DriverPackage(byte[] Inf, byte[] Catalog, byte[] Library, byte[] Settings)
{
    public const string Version = "26.12.3";
    public const string Page = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/latest";
    public const string Url = $"https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/{Version}/VirtualDisplayDriver-x64.Driver.Only.zip";
    public const string Sha256 = "9238068c6288e05445381e7bfb111d71e1a554d44f5f9293d5156d181c83c066";
    public const int MaxSize = 4 * 1024 * 1024;

    public const string InfName = "MttVDD.inf", CatalogName = "MttVDD.cat", LibraryName = "MttVDD.dll", SettingsName = "vdd_settings.xml";

    /// <summary>ハッシュが違えば InvalidDataException。</summary>
    public static DriverPackage Open(byte[] zip, string sha256 = Sha256)
    {
        if (!Convert.ToHexStringLower(SHA256.HashData(zip)).Equals(sha256, StringComparison.Ordinal))
            throw new InvalidDataException("ダウンロードしたドライバの内容が、確認済みのものと一致しません。");
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        byte[] Read(string name)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"{name}がありません。");
            using var source = entry.Open();
            var output = new MemoryStream();
            source.CopyTo(output);
            return output.ToArray();
        }
        return new DriverPackage(Read(InfName), Read(CatalogName), Read(LibraryName), Read(SettingsName));
    }
}
