using System.Text;

namespace InputGuard.Core.Productivity;

public sealed record QrDecodedResult(
    string Text,
    bool IsUrl,
    Uri? ParsedUri);

/// <summary>
/// Pure, zero-dependency ISO/IEC 18004 QR Code decoder (Versions 1..40, ECC L/M/Q/H)
/// optimized for desktop screen captures (normal &amp; inverted polarity, adaptive thresholding,
/// multi-QR detection, and GF(256) Reed-Solomon error correction).
/// </summary>
public static class QrCodeDecoder
{
    private const string AlphanumericCharset = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    private readonly record struct EcBlockSpec(
        byte EcCodewordsPerBlock,
        byte Group1Blocks,
        byte Group1Data,
        byte Group2Blocks,
        byte Group2Data)
    {
        public int TotalDataCodewords => (Group1Blocks * Group1Data) + (Group2Blocks * Group2Data);
    }

    private readonly record struct FinderCandidate(double X, double Y, double ModuleSize, int Hits);

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];
    private static readonly int[] FormatInfoLookup = BuildFormatInfoLookup();

    // Index: (version - 1) * 4 + eccIndex (0=L, 1=M, 2=Q, 3=H)
    private static readonly EcBlockSpec[] VersionEcTable =
    [
        // V1
        new(7, 1, 19, 0, 0), new(10, 1, 16, 0, 0), new(13, 1, 13, 0, 0), new(17, 1, 9, 0, 0),
        // V2
        new(10, 1, 34, 0, 0), new(16, 1, 28, 0, 0), new(22, 1, 22, 0, 0), new(28, 1, 16, 0, 0),
        // V3
        new(15, 1, 55, 0, 0), new(26, 1, 44, 0, 0), new(18, 2, 17, 0, 0), new(22, 2, 13, 0, 0),
        // V4
        new(20, 1, 80, 0, 0), new(18, 2, 32, 0, 0), new(26, 2, 24, 0, 0), new(16, 4, 9, 0, 0),
        // V5
        new(26, 1, 108, 0, 0), new(24, 2, 43, 0, 0), new(18, 2, 15, 2, 16), new(22, 2, 11, 2, 12),
        // V6
        new(18, 2, 68, 0, 0), new(16, 4, 27, 0, 0), new(24, 4, 19, 0, 0), new(28, 4, 15, 0, 0),
        // V7
        new(20, 2, 78, 0, 0), new(18, 4, 31, 0, 0), new(18, 2, 14, 4, 15), new(26, 4, 13, 1, 14),
        // V8
        new(24, 2, 97, 0, 0), new(22, 2, 38, 2, 39), new(22, 4, 18, 2, 19), new(26, 4, 14, 2, 15),
        // V9
        new(30, 2, 116, 0, 0), new(22, 3, 36, 2, 37), new(20, 4, 16, 4, 17), new(24, 4, 12, 4, 13),
        // V10
        new(18, 2, 68, 2, 69), new(26, 4, 43, 1, 44), new(24, 6, 19, 2, 20), new(28, 6, 15, 2, 16),
        // V11
        new(20, 4, 81, 0, 0), new(30, 1, 50, 4, 51), new(28, 4, 22, 4, 23), new(24, 3, 12, 8, 13),
        // V12
        new(24, 2, 92, 2, 93), new(22, 6, 36, 2, 37), new(26, 4, 20, 6, 21), new(28, 7, 14, 4, 15),
        // V13
        new(26, 4, 107, 0, 0), new(22, 8, 37, 1, 38), new(24, 8, 20, 4, 21), new(22, 12, 11, 4, 12),
        // V14
        new(30, 3, 115, 1, 116), new(24, 4, 40, 5, 41), new(20, 11, 16, 5, 17), new(24, 11, 12, 5, 13),
        // V15
        new(22, 5, 87, 1, 88), new(24, 5, 41, 5, 42), new(30, 5, 24, 7, 25), new(24, 11, 12, 7, 13),
        // V16
        new(24, 5, 98, 1, 99), new(28, 7, 45, 3, 46), new(24, 15, 19, 2, 20), new(30, 3, 15, 13, 16),
        // V17
        new(28, 1, 107, 5, 108), new(28, 10, 46, 1, 47), new(28, 1, 22, 15, 23), new(28, 2, 14, 17, 15),
        // V18
        new(30, 5, 120, 1, 121), new(26, 9, 43, 4, 44), new(28, 17, 22, 1, 23), new(28, 2, 14, 19, 15),
        // V19
        new(28, 3, 113, 4, 114), new(26, 3, 44, 11, 45), new(26, 17, 21, 4, 22), new(26, 9, 13, 16, 14),
        // V20
        new(28, 3, 107, 5, 108), new(26, 3, 41, 13, 42), new(30, 15, 24, 5, 25), new(28, 15, 15, 10, 16),
        // V21
        new(28, 4, 116, 4, 117), new(26, 17, 42, 0, 0), new(28, 17, 22, 6, 23), new(30, 19, 16, 6, 17),
        // V22
        new(28, 2, 111, 7, 112), new(28, 17, 46, 0, 0), new(30, 7, 24, 16, 25), new(24, 34, 13, 0, 0),
        // V23
        new(30, 4, 121, 5, 122), new(28, 4, 47, 14, 48), new(30, 11, 24, 14, 25), new(30, 16, 15, 14, 16),
        // V24
        new(30, 6, 117, 4, 118), new(28, 6, 45, 14, 46), new(30, 11, 24, 16, 25), new(30, 30, 16, 2, 17),
        // V25
        new(26, 8, 106, 4, 107), new(28, 8, 47, 13, 48), new(30, 7, 24, 22, 25), new(30, 22, 15, 13, 16),
        // V26
        new(28, 10, 114, 2, 115), new(28, 19, 46, 4, 47), new(28, 28, 22, 6, 23), new(30, 33, 16, 4, 17),
        // V27
        new(30, 8, 122, 4, 123), new(28, 22, 45, 3, 46), new(30, 8, 23, 26, 24), new(30, 12, 15, 28, 16),
        // V28
        new(30, 3, 117, 10, 118), new(28, 3, 45, 23, 46), new(30, 4, 24, 31, 25), new(30, 11, 15, 31, 16),
        // V29
        new(30, 7, 116, 7, 117), new(28, 21, 45, 7, 46), new(30, 1, 23, 37, 24), new(30, 19, 15, 26, 16),
        // V30
        new(30, 5, 115, 10, 116), new(28, 19, 47, 10, 48), new(30, 15, 24, 25, 25), new(30, 23, 15, 25, 16),
        // V31
        new(30, 13, 115, 3, 116), new(28, 2, 46, 29, 47), new(30, 42, 24, 1, 25), new(30, 23, 15, 28, 16),
        // V32
        new(30, 17, 115, 0, 0), new(28, 10, 46, 23, 47), new(30, 10, 24, 35, 25), new(30, 19, 15, 35, 16),
        // V33
        new(30, 17, 115, 1, 116), new(28, 14, 46, 21, 47), new(30, 29, 24, 19, 25), new(30, 11, 15, 46, 16),
        // V34
        new(30, 13, 115, 6, 116), new(28, 14, 46, 23, 47), new(30, 44, 24, 7, 25), new(30, 59, 16, 1, 17),
        // V35
        new(30, 12, 121, 7, 122), new(28, 12, 47, 26, 48), new(30, 39, 24, 14, 25), new(30, 22, 15, 41, 16),
        // V36
        new(30, 6, 121, 14, 122), new(28, 6, 47, 34, 48), new(30, 46, 24, 10, 25), new(30, 2, 15, 64, 16),
        // V37
        new(30, 17, 122, 4, 123), new(28, 29, 46, 14, 47), new(30, 49, 24, 10, 25), new(30, 24, 15, 46, 16),
        // V38
        new(30, 4, 122, 18, 123), new(28, 13, 46, 32, 47), new(30, 48, 24, 14, 25), new(30, 42, 15, 32, 16),
        // V39
        new(30, 20, 117, 4, 118), new(28, 40, 47, 7, 48), new(30, 43, 24, 22, 25), new(30, 10, 15, 67, 16),
        // V40
        new(30, 19, 118, 6, 119), new(28, 18, 47, 31, 48), new(30, 34, 24, 34, 25), new(30, 20, 15, 61, 16)
    ];

    static QrCodeDecoder()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfExp[i + 255] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
            {
                x ^= 0x11D;
            }
        }
        GfExp[510] = GfExp[0];
        GfExp[511] = GfExp[1];
    }

    public static bool TryParseNavigableUri(string? rawText, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        string trimmed = rawText.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)
            && (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains(' ')
            && Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out Uri? wwwParsed))
        {
            uri = wwwParsed;
            return true;
        }

        return false;
    }

    public static IReadOnlyList<QrDecodedResult> DecodeFromBgra32(byte[] bgra, int width, int height, int stride)
    {
        if (bgra is null || width < 21 || height < 21 || stride < width * 4)
        {
            return Array.Empty<QrDecodedResult>();
        }

        byte[] lum = ExtractLuminance(bgra, width, height, stride);
        var results = new List<QrDecodedResult>();
        var seenTexts = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: Local adaptive threshold (handles dark-mode / gradients / colored QR cards)
        bool[] adaptiveBits = BinarizeAdaptive(lum, width, height);
        TryDecodeBinaryImage(adaptiveBits, width, height, results, seenTexts);

        // Pass 2: Global Otsu threshold (very clean for crisp high-contrast screen captures)
        if (results.Count == 0)
        {
            bool[] otsuBits = BinarizeOtsu(lum);
            TryDecodeBinaryImage(otsuBits, width, height, results, seenTexts);
        }

        // Pass 3: Inverted polarity (white-on-dark QR codes)
        if (results.Count == 0)
        {
            for (int i = 0; i < adaptiveBits.Length; i++)
            {
                adaptiveBits[i] = !adaptiveBits[i];
            }
            TryDecodeBinaryImage(adaptiveBits, width, height, results, seenTexts);
        }

        return results;
    }

    public static bool TryDecodeMatrix(bool[,] modules, int size, out string decodedText)
    {
        decodedText = string.Empty;
        if (size < 21 || (size - 17) % 4 != 0)
        {
            return false;
        }

        int version = (size - 17) / 4;
        if (version is < 1 or > 40)
        {
            return false;
        }

        if (!TryReadFormatInfo(modules, size, out int eccIndex, out int mask))
        {
            return false;
        }

        if (version >= 7 && TryReadVersionInfo(modules, size, out int parsedVersion))
        {
            version = parsedVersion;
        }

        EcBlockSpec spec = VersionEcTable[((version - 1) * 4) + eccIndex];
        bool[,] unmasked = (bool[,])modules.Clone();
        bool[,] isFunction = BuildFunctionMask(version, size);
        ApplyMask(mask, size, unmasked, isFunction);

        byte[] rawCodewords = ExtractCodewords(unmasked, isFunction, size);
        int expectedTotal = spec.TotalDataCodewords + ((spec.Group1Blocks + spec.Group2Blocks) * spec.EcCodewordsPerBlock);
        if (rawCodewords.Length < expectedTotal)
        {
            return false;
        }

        if (!TryDeinterleaveAndCorrect(rawCodewords, spec, out byte[] dataCodewords))
        {
            return false;
        }

        return TryDecodeDataBitstream(dataCodewords, version, out decodedText);
    }

    private static void TryDecodeBinaryImage(
        bool[] darkBits,
        int width,
        int height,
        List<QrDecodedResult> results,
        HashSet<string> seenTexts)
    {
        List<FinderCandidate> finders = FindFinderPatterns(darkBits, width, height);
        if (finders.Count < 3)
        {
            return;
        }

        for (int i = 0; i < finders.Count; i++)
        {
            for (int j = i + 1; j < finders.Count; j++)
            {
                for (int k = j + 1; k < finders.Count; k++)
                {
                    if (!TryOrderTriplet(finders[i], finders[j], finders[k], out var tl, out var tr, out var bl))
                    {
                        continue;
                    }

                    double avgMod = (tl.ModuleSize + tr.ModuleSize + bl.ModuleSize) / 3.0;
                    double dTop = Dist(tr.X - tl.X, tr.Y - tl.Y);
                    double dLeft = Dist(bl.X - tl.X, bl.Y - tl.Y);
                    int estSize = (int)Math.Round(((dTop + dLeft) * 0.5 / avgMod) + 7.0);
                    int version = Math.Clamp((int)Math.Round((estSize - 17) / 4.0), 1, 40);

                    for (int vOffset = 0; vOffset <= 1; vOffset++)
                    {
                        int candidateV = version + vOffset;
                        if (candidateV is < 1 or > 40) continue;
                        if (TrySampleAndDecode(darkBits, width, height, tl, tr, bl, candidateV, out string text))
                        {
                            if (seenTexts.Add(text))
                            {
                                bool isUrl = TryParseNavigableUri(text, out Uri? uri);
                                results.Add(new QrDecodedResult(text, isUrl, uri));
                            }
                            break;
                        }

                        if (vOffset == 0 && version > 1)
                        {
                            candidateV = version - 1;
                            if (TrySampleAndDecode(darkBits, width, height, tl, tr, bl, candidateV, out text))
                            {
                                if (seenTexts.Add(text))
                                {
                                    bool isUrl = TryParseNavigableUri(text, out Uri? uri);
                                    results.Add(new QrDecodedResult(text, isUrl, uri));
                                }
                                break;
                            }
                        }
                    }
                }
            }
        }
    }

    private static bool TrySampleAndDecode(
        bool[] darkBits,
        int width,
        int height,
        FinderCandidate tl,
        FinderCandidate tr,
        FinderCandidate bl,
        int version,
        out string text)
    {
        text = string.Empty;
        int size = 17 + (4 * version);
        double span = size - 7.0;

        // Affine basis from finder centers: (3.5, 3.5), (size - 3.5, 3.5), (3.5, size - 3.5)
        double ax = (tr.X - tl.X) / span;
        double ay = (tr.Y - tl.Y) / span;
        double bx = (bl.X - tl.X) / span;
        double by = (bl.Y - tl.Y) / span;

        bool[,] grid = new bool[size, size];
        double modSize = (tl.ModuleSize + tr.ModuleSize + bl.ModuleSize) / 3.0;
        double sampleJitter = modSize >= 3.5 ? 0.22 : 0.0;

        for (int my = 0; my < size; my++)
        {
            double dy = my - 3.0;
            for (int mx = 0; mx < size; mx++)
            {
                double dx = mx - 3.0;
                double cx = tl.X + (dx * ax) + (dy * bx);
                double cy = tl.Y + (dx * ay) + (dy * by);

                if (sampleJitter <= 0.0)
                {
                    int px = (int)Math.Round(cx);
                    int py = (int)Math.Round(cy);
                    grid[my, mx] = px >= 0 && px < width && py >= 0 && py < height && darkBits[(py * width) + px];
                }
                else
                {
                    int votes = 0;
                    for (int sy = -1; sy <= 1; sy++)
                    {
                        for (int sx = -1; sx <= 1; sx++)
                        {
                            int px = (int)Math.Round(cx + (sx * sampleJitter * modSize));
                            int py = (int)Math.Round(cy + (sy * sampleJitter * modSize));
                            if (px >= 0 && px < width && py >= 0 && py < height && darkBits[(py * width) + px])
                            {
                                votes++;
                            }
                        }
                    }
                    grid[my, mx] = votes >= 5;
                }
            }
        }

        return TryDecodeMatrix(grid, size, out text);
    }

    private static bool TryOrderTriplet(
        FinderCandidate a,
        FinderCandidate b,
        FinderCandidate c,
        out FinderCandidate tl,
        out FinderCandidate tr,
        out FinderCandidate bl)
    {
        tl = tr = bl = default;
        double modMin = Math.Min(a.ModuleSize, Math.Min(b.ModuleSize, c.ModuleSize));
        double modMax = Math.Max(a.ModuleSize, Math.Max(b.ModuleSize, c.ModuleSize));
        if (modMax > modMin * 1.45)
        {
            return false;
        }

        double dab = Dist(a.X - b.X, a.Y - b.Y);
        double dac = Dist(a.X - c.X, a.Y - c.Y);
        double dbc = Dist(b.X - c.X, b.Y - c.Y);

        FinderCandidate p0, p1, p2;
        double d1, d2, dHyp;
        if (dbc >= dab && dbc >= dac)
        {
            p0 = a; p1 = b; p2 = c; d1 = dab; d2 = dac; dHyp = dbc;
        }
        else if (dac >= dab && dac >= dbc)
        {
            p0 = b; p1 = a; p2 = c; d1 = dab; d2 = dbc; dHyp = dac;
        }
        else
        {
            p0 = c; p1 = a; p2 = b; d1 = dac; d2 = dbc; dHyp = dab;
        }

        if (d1 < 10.0 || d2 < 10.0)
        {
            return false;
        }

        double ratio = Math.Max(d1, d2) / Math.Min(d1, d2);
        if (ratio > 1.25)
        {
            return false;
        }

        // Right-angle check: dHyp^2 ≈ d1^2 + d2^2
        double expectedHyp = Math.Sqrt((d1 * d1) + (d2 * d2));
        if (Math.Abs(dHyp - expectedHyp) / expectedHyp > 0.22)
        {
            return false;
        }

        // Cross product (p1 - p0) x (p2 - p0) > 0 => p1 is TopRight, p2 is BottomLeft in screen Y-down coords
        double cross = ((p1.X - p0.X) * (p2.Y - p0.Y)) - ((p1.Y - p0.Y) * (p2.X - p0.X));
        tl = p0;
        if (cross >= 0)
        {
            tr = p1;
            bl = p2;
        }
        else
        {
            tr = p2;
            bl = p1;
        }

        return true;
    }

    private static double Dist(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));

    private static List<FinderCandidate> FindFinderPatterns(bool[] darkBits, int width, int height)
    {
        var raw = new List<FinderCandidate>();
        int[] state = new int[5];

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * width;
            Array.Clear(state, 0, 5);
            int curState = 0;

            for (int x = 0; x < width; x++)
            {
                bool dark = darkBits[rowOffset + x];
                if (dark)
                {
                    if ((curState & 1) == 1)
                    {
                        curState++;
                    }
                    state[curState]++;
                }
                else
                {
                    if ((curState & 1) == 0)
                    {
                        if (curState == 4)
                        {
                            if (CheckRatio11311(state))
                            {
                                int totalW = state[0] + state[1] + state[2] + state[3] + state[4];
                                double cx = x - state[4] - state[3] - (state[2] * 0.5);
                                double modSize = totalW / 7.0;
                                if (VerifyVerticalAndDiagonal(darkBits, width, height, cx, y, totalW, modSize, out double cy))
                                {
                                    AddClusteredFinder(raw, cx, cy, modSize);
                                }
                            }

                            state[0] = state[2];
                            state[1] = state[3];
                            state[2] = state[4];
                            state[3] = 1;
                            state[4] = 0;
                            curState = 3;
                        }
                        else
                        {
                            state[++curState]++;
                        }
                    }
                    else
                    {
                        state[curState]++;
                    }
                }
            }

            if (curState == 4 && CheckRatio11311(state))
            {
                int totalW = state[0] + state[1] + state[2] + state[3] + state[4];
                double cx = width - state[4] - state[3] - (state[2] * 0.5);
                double modSize = totalW / 7.0;
                if (VerifyVerticalAndDiagonal(darkBits, width, height, cx, y, totalW, modSize, out double cy))
                {
                    AddClusteredFinder(raw, cx, cy, modSize);
                }
            }
        }

        return raw;
    }

    private static bool VerifyVerticalAndDiagonal(
        bool[] darkBits,
        int width,
        int height,
        double cx,
        int startY,
        int horzTotalW,
        double modSize,
        out double centerY)
    {
        centerY = startY;
        int ix = (int)Math.Round(cx);
        if (ix < 0 || ix >= width) return false;

        int maxCount = Math.Max(3, (int)Math.Ceiling(modSize * 5));
        int[] vState = new int[5];

        int y = startY;
        while (y >= 0 && darkBits[(y * width) + ix] && vState[2] <= maxCount) { vState[2]++; y--; }
        if (y < 0 || vState[2] > maxCount) return false;
        while (y >= 0 && !darkBits[(y * width) + ix] && vState[1] <= maxCount) { vState[1]++; y--; }
        if (y < 0 || vState[1] > maxCount) return false;
        while (y >= 0 && darkBits[(y * width) + ix] && vState[0] <= maxCount) { vState[0]++; y--; }
        if (vState[0] > maxCount) return false;

        y = startY + 1;
        while (y < height && darkBits[(y * width) + ix] && vState[2] <= maxCount) { vState[2]++; y++; }
        if (y >= height || vState[2] > maxCount) return false;
        while (y < height && !darkBits[(y * width) + ix] && vState[3] <= maxCount) { vState[3]++; y++; }
        if (y >= height || vState[3] > maxCount) return false;
        while (y < height && darkBits[(y * width) + ix] && vState[4] <= maxCount) { vState[4]++; y++; }
        if (vState[4] > maxCount) return false;

        if (!CheckRatio11311(vState)) return false;

        int totalH = vState[0] + vState[1] + vState[2] + vState[3] + vState[4];
        if (Math.Abs(totalH - horzTotalW) * 5 >= horzTotalW * 2)
        {
            return false;
        }

        centerY = y - vState[4] - vState[3] - (vState[2] * 0.5);
        int iy = (int)Math.Round(centerY);
        if (iy < 0 || iy >= height) return false;

        // Diagonal cross-check
        int[] dState = new int[5];
        int step = 0;
        while (ix - step >= 0 && iy - step >= 0 && darkBits[((iy - step) * width) + (ix - step)] && dState[2] <= maxCount) { dState[2]++; step++; }
        while (ix - step >= 0 && iy - step >= 0 && !darkBits[((iy - step) * width) + (ix - step)] && dState[1] <= maxCount) { dState[1]++; step++; }
        while (ix - step >= 0 && iy - step >= 0 && darkBits[((iy - step) * width) + (ix - step)] && dState[0] <= maxCount) { dState[0]++; step++; }

        step = 1;
        while (ix + step < width && iy + step < height && darkBits[((iy + step) * width) + (ix + step)] && dState[2] <= maxCount) { dState[2]++; step++; }
        while (ix + step < width && iy + step < height && !darkBits[((iy + step) * width) + (ix + step)] && dState[3] <= maxCount) { dState[3]++; step++; }
        while (ix + step < width && iy + step < height && darkBits[((iy + step) * width) + (ix + step)] && dState[4] <= maxCount) { dState[4]++; step++; }

        return CheckRatio11311(dState);
    }

    private static bool CheckRatio11311(int[] state)
    {
        int total = state[0] + state[1] + state[2] + state[3] + state[4];
        if (total < 7) return false;

        double mod = total / 7.0;
        double tol = mod * 0.55;
        return Math.Abs(mod - state[0]) <= tol
            && Math.Abs(mod - state[1]) <= tol
            && Math.Abs((3.0 * mod) - state[2]) <= (3.0 * tol)
            && Math.Abs(mod - state[3]) <= tol
            && Math.Abs(mod - state[4]) <= tol;
    }

    private static void AddClusteredFinder(List<FinderCandidate> list, double x, double y, double modSize)
    {
        for (int i = 0; i < list.Count; i++)
        {
            FinderCandidate existing = list[i];
            if (Math.Abs(existing.X - x) <= modSize * 2.5
                && Math.Abs(existing.Y - y) <= modSize * 2.5
                && Math.Abs(existing.ModuleSize - modSize) <= Math.Max(1.0, modSize * 0.4))
            {
                int n = existing.Hits + 1;
                list[i] = new FinderCandidate(
                    ((existing.X * existing.Hits) + x) / n,
                    ((existing.Y * existing.Hits) + y) / n,
                    ((existing.ModuleSize * existing.Hits) + modSize) / n,
                    n);
                return;
            }
        }

        list.Add(new FinderCandidate(x, y, modSize, 1));
    }

    private static byte[] ExtractLuminance(byte[] bgra, int width, int height, int stride)
    {
        byte[] lum = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int off = srcRow + (x * 4);
                byte b = bgra[off];
                byte g = bgra[off + 1];
                byte r = bgra[off + 2];
                lum[dstRow + x] = (byte)(((77 * r) + (150 * g) + (29 * b)) >> 8);
            }
        }
        return lum;
    }

    private static bool[] BinarizeAdaptive(byte[] lum, int width, int height)
    {
        const int block = 16;
        int gw = (width + block - 1) / block;
        int gh = (height + block - 1) / block;
        int[] blockMeans = new int[gw * gh];

        for (int by = 0; by < gh; by++)
        {
            int y0 = by * block;
            int y1 = Math.Min(height, y0 + block);
            for (int bx = 0; bx < gw; bx++)
            {
                int x0 = bx * block;
                int x1 = Math.Min(width, x0 + block);
                int sum = 0;
                int cnt = 0;
                int minV = 255;
                int maxV = 0;

                for (int y = y0; y < y1; y++)
                {
                    int row = y * width;
                    for (int x = x0; x < x1; x++)
                    {
                        int v = lum[row + x];
                        sum += v;
                        cnt++;
                        if (v < minV) minV = v;
                        if (v > maxV) maxV = v;
                    }
                }

                // If block is uniform (low dynamic range), push threshold down to avoid noise speckling
                int mean = sum / Math.Max(1, cnt);
                if (maxV - minV < 24)
                {
                    mean = (minV + maxV) / 2;
                    if (mean > 128) mean -= 28;
                }
                blockMeans[(by * gw) + bx] = mean;
            }
        }

        bool[] bits = new bool[lum.Length];
        for (int y = 0; y < height; y++)
        {
            int by = y / block;
            int by0 = Math.Max(0, by - 1);
            int by1 = Math.Min(gh - 1, by + 1);
            int row = y * width;

            for (int x = 0; x < width; x++)
            {
                int bx = x / block;
                int bx0 = Math.Max(0, bx - 1);
                int bx1 = Math.Min(gw - 1, bx + 1);

                int sum = 0;
                int cnt = 0;
                for (int yy = by0; yy <= by1; yy++)
                {
                    for (int xx = bx0; xx <= bx1; xx++)
                    {
                        sum += blockMeans[(yy * gw) + xx];
                        cnt++;
                    }
                }

                int thresh = (sum / cnt) - 4;
                bits[row + x] = lum[row + x] < thresh;
            }
        }

        return bits;
    }

    private static bool[] BinarizeOtsu(byte[] lum)
    {
        Span<int> hist = stackalloc int[256];
        for (int i = 0; i < lum.Length; i++)
        {
            hist[lum[i]]++;
        }

        long total = lum.Length;
        long sumAll = 0;
        for (int i = 0; i < 256; i++)
        {
            sumAll += (long)i * hist[i];
        }

        long sumB = 0;
        long wB = 0;
        double maxVar = -1.0;
        int threshold = 128;

        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            long wF = total - wB;
            if (wF == 0) break;

            sumB += (long)t * hist[t];
            double mB = (double)sumB / wB;
            double mF = (double)(sumAll - sumB) / wF;
            double varBetween = (double)wB * wF * (mB - mF) * (mB - mF);
            if (varBetween > maxVar)
            {
                maxVar = varBetween;
                threshold = t;
            }
        }

        bool[] bits = new bool[lum.Length];
        for (int i = 0; i < lum.Length; i++)
        {
            bits[i] = lum[i] <= threshold;
        }
        return bits;
    }

    private static bool TryReadFormatInfo(bool[,] modules, int size, out int eccIndex, out int mask)
    {
        eccIndex = 0;
        mask = 0;

        int fmt1 = 0;
        for (int i = 0; i <= 5; i++)
        {
            if (modules[i, 8]) fmt1 |= 1 << i;
        }
        if (modules[7, 8]) fmt1 |= 1 << 6;
        if (modules[8, 8]) fmt1 |= 1 << 7;
        if (modules[8, 7]) fmt1 |= 1 << 8;
        for (int i = 9; i < 15; i++)
        {
            if (modules[8, 14 - i]) fmt1 |= 1 << i;
        }

        int fmt2 = 0;
        for (int i = 0; i < 8; i++)
        {
            if (modules[8, size - 1 - i]) fmt2 |= 1 << i;
        }
        for (int i = 8; i < 15; i++)
        {
            if (modules[size - 15 + i, 8]) fmt2 |= 1 << i;
        }

        int bestIdx = -1;
        int bestDist = 4;

        for (int i = 0; i < FormatInfoLookup.Length; i++)
        {
            int target = FormatInfoLookup[i];
            int d1 = int.PopCount(fmt1 ^ target);
            int d2 = int.PopCount(fmt2 ^ target);
            int d = Math.Min(d1, d2);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
                if (d == 0) break;
            }
        }

        if (bestIdx < 0) return false;

        int eccBits = (bestIdx >> 3) & 0x3;
        eccIndex = eccBits switch
        {
            0b01 => 0, // L
            0b00 => 1, // M
            0b11 => 2, // Q
            _ => 3     // H (0b10)
        };
        mask = bestIdx & 0x7;
        return true;
    }

    private static bool TryReadVersionInfo(bool[,] modules, int size, out int version)
    {
        version = 0;
        int v1 = 0;
        int v2 = 0;
        for (int i = 0; i < 18; i++)
        {
            int a = size - 11 + (i % 3);
            int b = i / 3;
            if (modules[b, a]) v1 |= 1 << i;
            if (modules[a, b]) v2 |= 1 << i;
        }

        int bestV = 0;
        int bestDist = 4;
        for (int ver = 7; ver <= 40; ver++)
        {
            int rem = ver;
            for (int i = 0; i < 12; i++)
            {
                rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
            }
            int code = (ver << 12) | rem;
            int d = Math.Min(int.PopCount(v1 ^ code), int.PopCount(v2 ^ code));
            if (d < bestDist)
            {
                bestDist = d;
                bestV = ver;
                if (d == 0) break;
            }
        }

        if (bestV >= 7)
        {
            version = bestV;
            return true;
        }
        return false;
    }

    private static int[] BuildFormatInfoLookup()
    {
        int[] table = new int[32];
        for (int data = 0; data < 32; data++)
        {
            int rem = data;
            for (int i = 0; i < 10; i++)
            {
                rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
            }
            table[data] = ((data << 10) | rem) ^ 0x5412;
        }
        return table;
    }

    private static bool[,] BuildFunctionMask(int version, int size)
    {
        bool[,] f = new bool[size, size];

        // Timing
        for (int i = 0; i < size; i++)
        {
            f[6, i] = true;
            f[i, 6] = true;
        }

        // Finders + separators
        MarkRect(f, 0, 0, 9, 9, size);
        MarkRect(f, size - 8, 0, 8, 9, size);
        MarkRect(f, 0, size - 8, 9, 8, size);

        // Alignment patterns
        int[] align = GetAlignmentCenters(version);
        for (int i = 0; i < align.Length; i++)
        {
            for (int j = 0; j < align.Length; j++)
            {
                if ((i == 0 && j == 0)
                    || (i == 0 && j == align.Length - 1)
                    || (i == align.Length - 1 && j == 0))
                {
                    continue;
                }
                MarkRect(f, align[i] - 2, align[j] - 2, 5, 5, size);
            }
        }

        // Version info
        if (version >= 7)
        {
            MarkRect(f, size - 11, 0, 3, 6, size);
            MarkRect(f, 0, size - 11, 6, 3, size);
        }

        return f;
    }

    private static void MarkRect(bool[,] f, int x, int y, int w, int h, int size)
    {
        for (int yy = Math.Max(0, y); yy < Math.Min(size, y + h); yy++)
        {
            for (int xx = Math.Max(0, x); xx < Math.Min(size, x + w); xx++)
            {
                f[yy, xx] = true;
            }
        }
    }

    private static int[] GetAlignmentCenters(int version)
    {
        if (version <= 1) return Array.Empty<int>();
        int numAlign = (version / 7) + 2;
        int step = version == 32
            ? 26
            : (((version * 4) + (numAlign * 2) + 1) / ((numAlign * 2) - 2)) * 2;
        int[] result = new int[numAlign];
        result[0] = 6;
        for (int i = numAlign - 1, pos = (version * 4) + 10; i >= 1; i--, pos -= step)
        {
            result[i] = pos;
        }
        return result;
    }

    private static void ApplyMask(int mask, int size, bool[,] modules, bool[,] isFunction)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunction[y, x]) continue;
                bool invert = mask switch
                {
                    0 => ((x + y) & 1) == 0,
                    1 => (y & 1) == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (((y / 2) + (x / 3)) & 1) == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => ((((x * y) % 2) + ((x * y) % 3)) & 1) == 0,
                    7 => ((((x + y) % 2) + ((x * y) % 3)) & 1) == 0,
                    _ => false
                };
                if (invert) modules[y, x] = !modules[y, x];
            }
        }
    }

    private static byte[] ExtractCodewords(bool[,] modules, bool[,] isFunction, int size)
    {
        var bytes = new List<byte>();
        int curByte = 0;
        int bitCount = 0;
        int dir = -1;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int y = dir < 0 ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (!isFunction[y, x])
                    {
                        curByte = (curByte << 1) | (modules[y, x] ? 1 : 0);
                        bitCount++;
                        if (bitCount == 8)
                        {
                            bytes.Add((byte)curByte);
                            curByte = 0;
                            bitCount = 0;
                        }
                    }
                }
            }
            dir = -dir;
        }

        return bytes.ToArray();
    }

    private static bool TryDeinterleaveAndCorrect(byte[] raw, EcBlockSpec spec, out byte[] dataOut)
    {
        int totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        int ecLen = spec.EcCodewordsPerBlock;
        var blocks = new byte[totalBlocks][];
        var dataLens = new int[totalBlocks];

        for (int b = 0; b < totalBlocks; b++)
        {
            int dLen = b < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
            dataLens[b] = dLen;
            blocks[b] = new byte[dLen + ecLen];
        }

        int maxData = Math.Max(spec.Group1Data, spec.Group2Data);
        int rawIdx = 0;
        for (int col = 0; col < maxData; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                if (col < dataLens[b])
                {
                    blocks[b][col] = raw[rawIdx++];
                }
            }
        }

        for (int col = 0; col < ecLen; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                blocks[b][dataLens[b] + col] = raw[rawIdx++];
            }
        }

        dataOut = new byte[spec.TotalDataCodewords];
        int outPos = 0;
        for (int b = 0; b < totalBlocks; b++)
        {
            if (!TryCorrectReedSolomonBlock(blocks[b], ecLen))
            {
                return false;
            }

            Array.Copy(blocks[b], 0, dataOut, outPos, dataLens[b]);
            outPos += dataLens[b];
        }

        return true;
    }

    internal static bool TryCorrectReedSolomonBlock(byte[] block, int ecLen)
    {
        int n = block.Length;
        byte[] syndromes = new byte[ecLen];
        bool hasError = false;

        for (int i = 0; i < ecLen; i++)
        {
            byte s = 0;
            byte alphaI = GfExp[i];
            for (int j = 0; j < n; j++)
            {
                s = (byte)(GfMul(s, alphaI) ^ block[j]);
            }
            syndromes[i] = s;
            if (s != 0) hasError = true;
        }

        if (!hasError)
        {
            return true;
        }

        // Berlekamp-Massey for error locator polynomial sigma(x)
        byte[] c = new byte[ecLen + 1];
        byte[] b = new byte[ecLen + 1];
        c[0] = 1;
        b[0] = 1;
        int l = 0;
        int m = 1;
        byte bVal = 1;

        for (int r = 0; r < ecLen; r++)
        {
            byte delta = syndromes[r];
            for (int i = 1; i <= l; i++)
            {
                delta ^= GfMul(c[i], syndromes[r - i]);
            }

            if (delta == 0)
            {
                m++;
            }
            else
            {
                byte[] t = (byte[])c.Clone();
                byte coef = GfMul(delta, GfInv(bVal));
                for (int i = 0; i + m <= ecLen; i++)
                {
                    if (b[i] != 0)
                    {
                        c[i + m] ^= GfMul(coef, b[i]);
                    }
                }

                if (2 * l <= r)
                {
                    l = r + 1 - l;
                    b = t;
                    bVal = delta;
                    m = 1;
                }
                else
                {
                    m++;
                }
            }
        }

        if (l > ecLen / 2)
        {
            return false;
        }

        // Chien search for error positions
        var errPositions = new List<int>(l);
        var errXInv = new List<byte>(l);
        for (int pos = 0; pos < n; pos++)
        {
            int power = n - 1 - pos;
            byte xInv = GfExp[(255 - (power % 255)) % 255];
            byte eval = 0;
            byte xPow = 1;
            for (int i = 0; i <= l; i++)
            {
                eval ^= GfMul(c[i], xPow);
                xPow = GfMul(xPow, xInv);
            }

            if (eval == 0)
            {
                errPositions.Add(pos);
                errXInv.Add(xInv);
            }
        }

        if (errPositions.Count != l)
        {
            return false;
        }

        // Omega(x) = S(x) * sigma(x) mod x^ecLen
        byte[] omega = new byte[ecLen];
        for (int i = 0; i < ecLen; i++)
        {
            byte sum = 0;
            for (int j = 0; j <= Math.Min(i, l); j++)
            {
                sum ^= GfMul(syndromes[i - j], c[j]);
            }
            omega[i] = sum;
        }

        // Forney algorithm (fcr = 0)
        for (int idx = 0; idx < errPositions.Count; idx++)
        {
            byte xInv = errXInv[idx];
            byte num = 0;
            byte xPow = 1;
            for (int i = 0; i < ecLen; i++)
            {
                num ^= GfMul(omega[i], xPow);
                xPow = GfMul(xPow, xInv);
            }

            byte den = 0;
            byte xInvSq = GfMul(xInv, xInv);
            byte oddPow = 1;
            for (int i = 1; i <= l; i += 2)
            {
                den ^= GfMul(c[i], oddPow);
                oddPow = GfMul(oddPow, xInvSq);
            }

            if (den == 0) return false;
            byte errMag = GfMul(num, GfInv(den));
            block[errPositions[idx]] ^= errMag;
        }

        // Re-verify syndromes == 0
        for (int i = 0; i < ecLen; i++)
        {
            byte s = 0;
            byte alphaI = GfExp[i];
            for (int j = 0; j < n; j++)
            {
                s = (byte)(GfMul(s, alphaI) ^ block[j]);
            }
            if (s != 0) return false;
        }

        return true;
    }

    private static byte GfMul(byte a, byte b) =>
        (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static byte GfInv(byte a) => GfExp[255 - GfLog[a]];

    private static bool TryDecodeDataBitstream(byte[] data, int version, out string text)
    {
        text = string.Empty;
        var reader = new BitReader(data);
        var sb = new StringBuilder();
        bool hasAnySegment = false;

        while (reader.AvailableBits >= 4)
        {
            int mode = reader.ReadBits(4);
            if (mode == 0)
            {
                break; // Terminator
            }

            if (mode == 0b0111) // ECI
            {
                if (reader.AvailableBits < 8) return false;
                int first = reader.ReadBits(8);
                if ((first & 0x80) != 0)
                {
                    if ((first & 0xC0) == 0x80)
                    {
                        if (reader.AvailableBits < 8) return false;
                        _ = reader.ReadBits(8);
                    }
                    else
                    {
                        if (reader.AvailableBits < 16) return false;
                        _ = reader.ReadBits(16);
                    }
                }
                continue;
            }

            int countBits = GetCharCountBits(mode, version);
            if (countBits == 0 || reader.AvailableBits < countBits)
            {
                return false;
            }

            int count = reader.ReadBits(countBits);
            hasAnySegment = true;

            switch (mode)
            {
                case 0b0001: // Numeric
                {
                    while (count >= 3)
                    {
                        if (reader.AvailableBits < 10) return false;
                        int v = reader.ReadBits(10);
                        if (v >= 1000) return false;
                        sb.Append(v.ToString("D3"));
                        count -= 3;
                    }
                    if (count == 2)
                    {
                        if (reader.AvailableBits < 7) return false;
                        int v = reader.ReadBits(7);
                        if (v >= 100) return false;
                        sb.Append(v.ToString("D2"));
                    }
                    else if (count == 1)
                    {
                        if (reader.AvailableBits < 4) return false;
                        int v = reader.ReadBits(4);
                        if (v >= 10) return false;
                        sb.Append((char)('0' + v));
                    }
                    break;
                }
                case 0b0010: // Alphanumeric
                {
                    while (count >= 2)
                    {
                        if (reader.AvailableBits < 11) return false;
                        int v = reader.ReadBits(11);
                        int c1 = v / 45;
                        int c2 = v % 45;
                        if (c1 >= AlphanumericCharset.Length) return false;
                        sb.Append(AlphanumericCharset[c1]);
                        sb.Append(AlphanumericCharset[c2]);
                        count -= 2;
                    }
                    if (count == 1)
                    {
                        if (reader.AvailableBits < 6) return false;
                        int v = reader.ReadBits(6);
                        if (v >= AlphanumericCharset.Length) return false;
                        sb.Append(AlphanumericCharset[v]);
                    }
                    break;
                }
                case 0b0100: // Byte (UTF-8)
                {
                    if (reader.AvailableBits < count * 8) return false;
                    byte[] bytes = new byte[count];
                    for (int i = 0; i < count; i++)
                    {
                        bytes[i] = (byte)reader.ReadBits(8);
                    }
                    sb.Append(Encoding.UTF8.GetString(bytes));
                    break;
                }
                default:
                    return false;
            }
        }

        if (!hasAnySegment)
        {
            return false;
        }

        text = sb.ToString();
        return text.Length > 0;
    }

    private static int GetCharCountBits(int mode, int version)
    {
        int tier = version <= 9 ? 0 : (version <= 26 ? 1 : 2);
        return mode switch
        {
            0b0001 => tier switch { 0 => 10, 1 => 12, _ => 14 },
            0b0010 => tier switch { 0 => 9, 1 => 11, _ => 13 },
            0b0100 => tier == 0 ? 8 : 16,
            _ => 0
        };
    }

    private struct BitReader(byte[] data)
    {
        private readonly byte[] _data = data;
        private int _byteOffset;
        private int _bitOffset;

        public readonly int AvailableBits => ((_data.Length - _byteOffset) * 8) - _bitOffset;

        public int ReadBits(int numBits)
        {
            int result = 0;
            while (numBits > 0)
            {
                int availInByte = 8 - _bitOffset;
                int take = Math.Min(numBits, availInByte);
                int shift = availInByte - take;
                int mask = ((1 << take) - 1) << shift;
                result = (result << take) | ((_data[_byteOffset] & mask) >> shift);
                numBits -= take;
                _bitOffset += take;
                if (_bitOffset == 8)
                {
                    _bitOffset = 0;
                    _byteOffset++;
                }
            }
            return result;
        }
    }
}
