using System.Text;

namespace HashBoard.Core;

/// <summary>
/// A QR code maker for short text (the phone pairing link): byte mode, error correction level M, versions 1 to 10
/// (up to 213 bytes). Written from the QR code standard, with no packages.
/// </summary>
public sealed class QrCode
{
    // Level M, versions 1..10 (index 0 unused).
    static readonly int[] EccPerBlock = { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
    static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
    const int FormatEccBits = 0;    // M

    public int Version { get; }
    public int Size { get; }
    public int Mask { get; private set; }
    readonly bool[,] _dark;         // [y, x]
    readonly bool[,] _function;

    public bool this[int x, int y] => _dark[y, x];

    QrCode(int version)
    {
        Version = version;
        Size = version * 4 + 17;
        _dark = new bool[Size, Size];
        _function = new bool[Size, Size];
    }

    public static QrCode Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        int version = 1;
        for (; version <= 10; version++)
            if (4 + (version <= 9 ? 8 : 16) + data.Length * 8 <= DataCodewords(version) * 8) break;
        if (version > 10) throw new ArgumentException("Too long for a QR code here (at most 213 bytes).", nameof(text));

        // Mode, length, data, terminator, then pad to the capacity.
        var bits = new List<bool>();
        void Add(int value, int count) { for (int i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        Add(0b0100, 4);
        Add(data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data) Add(b, 8);
        int capacity = DataCodewords(version) * 8;
        Add(0, Math.Min(4, capacity - bits.Count));
        Add(0, (8 - bits.Count % 8) % 8);
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Add(pad, 8);
        var codewords = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) codewords[i >> 3] |= (byte)(0x80 >> (i & 7));

        var qr = new QrCode(version);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(AddEccAndInterleave(codewords, version));
        // Pick the mask with the lowest penalty, as the standard asks.
        int best = 0, bestScore = int.MaxValue;
        for (int m = 0; m < 8; m++)
        {
            qr.ApplyMask(m);
            qr.DrawFormatBits(m);
            int score = qr.Penalty();
            if (score < bestScore) { best = m; bestScore = score; }
            qr.ApplyMask(m);        // masks undo themselves
        }
        qr.Mask = best;
        qr.ApplyMask(best);
        qr.DrawFormatBits(best);
        return qr;
    }

    // ------------------------------------------------------------ sizes
    static int RawDataModules(int ver)
    {
        int result = (16 * ver + 128) * ver + 64;
        if (ver >= 2)
        {
            int numAlign = ver / 7 + 2;
            result -= (25 * numAlign - 10) * numAlign - 55;
            if (ver >= 7) result -= 36;
        }
        return result;
    }

    static int DataCodewords(int ver) => RawDataModules(ver) / 8 - EccPerBlock[ver] * Blocks[ver];

    static int[] AlignmentPositions(int ver)
    {
        if (ver == 1) return Array.Empty<int>();
        int numAlign = ver / 7 + 2;
        int step = (ver * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
        var result = new int[numAlign];
        result[0] = 6;
        for (int i = numAlign - 1, pos = ver * 4 + 17 - 7; i >= 1; i--, pos -= step) result[i] = pos;
        return result;
    }

    // ------------------------------------------------------------ drawing
    void Set(int x, int y, bool dark) { _dark[y, x] = dark; _function[y, x] = true; }

    void DrawFunctionPatterns()
    {
        for (int i = 0; i < Size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        DrawFinder(3, 3); DrawFinder(Size - 4, 3); DrawFinder(3, Size - 4);
        var align = AlignmentPositions(Version);
        for (int i = 0; i < align.Length; i++)
            for (int j = 0; j < align.Length; j++)
                if (!(i == 0 && j == 0 || i == 0 && j == align.Length - 1 || i == align.Length - 1 && j == 0))
                    DrawAlignment(align[i], align[j]);
        DrawFormatBits(0);
        DrawVersion();
    }

    void DrawFinder(int x, int y)
    {
        for (int dy = -4; dy <= 4; dy++)
            for (int dx = -4; dx <= 4; dx++)
            {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int xx = x + dx, yy = y + dy;
                if (xx >= 0 && xx < Size && yy >= 0 && yy < Size) Set(xx, yy, dist != 2 && dist != 4);
            }
    }

    void DrawAlignment(int x, int y)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    /// <summary>The 15 format bits (level M and the mask), twice, plus the always-dark module.</summary>
    void DrawFormatBits(int mask)
    {
        int data = FormatEccBits << 3 | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = (data << 10 | rem) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (int i = 0; i <= 5; i++) Set(8, i, Bit(i));
        Set(8, 7, Bit(6));
        Set(8, 8, Bit(7));
        Set(7, 8, Bit(8));
        for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(i));
        for (int i = 0; i < 8; i++) Set(Size - 1 - i, 8, Bit(i));
        for (int i = 8; i < 15; i++) Set(8, Size - 15 + i, Bit(i));
        Set(8, Size - 8, true);
    }

    public static int FormatBits(int mask)
    {
        int data = FormatEccBits << 3 | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return (data << 10 | rem) ^ 0x5412;
    }

    void DrawVersion()
    {
        if (Version < 7) return;
        int rem = Version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        long bits = (long)Version << 12 | (long)rem;
        for (int i = 0; i < 18; i++)
        {
            bool bit = ((bits >> i) & 1) != 0;
            int a = Size - 11 + i % 3, b = i / 3;
            Set(a, b, bit);
            Set(b, a, bit);
        }
    }

    void DrawCodewords(byte[] data)
    {
        int i = 0;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < Size; vert++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? Size - 1 - vert : vert;
                    if (!_function[y, x] && i < data.Length * 8)
                    {
                        _dark[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                        i++;
                    }
                }
        }
    }

    void ApplyMask(int mask)
    {
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                if (_function[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert) _dark[y, x] = !_dark[y, x];
            }
    }

    // ------------------------------------------------------------ error correction
    static byte[] AddEccAndInterleave(byte[] data, int ver)
    {
        int numBlocks = Blocks[ver], eccLen = EccPerBlock[ver];
        int raw = RawDataModules(ver) / 8;
        int numShort = numBlocks - raw % numBlocks;
        int shortLen = raw / numBlocks;
        var divisor = RsDivisor(eccLen);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            int len = shortLen - eccLen + (i < numShort ? 0 : 1);
            var dat = data.AsSpan(k, len).ToArray();
            k += len;
            var block = new byte[shortLen + 1];
            Array.Copy(dat, block, dat.Length);
            var ecc = RsRemainder(dat, divisor);
            Array.Copy(ecc, 0, block, block.Length - eccLen, eccLen);
            blocks.Add(block);
        }
        var result = new byte[raw];
        for (int i = 0, k = 0; i < blocks[0].Length; i++)
            for (int j = 0; j < blocks.Count; j++)
                if (i != shortLen - eccLen || j >= numShort) result[k++] = blocks[j][i];
        return result;
    }

    static byte[] RsDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < result.Length; j++)
            {
                result[j] = (byte)GfMul(result[j], root);
                if (j + 1 < result.Length) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    static byte[] RsRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            int factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= (byte)GfMul(divisor[i], factor);
        }
        return result;
    }

    static int GfMul(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return z & 0xFF;
    }

    // ------------------------------------------------------------ choosing the mask
    int Penalty()
    {
        int score = 0;
        // Runs of 5 or more of one colour, in rows and columns.
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < Size; a++)
            {
                int run = 1;
                for (int b = 1; b < Size; b++)
                {
                    bool cur = pass == 0 ? _dark[a, b] : _dark[b, a];
                    bool prev = pass == 0 ? _dark[a, b - 1] : _dark[b - 1, a];
                    if (cur == prev) run++;
                    else { if (run >= 5) score += 3 + run - 5; run = 1; }
                }
                if (run >= 5) score += 3 + run - 5;
            }
        // 2x2 blocks of one colour.
        for (int y = 0; y < Size - 1; y++)
            for (int x = 0; x < Size - 1; x++)
                if (_dark[y, x] == _dark[y, x + 1] && _dark[y, x] == _dark[y + 1, x] && _dark[y, x] == _dark[y + 1, x + 1]) score += 3;
        // Patterns that look like a finder (1:1:3:1:1 with 4 light on one side).
        bool[] p1 = { true, false, true, true, true, false, true, false, false, false, false };
        bool[] p2 = { false, false, false, false, true, false, true, true, true, false, true };
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < Size; a++)
                for (int b = 0; b + 11 <= Size; b++)
                {
                    bool m1 = true, m2 = true;
                    for (int k = 0; k < 11 && (m1 || m2); k++)
                    {
                        bool v = pass == 0 ? _dark[a, b + k] : _dark[b + k, a];
                        m1 &= v == p1[k];
                        m2 &= v == p2[k];
                    }
                    if (m1) score += 40;
                    if (m2) score += 40;
                }
        // Balance of dark and light.
        int dark = 0;
        foreach (var d in _dark) if (d) dark++;
        int total = Size * Size;
        score += Math.Abs(dark * 20 - total * 10) / total * 10;
        return score;
    }
}
