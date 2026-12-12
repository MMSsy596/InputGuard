using System.Text;

namespace InputGuard.Core.Productivity;

/// <summary>
/// Pure, zero-dependency ISO/IEC 18004 QR Code matrix generator (Versions 1..8, ECC Level M, Byte mode).
/// Encodes URLs and pairing strings up to 152 UTF-8 bytes with Reed-Solomon GF(256) error correction
/// and automatic optimal mask selection.
/// </summary>
public sealed class QrCodeMatrix
{
    private readonly record struct VersionSpec(
        int Version,
        int EcCodewordsPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords,
        int[] AlignmentCenters)
    {
        public int TotalDataCodewords =>
            (Group1Blocks * Group1DataCodewords) + (Group2Blocks * Group2DataCodewords);
    }

    // ISO/IEC 18004 Table 9 — Error Correction Level M (format indicator bits = 0b00)
    private static readonly VersionSpec[] SpecsLevelM =
    {
        new(1, 10, 1, 16, 0, 0, Array.Empty<int>()),
        new(2, 16, 1, 28, 0, 0, new[] { 6, 18 }),
        new(3, 26, 1, 44, 0, 0, new[] { 6, 22 }),
        new(4, 18, 2, 32, 0, 0, new[] { 6, 26 }),
        new(5, 24, 2, 43, 0, 0, new[] { 6, 30 }),
        new(6, 16, 4, 27, 0, 0, new[] { 6, 34 }),
        new(7, 18, 4, 31, 0, 0, new[] { 6, 22, 38 }),
        new(8, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
        new(9, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
        new(10, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
        new(11, 30, 1, 50, 4, 51, new[] { 6, 30, 54 }),
        new(12, 22, 6, 36, 2, 37, new[] { 6, 32, 58 }),
        new(13, 22, 8, 37, 1, 38, new[] { 6, 34, 62 }),
        new(14, 24, 4, 40, 5, 41, new[] { 6, 26, 46, 66 }),
        new(15, 24, 5, 41, 5, 42, new[] { 6, 26, 48, 70 }),
        new(16, 28, 7, 45, 3, 46, new[] { 6, 26, 50, 74 }),
        new(17, 28, 10, 46, 1, 47, new[] { 6, 30, 54, 78 }),
        new(18, 26, 9, 43, 4, 44, new[] { 6, 30, 56, 82 }),
        new(19, 26, 3, 44, 11, 45, new[] { 6, 30, 58, 86 }),
        new(20, 26, 3, 41, 13, 42, new[] { 6, 34, 62, 90 })
    };

    public const int MaxByteCapacity = 666;

    private readonly bool[,] _modules;

    private QrCodeMatrix(int size, bool[,] modules)
    {
        Size = size;
        _modules = modules;
    }

    public int Size { get; }

    public bool this[int x, int y] =>
        x >= 0 && x < Size && y >= 0 && y < Size && _modules[y, x];

    public static QrCodeMatrix Encode(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        byte[] payload = Encoding.UTF8.GetBytes(text);

        // Byte mode: 4-bit mode (0100) + 8-bit length (v1..9) or 16-bit length (v10..40) + payload bytes
        VersionSpec? chosen = null;
        foreach (var spec in SpecsLevelM)
        {
            int countBits = spec.Version >= 10 ? 16 : 8;
            int capacityBytes = ((spec.TotalDataCodewords * 8) - 4 - countBits) / 8;
            if (payload.Length <= capacityBytes)
            {
                chosen = spec;
                break;
            }
        }

        if (chosen is null)
        {
            throw new ArgumentOutOfRangeException(nameof(text), $"Chuỗi mã QR vượt quá giới hạn {MaxByteCapacity} byte UTF-8.");
        }

        VersionSpec v = chosen.Value;
        byte[] dataCodewords = BuildDataCodewords(payload, v.TotalDataCodewords, v.Version >= 10 ? 16 : 8);
        byte[] allCodewords = InterleaveWithEcc(dataCodewords, v);

        int size = 17 + (4 * v.Version);
        bool[,] baseModules = new bool[size, size];
        bool[,] isFunction = new bool[size, size];

        DrawFunctionPatterns(v, size, baseModules, isFunction);
        DrawCodewords(allCodewords, size, baseModules, isFunction);

        // Pick optimal mask (0..7) minimizing ISO penalty score
        int bestMask = 0;
        int lowestPenalty = int.MaxValue;
        bool[,]? bestGrid = null;

        for (int mask = 0; mask < 8; mask++)
        {
            bool[,] candidate = (bool[,])baseModules.Clone();
            ApplyMask(mask, size, candidate, isFunction);
            DrawFormatBits(mask, size, candidate, isFunction: null);
            int penalty = ComputePenaltyScore(size, candidate);
            if (penalty < lowestPenalty)
            {
                lowestPenalty = penalty;
                bestMask = mask;
                bestGrid = candidate;
            }
        }

        _ = bestMask;
        return new QrCodeMatrix(size, bestGrid!);
    }

    private static byte[] BuildDataCodewords(byte[] payload, int totalDataCodewords, int charCountBits)
    {
        var bits = new List<bool>(totalDataCodewords * 8);

        // Mode indicator: Byte = 0100
        AppendBits(bits, 0b0100, 4);
        // Character count indicator (8 bits for v1..9, 16 bits for v10..40)
        AppendBits(bits, payload.Length, charCountBits);

        foreach (byte b in payload)
        {
            AppendBits(bits, b, 8);
        }

        int capacityBits = totalDataCodewords * 8;
        int terminatorLen = Math.Min(4, capacityBits - bits.Count);
        AppendBits(bits, 0, terminatorLen);

        while (bits.Count % 8 != 0)
        {
            bits.Add(false);
        }

        byte[] padBytes = { 0xEC, 0x11 };
        int padIdx = 0;
        while (bits.Count < capacityBits)
        {
            AppendBits(bits, padBytes[padIdx % 2], 8);
            padIdx++;
        }

        byte[] result = new byte[totalDataCodewords];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i])
            {
                result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            }
        }

        return result;
    }

    private static void AppendBits(List<bool> bits, int val, int bitCount)
    {
        for (int i = bitCount - 1; i >= 0; i--)
        {
            bits.Add(((val >> i) & 1) != 0);
        }
    }

    private static byte[] InterleaveWithEcc(byte[] data, VersionSpec spec)
    {
        int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var eccBlocks = new byte[totalBlocks][];
        byte[] rsDivisor = ComputeReedSolomonDivisor(spec.EcCodewordsPerBlock);

        int offset = 0;
        for (int b = 0; b < totalBlocks; b++)
        {
            int blockLen = b < spec.Group1Blocks ? spec.Group1DataCodewords : spec.Group2DataCodewords;
            byte[] block = new byte[blockLen];
            Array.Copy(data, offset, block, 0, blockLen);
            offset += blockLen;

            dataBlocks[b] = block;
            eccBlocks[b] = ComputeReedSolomonRemainder(block, rsDivisor);
        }

        int maxDataBlockLen = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        var output = new List<byte>(spec.TotalDataCodewords + (totalBlocks * spec.EcCodewordsPerBlock));

        for (int col = 0; col < maxDataBlockLen; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                if (col < dataBlocks[b].Length)
                {
                    output.Add(dataBlocks[b][col]);
                }
            }
        }

        for (int col = 0; col < spec.EcCodewordsPerBlock; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                output.Add(eccBlocks[b][col]);
            }
        }

        return output.ToArray();
    }

    private static byte[] ComputeReedSolomonDivisor(int degree)
    {
        byte[] result = new byte[degree];
        result[degree - 1] = 1;

        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < degree)
                {
                    result[j] ^= result[j + 1];
                }
            }

            root = GfMultiply(root, 0x02);
        }

        return result;
    }

    private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        byte[] result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++)
            {
                result[i] ^= GfMultiply(divisor[i], factor);
            }
        }

        return result;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }

        return (byte)z;
    }

    private static void DrawFunctionPatterns(VersionSpec spec, int size, bool[,] modules, bool[,] isFunction)
    {
        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunctionModule(6, i, i % 2 == 0, size, modules, isFunction);
            SetFunctionModule(i, 6, i % 2 == 0, size, modules, isFunction);
        }

        // 3 Finder patterns + white separators
        DrawFinderPattern(3, 3, size, modules, isFunction);
        DrawFinderPattern(size - 4, 3, size, modules, isFunction);
        DrawFinderPattern(3, size - 4, size, modules, isFunction);

        // Alignment patterns
        int[] align = spec.AlignmentCenters;
        for (int i = 0; i < align.Length; i++)
        {
            for (int j = 0; j < align.Length; j++)
            {
                // Skip the 3 finder corners
                if ((i == 0 && j == 0)
                    || (i == 0 && j == align.Length - 1)
                    || (i == align.Length - 1 && j == 0))
                {
                    continue;
                }

                DrawAlignmentPattern(align[i], align[j], size, modules, isFunction);
            }
        }

        // Reserve format bits + dark module
        DrawFormatBits(0, size, modules, isFunction);

        // Version bits for v >= 7
        if (spec.Version >= 7)
        {
            DrawVersionBits(spec.Version, size, modules, isFunction);
        }
    }

    private static void DrawFinderPattern(int cx, int cy, int size, bool[,] modules, bool[,] isFunction)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx;
                int y = cy + dy;
                if (x >= 0 && x < size && y >= 0 && y < size)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    bool dark = dist != 2 && dist != 4;
                    SetFunctionModule(x, y, dark, size, modules, isFunction);
                }
            }
        }
    }

    private static void DrawAlignmentPattern(int cx, int cy, int size, bool[,] modules, bool[,] isFunction)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunctionModule(cx + dx, cy + dy, dist != 1, size, modules, isFunction);
            }
        }
    }

    private static void DrawFormatBits(int mask, int size, bool[,] modules, bool[,]? isFunction)
    {
        // ECC Level M indicator = 0b00
        int data = (0b00 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }

        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy around top-left finder
        for (int i = 0; i <= 5; i++) SetFormatBit(8, i, GetBit(bits, i), size, modules, isFunction);
        SetFormatBit(8, 7, GetBit(bits, 6), size, modules, isFunction);
        SetFormatBit(8, 8, GetBit(bits, 7), size, modules, isFunction);
        SetFormatBit(7, 8, GetBit(bits, 8), size, modules, isFunction);
        for (int i = 9; i < 15; i++) SetFormatBit(14 - i, 8, GetBit(bits, i), size, modules, isFunction);

        // Second copy along bottom-left and top-right
        for (int i = 0; i < 8; i++) SetFormatBit(size - 1 - i, 8, GetBit(bits, i), size, modules, isFunction);
        for (int i = 8; i < 15; i++) SetFormatBit(8, size - 15 + i, GetBit(bits, i), size, modules, isFunction);

        // Always-dark module
        SetFormatBit(8, size - 8, true, size, modules, isFunction);
    }

    private static void DrawVersionBits(int version, int size, bool[,] modules, bool[,] isFunction)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        }

        int bits = (version << 12) | rem;
        for (int i = 0; i < 18; i++)
        {
            bool dark = GetBit(bits, i);
            int a = size - 11 + (i % 3);
            int b = i / 3;
            SetFunctionModule(a, b, dark, size, modules, isFunction);
            SetFunctionModule(b, a, dark, size, modules, isFunction);
        }
    }

    private static void DrawCodewords(byte[] codewords, int size, bool[,] modules, bool[,] isFunction)
    {
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5; // Skip vertical timing column
            }

            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;

                    if (!isFunction[y, x] && bitIdx < totalBits)
                    {
                        bool dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        modules[y, x] = dark;
                        bitIdx++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(int mask, int size, bool[,] modules, bool[,] isFunction)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                {
                    continue;
                }

                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((y / 2) + (x / 3)) % 2 == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => (((x * y) % 2) + ((x * y) % 3)) % 2 == 0,
                    _ => (((x + y) % 2) + ((x * y) % 3)) % 2 == 0
                };

                if (invert)
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    private static int ComputePenaltyScore(int size, bool[,] modules)
    {
        int penalty = 0;

        // N1: Adjacent modules in row/col of same color (5+ consecutive)
        for (int y = 0; y < size; y++)
        {
            int runLen = 1;
            for (int x = 1; x < size; x++)
            {
                if (modules[y, x] == modules[y, x - 1])
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runLen = 1;
                }
            }
        }

        for (int x = 0; x < size; x++)
        {
            int runLen = 1;
            for (int y = 1; y < size; y++)
            {
                if (modules[y, x] == modules[y - 1, x])
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runLen = 1;
                }
            }
        }

        // N2: 2x2 homogeneous blocks
        int darkCount = 0;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool c = modules[y, x];
                if (c) darkCount++;
                if (x + 1 < size && y + 1 < size
                    && c == modules[y, x + 1]
                    && c == modules[y + 1, x]
                    && c == modules[y + 1, x + 1])
                {
                    penalty += 3;
                }
            }
        }

        // N4: Dark/light balance deviation from 50%
        int total = size * size;
        int k = Math.Abs((darkCount * 20) - (total * 10)) / total;
        penalty += k * 10;

        return penalty;
    }

    private static bool GetBit(int val, int bitIndex) => ((val >> bitIndex) & 1) != 0;

    private static void SetFormatBit(int x, int y, bool dark, int size, bool[,] modules, bool[,]? isFunction)
    {
        if (x >= 0 && x < size && y >= 0 && y < size)
        {
            modules[y, x] = dark;
            if (isFunction is not null)
            {
                isFunction[y, x] = true;
            }
        }
    }

    private static void SetFunctionModule(int x, int y, bool dark, int size, bool[,] modules, bool[,] isFunction)
    {
        if (x >= 0 && x < size && y >= 0 && y < size)
        {
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }
    }
}
