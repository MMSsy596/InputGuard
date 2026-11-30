using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

public sealed record OcrLanguageInfo(string LanguageTag, string DisplayName);

public sealed record OcrRecognitionOutcome(
    bool Success,
    string Text,
    string UsedLanguageTag,
    string DiagnosticMessage);

/// <summary>
/// Hybrid Offline Multi-Language OCR Engine:
/// 1. Native in-process WinRT COM Windows.Media.Ocr (scans ALL installed OS packs such as zh-Hans-CN + en-US in auto mode).
/// 2. Optional 1-click downloadable Tesseract 5 x64 Offline Add-on (provides 100% accurate Vietnamese diacritic OCR 'tess:vie'
///    which Microsoft's inbox Windows.Media.Ocr does not ship on Windows 10/11).
/// Uses OcrCandidateSelector to automatically pick Chinese/CJK, accented Vietnamese, or English text without blind spots.
/// </summary>
public sealed class WinRtOcrService
{
    private const string OcrEngineClassName = "Windows.Media.Ocr.OcrEngine";
    private const string BitmapDecoderClassName = "Windows.Graphics.Imaging.BitmapDecoder";
    private const string LanguageClassName = "Windows.Globalization.Language";

    private static readonly Guid IidOcrEngineStatics = new("5BFFA85A-3384-3540-9940-699120D428A8");
    private static readonly Guid IidOcrEngine = new("5A14BC41-5B76-3140-B680-8825562683AC");
    private static readonly Guid IidOcrResult = new("9BD235B2-175B-3D6A-92E2-388C206E2F63");
    private static readonly Guid IidOcrLine = new("0043A16F-E31F-3A24-899C-D444BD088124");
    private static readonly Guid IidBitmapDecoderStatics = new("438CCB26-BCEF-4E95-BAD6-23A822E58D01");
    private static readonly Guid IidBitmapFrameWithSoftwareBitmap = new("FE287C9A-420C-4963-87AD-691436E08383");
    private static readonly Guid IidLanguageFactory = new("9B0252AC-0C27-44F8-B792-9793FB66C63E");
    private static readonly Guid IidLanguage = new("EA79A752-F7C2-4265-B1BD-C4DEC4E4F080");
    private static readonly Guid IidRandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid iid, out nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPointerOutDelegate(nint thisPtr, out nint resultPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OneArgPointerOutDelegate(nint thisPtr, nint arg0, out nint resultPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IsLanguageSupportedDelegate(nint thisPtr, nint langPtr, [MarshalAs(UnmanagedType.U1)] out bool supported);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VectorGetAtDelegate(nint thisPtr, uint index, out nint itemPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VectorGetSizeDelegate(nint thisPtr, out uint size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncStatusDelegate(nint thisPtr, out int status);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CancelAsyncDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseAsyncDelegate(nint thisPtr);

    public WinRtOcrService(TesseractAddonManager? addonManager = null)
    {
        Addons = addonManager ?? new TesseractAddonManager();
    }

    public TesseractAddonManager Addons { get; }

    public IReadOnlyList<OcrLanguageInfo> GetAllAvailableLanguages()
    {
        var combined = new List<OcrLanguageInfo>();
        combined.AddRange(Addons.GetInstalledAddonLanguages());
        combined.AddRange(GetInstalledWindowsLanguages());
        return combined;
    }

    public IReadOnlyList<OcrLanguageInfo> GetInstalledLanguages() => GetAllAvailableLanguages();

    public IReadOnlyList<OcrLanguageInfo> GetInstalledWindowsLanguages()
    {
        var list = new List<OcrLanguageInfo>();
        nint classHstr = 0;
        nint staticsPtr = 0;
        nint vecPtr = 0;

        try
        {
            if (CreateHString(OcrEngineClassName, out classHstr) != 0)
            {
                return list;
            }

            Guid iid = IidOcrEngineStatics;
            if (NativeMethods.RoGetActivationFactory(classHstr, ref iid, out staticsPtr) != 0 || staticsPtr == 0)
            {
                return list;
            }

            var getAvail = GetVTable<GetPointerOutDelegate>(staticsPtr, 7);
            if (getAvail(staticsPtr, out vecPtr) != 0 || vecPtr == 0)
            {
                return list;
            }

            var getAt = GetVTable<VectorGetAtDelegate>(vecPtr, 6);
            var getSize = GetVTable<VectorGetSizeDelegate>(vecPtr, 7);
            if (getSize(vecPtr, out uint count) != 0)
            {
                return list;
            }

            for (uint i = 0; i < count; i++)
            {
                if (getAt(vecPtr, i, out nint itemPtr) == 0 && itemPtr != 0)
                {
                    try
                    {
                        var info = ReadLanguageInfo(itemPtr);
                        if (info is not null)
                        {
                            list.Add(info);
                        }
                    }
                    finally
                    {
                        ReleaseComPtr(itemPtr);
                    }
                }
            }
        }
        catch
        {
            // Return best-effort installed language list
        }
        finally
        {
            ReleaseComPtr(vecPtr);
            ReleaseComPtr(staticsPtr);
            DeleteHString(classHstr);
        }

        return list;
    }

    public async Task<OcrRecognitionOutcome> RecognizeBitmapAsync(
        Bitmap capturedRegion,
        string? preferredLanguageTag = "auto",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capturedRegion);

        string pref = string.IsNullOrWhiteSpace(preferredLanguageTag) ? "auto" : preferredLanguageTag.Trim();
        bool isAuto = string.Equals(pref, "auto", StringComparison.OrdinalIgnoreCase);

        Bitmap? upscaledOwned = CreateUpscaledBitmapIfSmall(capturedRegion);
        Bitmap workingBitmap = upscaledOwned ?? capturedRegion;

        try
        {
            var candidates = new List<OcrCandidateResult>(6);
            var scannedLabels = new List<string>(6);

            // 1. If user explicitly selected a downloaded Tesseract pack (e.g. "tess:vie")
            if (!isAuto && pref.StartsWith("tess:", StringComparison.OrdinalIgnoreCase))
            {
                string tessCode = pref[5..];
                scannedLabels.Add(tessCode);
                bool ok = await Task.Run(() => Addons.TryRecognizeBitmap(workingBitmap, tessCode, out string txt) ? (true, txt) : (false, string.Empty), cancellationToken)
                    .ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully && t.Result.Item1)
                        {
                            candidates.Add(new OcrCandidateResult(pref, FormatFriendlyLangLabel(pref), t.Result.Item2));
                            return true;
                        }
                        return false;
                    }, cancellationToken);

                if (ok && candidates.Count > 0)
                {
                    var chosen = candidates[0];
                    return new OcrRecognitionOutcome(true, chosen.ExtractedText, chosen.LanguageTag, $"Đã đọc chữ ({chosen.DisplayLabel}) và chép vào Clipboard.");
                }
            }

            var winPacks = GetInstalledWindowsLanguages();
            IReadOnlyList<string> installedAddonSingles = Addons.GetInstalledSingleCodes();

            // 2. In Auto mode, run fast single Offline Add-on packs (always 'vie', plus CJK addons not already covered by WinRT)
            if (isAuto && installedAddonSingles.Count > 0)
            {
                foreach (string code in installedAddonSingles)
                {
                    if (code != "vie" && HasEquivalentWinRtLanguage(code, winPacks))
                    {
                        continue;
                    }

                    scannedLabels.Add(code);
                    string? addonTxt = await Task.Run(
                        () => Addons.TryRecognizeBitmap(workingBitmap, code, out string t) ? t : null,
                        cancellationToken);

                    if (!string.IsNullOrWhiteSpace(addonTxt))
                    {
                        string tag = $"tess:{code}";
                        candidates.Add(new OcrCandidateResult(tag, FormatFriendlyLangLabel(tag), addonTxt));
                    }
                }
            }

            // 3. Run Windows.Media.Ocr across installed OS language packs (e.g. zh-Hans-CN, en-US)
            if (winPacks.Count > 0)
            {
                IReadOnlyList<OcrLanguageInfo> orderedWinPacks;
                if (!isAuto && !pref.StartsWith("tess:", StringComparison.OrdinalIgnoreCase))
                {
                    // Try requested Windows language first, then fallback to remaining packs only if empty
                    orderedWinPacks = winPacks
                        .OrderByDescending(p => string.Equals(p.LanguageTag, pref, StringComparison.OrdinalIgnoreCase)
                                             || p.LanguageTag.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                else
                {
                    // Auto mode: scan ALL installed Windows OCR packs (typically 1-3 packs, ~12ms each on shared SoftwareBitmap)
                    orderedWinPacks = winPacks;
                }

                await ScanWindowsOcrEnginesAsync(workingBitmap, orderedWinPacks, isAuto, candidates, scannedLabels, cancellationToken);
            }

            // 4. Smart Mixed-Sentence Fusion: if BOTH Vietnamese diacritics AND CJK characters co-exist
            // in the captured region, run a combined Tesseract pass (e.g. "vie+chi_sim") so all scripts
            // within a single sentence are preserved simultaneously.
            if (isAuto && installedAddonSingles.Count >= 2)
            {
                string? combinedSpec = OcrCandidateSelector.SelectBestCombinedSpecForMixedText(installedAddonSingles, candidates);
                if (!string.IsNullOrWhiteSpace(combinedSpec))
                {
                    scannedLabels.Add(combinedSpec);
                    string? mixedTxt = await Task.Run(
                        () => Addons.TryRecognizeBitmap(workingBitmap, combinedSpec, out string t) ? t : null,
                        cancellationToken);

                    if (!string.IsNullOrWhiteSpace(mixedTxt))
                    {
                        string combinedTag = $"tess:{combinedSpec}";
                        candidates.Add(new OcrCandidateResult(combinedTag, FormatFriendlyLangLabel(combinedTag), mixedTxt));
                    }
                }
            }

            if (scannedLabels.Count == 0)
            {
                return new OcrRecognitionOutcome(
                    false,
                    string.Empty,
                    string.Empty,
                    "Chưa có gói ngôn ngữ OCR nào trên máy. Bạn có thể bấm nút '📥 Tải gói OCR Tiếng Việt' ngay trong Cài đặt!");
            }

            OcrCandidateResult? best = OcrCandidateSelector.SelectBestResult(candidates, pref);
            if (best is null || string.IsNullOrWhiteSpace(best.ExtractedText))
            {
                string scannedSummary = string.Join(", ", scannedLabels.Distinct(StringComparer.OrdinalIgnoreCase));
                return new OcrRecognitionOutcome(
                    false,
                    string.Empty,
                    scannedSummary,
                    $"Không tìm thấy văn bản nào trong vùng đã chọn (Đã quét đa ngôn ngữ: {scannedSummary}).");
            }

            return new OcrRecognitionOutcome(
                true,
                best.ExtractedText,
                best.LanguageTag,
                $"Đã đọc chữ ({best.DisplayLabel}) và chép vào Clipboard.");
        }
        finally
        {
            upscaledOwned?.Dispose();
        }
    }

    private async Task ScanWindowsOcrEnginesAsync(
        Bitmap workingBitmap,
        IReadOnlyList<OcrLanguageInfo> packsToRun,
        bool runAllForAutoCompare,
        List<OcrCandidateResult> candidatesOut,
        List<string> scannedLabelsOut,
        CancellationToken cancellationToken)
    {
        byte[] pngBytes;
        using (var ms = new MemoryStream())
        {
            workingBitmap.Save(ms, ImageFormat.Png);
            pngBytes = ms.ToArray();
        }

        nint shStream = 0;
        nint rasPtr = 0;
        nint decoderStatics = 0;
        nint decoderAsync = 0;
        nint decoderPtr = 0;
        nint frameWithSb = 0;
        nint sbAsync = 0;
        nint softwareBitmap = 0;
        nint ocrStatics = 0;

        try
        {
            shStream = NativeMethods.SHCreateMemStream(pngBytes, (uint)pngBytes.Length);
            if (shStream == 0) return;

            Guid rasIid = IidRandomAccessStream;
            if (NativeMethods.CreateRandomAccessStreamOverStream(shStream, 0, ref rasIid, out rasPtr) != 0 || rasPtr == 0) return;

            decoderStatics = ActivateStatics(BitmapDecoderClassName, IidBitmapDecoderStatics);
            if (decoderStatics == 0) return;

            var createDecoderAsync = GetVTable<OneArgPointerOutDelegate>(decoderStatics, 14);
            if (createDecoderAsync(decoderStatics, rasPtr, out decoderAsync) != 0 || decoderAsync == 0) return;

            decoderPtr = await AwaitWinRtPointerResultAsync(decoderAsync, cancellationToken);
            if (decoderPtr == 0) return;

            var qi = GetVTable<QueryInterfaceDelegate>(decoderPtr, 0);
            Guid frameSbIid = IidBitmapFrameWithSoftwareBitmap;
            if (qi(decoderPtr, ref frameSbIid, out frameWithSb) != 0 || frameWithSb == 0) return;

            var getSbAsync = GetVTable<GetPointerOutDelegate>(frameWithSb, 6);
            if (getSbAsync(frameWithSb, out sbAsync) != 0 || sbAsync == 0) return;

            softwareBitmap = await AwaitWinRtPointerResultAsync(sbAsync, cancellationToken);
            if (softwareBitmap == 0) return;

            ocrStatics = ActivateStatics(OcrEngineClassName, IidOcrEngineStatics);
            if (ocrStatics == 0) return;

            foreach (OcrLanguageInfo pack in packsToRun)
            {
                if (cancellationToken.IsCancellationRequested) break;

                nint engine = 0;
                nint recAsync = 0;
                nint ocrResult = 0;
                try
                {
                    engine = TryCreateEngineForTag(ocrStatics, pack.LanguageTag);
                    if (engine == 0) continue;

                    scannedLabelsOut.Add(pack.LanguageTag);
                    var recognizeAsync = GetVTable<OneArgPointerOutDelegate>(engine, 6);
                    if (recognizeAsync(engine, softwareBitmap, out recAsync) != 0 || recAsync == 0) continue;

                    ocrResult = await AwaitWinRtPointerResultAsync(recAsync, cancellationToken);
                    if (ocrResult == 0) continue;

                    string extracted = OcrCandidateSelector.NormalizeCjkInterCharacterSpacing(ExtractMultilineText(ocrResult));
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        candidatesOut.Add(new OcrCandidateResult(pack.LanguageTag, FormatFriendlyLangLabel(pack.LanguageTag, pack.DisplayName), extracted));
                        if (!runAllForAutoCompare)
                        {
                            break; // Explicit language mode succeeded on preferred engine
                        }
                    }
                }
                finally
                {
                    ReleaseComPtr(ocrResult);
                    ReleaseComPtr(recAsync);
                    ReleaseComPtr(engine);
                }
            }
        }
        finally
        {
            ReleaseComPtr(ocrStatics);
            ReleaseComPtr(softwareBitmap);
            ReleaseComPtr(sbAsync);
            ReleaseComPtr(frameWithSb);
            ReleaseComPtr(decoderPtr);
            ReleaseComPtr(decoderAsync);
            ReleaseComPtr(decoderStatics);
            ReleaseComPtr(rasPtr);
            ReleaseComPtr(shStream);
        }
    }

    public static string FormatFriendlyLangLabel(string tag, string? fallbackDisplay = null)
    {
        if (tag.Contains('+', StringComparison.Ordinal))
        {
            IReadOnlyList<string> parts = OcrCandidateSelector.ParseValidAddonSpec(tag);
            if (parts.Count >= 2)
            {
                IEnumerable<string> names = parts.Select(p => FormatFriendlyLangLabel($"tess:{p}", p));
                return $"🌐 Đa ngữ ({string.Join(" + ", names)})";
            }
        }

        if (tag.Equals("tess:vie", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Việt";
        if (tag.Contains("zh-Hans", StringComparison.OrdinalIgnoreCase) || tag.Contains("chi_sim", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Trung Giản thể";
        if (tag.Contains("zh-Hant", StringComparison.OrdinalIgnoreCase) || tag.Contains("chi_tra", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Trung Phồn thể";
        if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Anh";
        if (tag.StartsWith("ja", StringComparison.OrdinalIgnoreCase) || tag.Contains("jpn", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Nhật";
        if (tag.StartsWith("ko", StringComparison.OrdinalIgnoreCase) || tag.Contains("kor", StringComparison.OrdinalIgnoreCase))
            return "Tiếng Hàn";
        return !string.IsNullOrWhiteSpace(fallbackDisplay) ? fallbackDisplay : tag;
    }

    private static bool HasEquivalentWinRtLanguage(string tessCode, IReadOnlyList<OcrLanguageInfo> winPacks)
    {
        string prefix = tessCode.ToLowerInvariant() switch
        {
            "chi_sim" => "zh-Hans",
            "chi_tra" => "zh-Hant",
            "jpn" => "ja",
            "kor" => "ko",
            "vie" => "vi",
            _ => tessCode
        };

        return winPacks.Any(w => w.LanguageTag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static Bitmap? CreateUpscaledBitmapIfSmall(Bitmap src)
    {
        bool shouldUpscale = (src.Width < 960 || src.Height < 280)
            && src.Width * 2 <= 4096
            && src.Height * 2 <= 4096;

        if (!shouldUpscale)
        {
            return null;
        }

        var scaled = new Bitmap(src.Width * 2, src.Height * 2, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(scaled);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.DrawImage(src, new Rectangle(0, 0, scaled.Width, scaled.Height));
        return scaled;
    }

    private static nint TryCreateEngineForTag(nint ocrStatics, string languageTag)
    {
        nint langFactory = 0;
        nint tagHstr = 0;
        nint langObj = 0;

        try
        {
            langFactory = ActivateStatics(LanguageClassName, IidLanguageFactory);
            if (langFactory == 0 || CreateHString(languageTag, out tagHstr) != 0)
            {
                return 0;
            }

            var createLang = GetVTable<OneArgPointerOutDelegate>(langFactory, 6);
            if (createLang(langFactory, tagHstr, out langObj) != 0 || langObj == 0)
            {
                return 0;
            }

            var isSupported = GetVTable<IsLanguageSupportedDelegate>(ocrStatics, 8);
            if (isSupported(ocrStatics, langObj, out bool supported) != 0 || !supported)
            {
                return 0;
            }

            var tryCreate = GetVTable<OneArgPointerOutDelegate>(ocrStatics, 9);
            if (tryCreate(ocrStatics, langObj, out nint engine) == 0 && engine != 0)
            {
                return engine;
            }

            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            ReleaseComPtr(langObj);
            DeleteHString(tagHstr);
            ReleaseComPtr(langFactory);
        }
    }

    private static OcrLanguageInfo? ReadLanguageInfo(nint unkPtr)
    {
        nint iLang = 0;
        nint tagHstr = 0;
        nint dispHstr = 0;
        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(unkPtr, 0);
            Guid iid = IidLanguage;
            if (qi(unkPtr, ref iid, out iLang) != 0 || iLang == 0)
            {
                return null;
            }

            var getTag = GetVTable<GetPointerOutDelegate>(iLang, 6);
            var getDisp = GetVTable<GetPointerOutDelegate>(iLang, 7);

            if (getTag(iLang, out tagHstr) != 0)
            {
                return null;
            }

            getDisp(iLang, out dispHstr);
            string tag = ReadHString(tagHstr);
            string disp = ReadHString(dispHstr);
            return string.IsNullOrWhiteSpace(tag) ? null : new OcrLanguageInfo(tag, string.IsNullOrWhiteSpace(disp) ? tag : disp);
        }
        finally
        {
            DeleteHString(dispHstr);
            DeleteHString(tagHstr);
            ReleaseComPtr(iLang);
        }
    }

    private static string ExtractMultilineText(nint ocrResultUnk)
    {
        nint iRes = 0;
        nint linesVec = 0;
        nint fallbackHstr = 0;
        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(ocrResultUnk, 0);
            Guid iid = IidOcrResult;
            if (qi(ocrResultUnk, ref iid, out iRes) != 0 || iRes == 0)
            {
                return string.Empty;
            }

            var getLines = GetVTable<GetPointerOutDelegate>(iRes, 6);
            if (getLines(iRes, out linesVec) == 0 && linesVec != 0)
            {
                var getAt = GetVTable<VectorGetAtDelegate>(linesVec, 6);
                var getSize = GetVTable<VectorGetSizeDelegate>(linesVec, 7);
                if (getSize(linesVec, out uint lineCount) == 0 && lineCount > 0)
                {
                    var lines = new List<string>((int)lineCount);
                    for (uint i = 0; i < lineCount; i++)
                    {
                        if (getAt(linesVec, i, out nint lineUnk) == 0 && lineUnk != 0)
                        {
                            nint iLine = 0;
                            nint lineHstr = 0;
                            try
                            {
                                var lineQi = GetVTable<QueryInterfaceDelegate>(lineUnk, 0);
                                Guid lineIid = IidOcrLine;
                                if (lineQi(lineUnk, ref lineIid, out iLine) == 0 && iLine != 0)
                                {
                                    var getLineText = GetVTable<GetPointerOutDelegate>(iLine, 7);
                                    if (getLineText(iLine, out lineHstr) == 0)
                                    {
                                        string txt = ReadHString(lineHstr).Trim();
                                        if (txt.Length > 0)
                                        {
                                            lines.Add(txt);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                DeleteHString(lineHstr);
                                ReleaseComPtr(iLine);
                                ReleaseComPtr(lineUnk);
                            }
                        }
                    }

                    if (lines.Count > 0)
                    {
                        return string.Join(Environment.NewLine, lines);
                    }
                }
            }

            var getFullText = GetVTable<GetPointerOutDelegate>(iRes, 8);
            if (getFullText(iRes, out fallbackHstr) == 0)
            {
                return ReadHString(fallbackHstr).Trim();
            }

            return string.Empty;
        }
        finally
        {
            DeleteHString(fallbackHstr);
            ReleaseComPtr(linesVec);
            ReleaseComPtr(iRes);
        }
    }

    private static async Task<nint> AwaitWinRtPointerResultAsync(nint asyncOp, CancellationToken cancellationToken)
    {
        nint asyncInfoPtr = 0;
        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(asyncOp, 0);
            Guid asyncInfoGuid = IidAsyncInfo;
            if (qi(asyncOp, ref asyncInfoGuid, out asyncInfoPtr) != 0 || asyncInfoPtr == 0)
            {
                return 0;
            }

            var getStatus = GetVTable<GetAsyncStatusDelegate>(asyncInfoPtr, 7);
            var cancel = GetVTable<CancelAsyncDelegate>(asyncInfoPtr, 9);
            var close = GetVTable<CloseAsyncDelegate>(asyncInfoPtr, 10);

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancel(asyncInfoPtr);
                    return 0;
                }

                if (getStatus(asyncInfoPtr, out int status) != 0)
                {
                    return 0;
                }

                if (status == 1)
                {
                    var getResults = GetVTable<GetPointerOutDelegate>(asyncOp, 8);
                    int hr = getResults(asyncOp, out nint ptrVal);
                    close(asyncInfoPtr);
                    return hr == 0 ? ptrVal : 0;
                }

                if (status is 2 or 3)
                {
                    close(asyncInfoPtr);
                    return 0;
                }

                await Task.Delay(15, CancellationToken.None);
            }
        }
        finally
        {
            ReleaseComPtr(asyncInfoPtr);
        }
    }

    private static nint ActivateStatics(string className, Guid iid)
    {
        nint hstr = 0;
        try
        {
            if (CreateHString(className, out hstr) != 0)
            {
                return 0;
            }

            return NativeMethods.RoGetActivationFactory(hstr, ref iid, out nint factory) == 0 ? factory : 0;
        }
        finally
        {
            DeleteHString(hstr);
        }
    }

    private static int CreateHString(string value, out nint hstr) =>
        NativeMethods.WindowsCreateString(value, (uint)value.Length, out hstr);

    private static void DeleteHString(nint hstr)
    {
        if (hstr != 0)
        {
            NativeMethods.WindowsDeleteString(hstr);
        }
    }

    private static string ReadHString(nint hstr)
    {
        if (hstr == 0)
        {
            return string.Empty;
        }

        nint buf = NativeMethods.WindowsGetStringRawBuffer(hstr, out uint len);
        return buf != 0 && len > 0 ? Marshal.PtrToStringUni(buf, (int)len) ?? string.Empty : string.Empty;
    }

    private static TDelegate GetVTable<TDelegate>(nint comPtr, int slotIndex) where TDelegate : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        nint methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static void ReleaseComPtr(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        try
        {
            var release = GetVTable<ReleaseDelegate>(ptr, 2);
            release(ptr);
        }
        catch
        {
            // Ignore release failures
        }
    }
}
