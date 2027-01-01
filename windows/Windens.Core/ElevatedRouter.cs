using System.Buffers.Binary;

namespace Windens.Core;

/// <summary>
/// サービスに繋がっていればフレームとして送り、繋がっていなければ自分で再生する。
/// 操作の途中で切り替わっても、キーが押されたまま残らないようにする。
/// </summary>
public sealed class ElevatedRouter(IInputSink local) : IInputSink
{
    private readonly Lock _lock = new();
    private readonly HashSet<KeyCode> _localKeys = [];
    private readonly HashSet<int> _localButtons = [];
    private Action<byte[]>? _send;
    private bool _remoteEntered, _localEntered;

    public void Attach(Action<byte[]> send)
    {
        lock (_lock) (_send, _remoteEntered) = (send, false);
    }

    public void Detach()
    {
        lock (_lock) (_send, _remoteEntered) = (null, false);
    }

    // 直後に必ず MoveTo が来るので、どちらで再生するかはそこで決める
    public void Enter() { }

    public void MoveTo(int x, int y)
    {
        lock (_lock)
        {
            if (_send is null)
            {
                EnterLocal();
                local.MoveTo(x, y);
                return;
            }
            var payload = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(payload, x);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4), y);
            _send(Wire.Encode(_remoteEntered ? FrameType.MouseMove : FrameType.Enter, payload));
            _remoteEntered = true;
            LeaveLocal();
        }
    }

    public void Button(int button, bool down)
    {
        lock (_lock)
        {
            if (UseLocal(_localButtons, button, down)) local.Button(button, down);
            else _send!(Wire.Encode(FrameType.MouseButton, [(byte)button, (byte)(down ? 1 : 0)]));
        }
    }

    public void Wheel(int dx, int dy)
    {
        lock (_lock)
        {
            if (!_remoteEntered) { EnterLocal(); local.Wheel(dx, dy); return; }
            var payload = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(payload, dx);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4), dy);
            _send!(Wire.Encode(FrameType.Wheel, payload));
        }
    }

    public void Key(KeyCode key, bool down)
    {
        lock (_lock)
        {
            if (UseLocal(_localKeys, key, down)) { local.Key(key, down); return; }
            var flags = (down ? 1 : 0) | (key.Extended ? 2 : 0) | (key.IsVirtualKey ? 4 : 0);
            _send!(Wire.Encode(FrameType.Key, [(byte)(key.Code >> 8), (byte)key.Code, (byte)flags]));
        }
    }

    public void Leave()
    {
        lock (_lock)
        {
            if (_remoteEntered) _send!(Wire.Encode(FrameType.Leave, []));
            _remoteEntered = false;
            LeaveLocal();
            _localKeys.Clear();
            _localButtons.Clear();
        }
    }

    /// <summary>自分で押したものは、途中でサービスに切り替わっても自分で離す。</summary>
    private bool UseLocal<T>(HashSet<T> held, T item, bool down)
    {
        if (!down && held.Remove(item)) return true;
        if (_remoteEntered) return false;
        EnterLocal();
        if (down) held.Add(item);
        return true;
    }

    private void EnterLocal()
    {
        if (_localEntered) return;
        _localEntered = true;
        local.Enter();
    }

    private void LeaveLocal()
    {
        if (!_localEntered) return;
        _localEntered = false;
        local.Leave();
    }
}
