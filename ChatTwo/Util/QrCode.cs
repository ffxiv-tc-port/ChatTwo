using System.Text;

namespace ChatTwo.Util;

/// <summary>
/// 本機產生 QR code（位元組模式、UTF-8、錯誤更正等級 M、版本 1～10），給設定頁讓手機掃網頁介面網址。
/// 不引用 Dalamud（離線測試直接編這個檔）。回傳 [row, column]，true＝深色；不含四格靜區（由繪製端留白）。
/// </summary>
internal static class QrCode
{
    private const int MaxVersion = 10;

    // ISO/IEC 18004 table 9, error correction level M, index = version.
    private static readonly int[] EccPerBlockM = [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] BlocksM = [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    /// <summary>內容超過版本 10 的容量回 null。</summary>
    internal static bool[,]? Encode(string text, int forceMask = -1)
    {
        var data = Encoding.UTF8.GetBytes(text);
        for (var version = 1; version <= MaxVersion; version++)
        {
            var countBits = version < 10 ? 8 : 16;
            var capacityBits = DataCodewords(version) * 8;
            if (4 + countBits + data.Length * 8 > capacityBits)
                continue;

            var codewords = AddEcc(version, BuildDataCodewords(data, countBits, capacityBits));
            return Render(version, codewords, forceMask);
        }

        return null;
    }

    private static int RawDataModules(int version)
    {
        var result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            var numAlign = version / 7 + 2;
            result -= (25 * numAlign - 10) * numAlign - 55;
            if (version >= 7)
                result -= 36;
        }

        return result;
    }

    private static int DataCodewords(int version)
        => RawDataModules(version) / 8 - EccPerBlockM[version] * BlocksM[version];

    private static byte[] BuildDataCodewords(byte[] data, int countBits, int capacityBits)
    {
        var bits = new List<bool>(capacityBits);
        void Append(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        Append(0b0100, 4);
        Append(data.Length, countBits);
        foreach (var b in data)
            Append(b, 8);

        Append(0, Math.Min(4, capacityBits - bits.Count));
        Append(0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11)
            Append(pad, 8);

        var result = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i])
                result[i >> 3] |= (byte)(0x80 >> (i & 7));
        return result;
    }

    private static byte[] AddEcc(int version, byte[] data)
    {
        var numBlocks = BlocksM[version];
        var eccLen = EccPerBlockM[version];
        var rawCodewords = RawDataModules(version) / 8;
        var numShortBlocks = numBlocks - rawCodewords % numBlocks;
        var shortBlockLen = rawCodewords / numBlocks;
        var divisor = ReedSolomonDivisor(eccLen);

        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            var datLen = shortBlockLen - eccLen + (i < numShortBlocks ? 0 : 1);
            var dat = data.AsSpan(k, datLen).ToArray();
            k += datLen;
            var ecc = ReedSolomonRemainder(dat, divisor);
            var block = new byte[shortBlockLen + 1];
            dat.CopyTo(block, 0);
            ecc.CopyTo(block, shortBlockLen + 1 - eccLen);
            blocks.Add(block);
        }

        // Short blocks carry one placeholder byte at the data/ecc boundary, which interleaving skips.
        var result = new List<byte>(rawCodewords);
        for (var i = 0; i < shortBlockLen + 1; i++)
            for (var j = 0; j < blocks.Count; j++)
                if (i != shortBlockLen - eccLen || j >= numShortBlocks)
                    result.Add(blocks[j][i]);
        return result.ToArray();
    }

    private static byte GfMultiply(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }

        return (byte)z;
    }

    private static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < result.Length; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < result.Length)
                    result[j] ^= result[j + 1];
            }

            root = GfMultiply(root, 0x02);
        }

        return result;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++)
                result[i] ^= GfMultiply(divisor[i], factor);
        }

        return result;
    }

    private static bool[,] Render(int version, byte[] codewords, int forceMask)
    {
        var size = version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        void SetFunction(int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        for (var i = 0; i < size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }

        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size)
                        continue;
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(x, y, dist != 2 && dist != 4);
                }

        var align = AlignmentPositions(version, size);
        for (var i = 0; i < align.Length; i++)
            for (var j = 0; j < align.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0))
                    continue;
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        SetFunction(align[i] + dx, align[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }

        // Reserve the format areas now so the codeword placement skips them; the real bits are written per mask.
        DrawFormatBits(0, size, SetFunction);
        if (version >= 7)
        {
            var rem = version;
            for (var i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            var bits = (version << 12) | rem;
            for (var i = 0; i < 18; i++)
            {
                var dark = ((bits >> i) & 1) != 0;
                int a = size - 11 + i % 3, b = i / 3;
                SetFunction(a, b, dark);
                SetFunction(b, a, dark);
            }
        }

        var bitIndex = 0;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            for (var vert = 0; vert < size; vert++)
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (isFunction[y, x] || bitIndex >= codewords.Length * 8)
                        continue;
                    modules[y, x] = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                    bitIndex++;
                }
        }

        var bestMask = forceMask;
        if (bestMask is < 0 or > 7)
        {
            var bestPenalty = int.MaxValue;
            for (var mask = 0; mask < 8; mask++)
            {
                ApplyMask(mask, modules, isFunction, size);
                DrawFormatBits(mask, size, SetFunction);
                var penalty = Penalty(modules, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                }

                ApplyMask(mask, modules, isFunction, size);
            }
        }

        ApplyMask(bestMask, modules, isFunction, size);
        DrawFormatBits(bestMask, size, SetFunction);
        return modules;
    }

    private static int[] AlignmentPositions(int version, int size)
    {
        if (version == 1)
            return [];
        var numAlign = version / 7 + 2;
        var step = (version * 8 + numAlign * 3 + 5) / (numAlign * 4 - 4) * 2;
        var result = new int[numAlign];
        result[0] = 6;
        for (int i = numAlign - 1, pos = size - 7; i >= 1; i--, pos -= step)
            result[i] = pos;
        return result;
    }

    private static void DrawFormatBits(int mask, int size, Action<int, int, bool> set)
    {
        // Level M has format indicator 00.
        var data = mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;

        for (var i = 0; i <= 5; i++)
            set(8, i, Bit(i));
        set(8, 7, Bit(6));
        set(8, 8, Bit(7));
        set(7, 8, Bit(8));
        for (var i = 9; i < 15; i++)
            set(14 - i, 8, Bit(i));

        for (var i = 0; i < 8; i++)
            set(size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++)
            set(8, size - 15 + i, Bit(i));
        set(8, size - 8, true);
    }

    private static void ApplyMask(int mask, bool[,] modules, bool[,] isFunction, int size)
    {
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                    continue;
                var invert = mask switch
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
                if (invert)
                    modules[y, x] = !modules[y, x];
            }
    }

    // Penalty rules N1-N4 of ISO/IEC 18004 section 7.8.3; only used to pick a mask, any mask decodes.
    private static int Penalty(bool[,] m, int size)
    {
        var score = 0;
        for (var pass = 0; pass < 2; pass++)
            for (var a = 0; a < size; a++)
            {
                var run = 1;
                for (var b = 1; b <= size; b++)
                {
                    var same = b < size && Get(m, pass, a, b) == Get(m, pass, a, b - 1);
                    if (same)
                    {
                        run++;
                        continue;
                    }

                    if (run >= 5)
                        score += 3 + run - 5;
                    run = 1;
                }

                for (var b = 0; b + 11 <= size; b++)
                    if (MatchesFinderLike(m, pass, a, b))
                        score += 40;
            }

        var dark = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if (m[y, x])
                    dark++;
                if (x + 1 < size && y + 1 < size && m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1])
                    score += 3;
            }

        var total = size * size;
        score += (Math.Abs(dark * 20 - total * 10) + total - 1) / total * 10 - 10;
        return score;
    }

    private static bool Get(bool[,] m, int pass, int a, int b) => pass == 0 ? m[a, b] : m[b, a];

    private static readonly bool[] FinderA = [true, false, true, true, true, false, true, false, false, false, false];
    private static readonly bool[] FinderB = [false, false, false, false, true, false, true, true, true, false, true];

    private static bool MatchesFinderLike(bool[,] m, int pass, int a, int b)
    {
        bool matchA = true, matchB = true;
        for (var i = 0; i < 11; i++)
        {
            var v = Get(m, pass, a, b + i);
            matchA &= v == FinderA[i];
            matchB &= v == FinderB[i];
        }

        return matchA || matchB;
    }
}
