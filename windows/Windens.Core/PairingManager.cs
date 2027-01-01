using System.Security.Cryptography;

namespace Windens.Core;

public sealed record PairedClient(string Id, string Name, byte[] Key);

public interface IPairingStore
{
    IReadOnlyList<PairedClient> Load();
    void Save(IReadOnlyList<PairedClient> clients);
}

/// <summary>ペアリングコードと、登録済みの Mac を管理する。</summary>
public sealed class PairingManager(IPairingStore store, TimeProvider? time = null)
{
    // 読み間違えやすい I, O, 0, 1 を除いた 32 文字 (8 文字で 40 bit)
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int MaxFailures = 3;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly List<PairedClient> _clients = [.. store.Load()];
    private string? _code;
    private DateTimeOffset _expires;
    private int _failures;

    public event Action? Changed;
    public event Action<string>? ClientRemoved;

    public IReadOnlyList<PairedClient> Clients { get { lock (_lock) return [.. _clients]; } }

    /// <summary>有効なコード。受付中でなければ null。</summary>
    public string? CurrentCode
    {
        get { lock (_lock) return _code is not null && _time.GetUtcNow() < _expires ? _code : null; }
    }

    public string OpenPairing()
    {
        string code;
        lock (_lock) code = NewCode();
        Changed?.Invoke();
        return code;
    }

    public void ClosePairing()
    {
        lock (_lock) _code = null;
        Changed?.Invoke();
    }

    public byte[]? KeyFor(string clientId)
    {
        lock (_lock) return _clients.Find(c => c.Id == clientId)?.Key;
    }

    /// <summary>コードが推測され続けないよう、規定回数失敗したら作り直す。</summary>
    public void ReportFailure()
    {
        lock (_lock)
        {
            if (_code is null || ++_failures < MaxFailures) return;
            NewCode();
        }
        Changed?.Invoke();
    }

    /// <summary>使われたコードを無効にして登録する。コードが既に使用済みなら null。</summary>
    public byte[]? Complete(string usedCode, string clientId, string name)
    {
        byte[] key;
        lock (_lock)
        {
            if (_code != usedCode) return null;
            _code = null;
            key = RandomNumberGenerator.GetBytes(32);
            _clients.RemoveAll(c => c.Id == clientId);
            _clients.Add(new PairedClient(clientId, name, key));
            store.Save([.. _clients]);
        }
        Changed?.Invoke();
        return key;
    }

    public void Remove(string clientId)
    {
        lock (_lock)
        {
            _clients.RemoveAll(c => c.Id == clientId);
            store.Save([.. _clients]);
        }
        ClientRemoved?.Invoke(clientId);
        Changed?.Invoke();
    }

    private string NewCode()
    {
        var chars = RandomNumberGenerator.GetString(Alphabet, 8);
        _code = $"{chars[..4]}-{chars[4..]}";
        _expires = _time.GetUtcNow() + CodeLifetime;
        _failures = 0;
        return _code;
    }
}
