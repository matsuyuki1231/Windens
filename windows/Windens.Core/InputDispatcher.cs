using System.Buffers.Binary;

namespace Windens.Core;

public readonly record struct KeyCode(ushort Code, bool Extended, bool IsVirtualKey);

/// <summary>実際に入力を再生する先。</summary>
public interface IInputSink
{
    void Enter();
    void Leave();
    void MoveTo(int x, int y);
    void Button(int button, bool down);
    void Wheel(int dx, int dy);
    void Key(KeyCode key, bool down);
}

/// <summary>入力フレームを解釈する。切断時に押しっぱなしを残さないよう、押下中のキーも記録する。</summary>
public sealed class InputDispatcher(IInputSink sink)
{
    private readonly HashSet<KeyCode> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private bool _inside;

    public bool Handle(Frame frame)
    {
        var p = frame.Payload.AsSpan();
        switch (frame.Type)
        {
            case FrameType.Enter:
                Expect(p, 8);
                if (!_inside) { _inside = true; sink.Enter(); }
                Move(p);
                return true;
            case FrameType.Leave:
                Release();
                return true;
            case FrameType.MouseMove:
                Expect(p, 8);
                if (_inside) Move(p);
                return true;
            case FrameType.MouseButton:
                Expect(p, 2);
                if (!_inside || p[0] > 4) return true;
                var pressed = p[1] != 0;
                if (pressed ? _buttons.Add(p[0]) : _buttons.Remove(p[0])) sink.Button(p[0], pressed);
                return true;
            case FrameType.Wheel:
                Expect(p, 8);
                if (_inside) sink.Wheel(BinaryPrimitives.ReadInt32BigEndian(p), BinaryPrimitives.ReadInt32BigEndian(p[4..]));
                return true;
            case FrameType.Key:
                Expect(p, 3);
                if (!_inside) return true;
                var key = new KeyCode(BinaryPrimitives.ReadUInt16BigEndian(p), (p[2] & 2) != 0, (p[2] & 4) != 0);
                var down = (p[2] & 1) != 0;
                if (down) { _keys.Add(key); sink.Key(key, true); } // 連続する down はキーリピート
                else if (_keys.Remove(key)) sink.Key(key, false);
                return true;
            default:
                return false;
        }
    }

    public void Release()
    {
        foreach (var key in _keys) sink.Key(key, false);
        foreach (var button in _buttons) sink.Button(button, false);
        _keys.Clear();
        _buttons.Clear();
        if (_inside) { _inside = false; sink.Leave(); }
    }

    private void Move(ReadOnlySpan<byte> p) =>
        sink.MoveTo(BinaryPrimitives.ReadInt32BigEndian(p), BinaryPrimitives.ReadInt32BigEndian(p[4..]));

    private static void Expect(ReadOnlySpan<byte> p, int length)
    {
        if (p.Length != length) throw new InvalidDataException("bad payload length");
    }
}

public static class AbsoluteCoordinate
{
    /// <summary>ピクセル座標を SendInput の 0-65535 座標にする。Windows が逆変換したとき同じピクセルになるよう切り上げる。</summary>
    public static int Normalize(int value, int origin, int size)
    {
        long offset = Math.Clamp((long)value - origin, 0, size - 1);
        return (int)((offset * 65536 + size - 1) / size);
    }
}
