using System.Text.Json;

namespace Windens.Audio;

/// <summary>選ばれた機器を path に保存する。null なら自動。</summary>
internal sealed class DeviceChoice
{
    private sealed record Saved(string? DeviceId = null);

    private readonly string _path;
    private volatile Saved _saved;

    public DeviceChoice(string path)
    {
        _path = path;
        try { _saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _saved = new(); }
    }

    public string? Id
    {
        get => _saved.DeviceId;
        set
        {
            _saved = new Saved(value);
            try { File.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(_saved)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 次の起動までは有効
        }
    }
}
