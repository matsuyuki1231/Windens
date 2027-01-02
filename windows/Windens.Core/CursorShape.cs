namespace Windens.Core;

/// <summary>Windows のカーソルの形を、Mac でそのまま描ける乗算済み BGRA に変換する。</summary>
public static class CursorShape
{
    public const int Monochrome = 1, Color = 2, MaskedColor = 4; // DXGI_OUTDUPL_POINTER_SHAPE_TYPE

    private const uint Black = 0xFF000000, White = 0xFFFFFFFF;

    public static MediaPacket? Convert(int type, int width, int height, int pitch, ReadOnlySpan<byte> data)
    {
        if (type == Monochrome) height /= 2; // 上半分が AND、下半分が XOR のマスク
        if (width is <= 0 or > 1024 || height is <= 0 or > 1024 || pitch <= 0) return null;
        if (data.Length < (long)pitch * height * (type == Monochrome ? 2 : 1)) return null;
        if (pitch < (type == Monochrome ? (width + 7) / 8 : width * 4)) return null;

        var pixels = new uint[width * height];
        var inverted = new bool[width * height]; // 背景を反転する部分
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                if (type == Monochrome)
                {
                    bool Bit(ReadOnlySpan<byte> d, int row) => (d[row * pitch + x / 8] & 0x80 >> x % 8) != 0;
                    var (and, xor) = (Bit(data, y), Bit(data, y + height));
                    if (!and) pixels[i] = xor ? White : Black;
                    else inverted[i] = xor;
                    continue;
                }
                var p = data.Slice(y * pitch + x * 4, 4);
                if (type == MaskedColor)
                {
                    if (p[3] == 0) pixels[i] = Black | (uint)(p[2] << 16 | p[1] << 8 | p[0]);
                    else inverted[i] = (p[0] | p[1] | p[2]) != 0;
                    continue;
                }
                uint a = p[3];
                pixels[i] = a << 24 | p[2] * a / 255 << 16 | p[1] * a / 255 << 8 | p[0] * a / 255;
            }
        }

        // 反転は Mac で再現できないので、どんな背景でも見えるよう、白く縁取った黒にする
        for (var i = 0; i < pixels.Length; i++)
        {
            if (!inverted[i]) continue;
            pixels[i] = Black;
            var (x, y) = (i % width, i / width);
            foreach (var (nx, ny) in ((int, int)[])[(x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)])
            {
                var n = ny * width + nx;
                if (nx >= 0 && ny >= 0 && nx < width && ny < height && !inverted[n] && pixels[n] == 0) pixels[n] = White;
            }
        }

        var bytes = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), pixels[i]);
        return new MediaPacket(MediaKind.Cursor, width, height, bytes);
    }
}
