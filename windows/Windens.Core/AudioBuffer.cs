using System.Buffers.Binary;

namespace Windens.Core;

/// <summary>
/// 届いた音をためて、途切れないように取り出す。Mac 側の Windens/Core/AudioBuffer.swift と同じ方式で、
/// 通信の揺れに合わせてためる量を増減し、両者の時計のずれは再生の速さを 0.5% 以内で変えて吸収する。
/// 受信するスレッドと、鳴らすスレッドの両方から使える。
/// </summary>
public sealed class AudioBuffer
{
    private const int Capacity = 1 << 16, Mask = Capacity - 1, Rate = AudioFormat.SampleRate;
    public const double MinTarget = 0.03 * Rate, MaxTarget = 0.15 * Rate;
    private const double Step = 0.02 * Rate;

    private readonly Lock _lock = new();
    private readonly float[] _left = new float[Capacity], _right = new float[Capacity];
    private long _written;
    private double _position, _average, _steady, _target = 0.04 * Rate, _sinceUnderrun = double.PositiveInfinity;
    private float _gain, _lastLeft, _lastRight;
    private bool _playing;

    /// <summary>ためておく量 (フレーム)。</summary>
    public double Target { get { lock (_lock) return _target; } }
    public double Level { get { lock (_lock) return _written - _position; } }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            // 間が空いてすぐ後に届いたのなら、通信が遅れて途切れたとみなす
            if (!_playing && _sinceUnderrun < 0.5 * Rate)
            {
                _target = Math.Min(_target + Step, MaxTarget);
                _sinceUnderrun = double.PositiveInfinity;
            }
            for (; data.Length >= AudioFormat.FrameSize; data = data[AudioFormat.FrameSize..])
            {
                _left[_written & Mask] = BinaryPrimitives.ReadInt16LittleEndian(data) / 32768f;
                _right[_written & Mask] = BinaryPrimitives.ReadInt16LittleEndian(data[2..]) / 32768f;
                _written++;
            }
            if (_written - _position > _target + 0.15 * Rate)
            {
                _position = _written - _target; // 遅れて一度に届いた分は捨てる
                _average = _target;
                _gain = 0;
            }
        }
    }

    /// <summary>左右交互に output を埋める。足りない分は無音にする。</summary>
    public void Read(Span<float> output)
    {
        lock (_lock)
        {
            var count = output.Length / 2;
            var goal = Math.Max(_target, count + 0.01 * Rate); // 一度に読み取る量より少ないと、毎回途切れる
            if (!_playing && _written - _position >= goal)
            {
                _playing = true;
                _position = _written - goal;
                _average = goal;
                _gain = 0;
                _steady = 0;
            }
            _average += (_written - _position - _average) * 0.02;
            var rate = 1 + Math.Clamp((_average - goal) / goal * 0.005, -0.005, 0.005);
            for (var i = 0; i < count; i++)
            {
                var index = (long)_position;
                if (_playing && index + 2 >= _written) (_playing, _sinceUnderrun) = (false, 0);
                if (_playing)
                {
                    var t = (float)(_position - index);
                    _gain = Math.Min(_gain + 1 / 240f, 1);
                    (_lastLeft, _lastRight) = (Interpolate(_left, index, t) * _gain, Interpolate(_right, index, t) * _gain);
                    _position += rate;
                }
                else
                {
                    (_lastLeft, _lastRight) = (_lastLeft * 0.98f, _lastRight * 0.98f); // 急に 0 にすると雑音になる
                }
                (output[i * 2], output[i * 2 + 1]) = (_lastLeft, _lastRight);
            }
            if (!_playing) _sinceUnderrun += count;
            else if ((_steady += count) > 30 * Rate) (_steady, _target) = (0, Math.Max(_target - Step / 2, MinTarget));
        }
    }

    private static float Interpolate(float[] s, long index, float t)
    {
        float a = s[Math.Max(index - 1, 0) & Mask], b = s[index & Mask], c = s[(index + 1) & Mask], d = s[(index + 2) & Mask];
        return b + 0.5f * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));
    }
}
