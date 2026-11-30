using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

/// <summary>
/// Manages optional 1-click downloadable Tesseract 5 offline OCR packs (especially Vietnamese 'vie' which
/// Microsoft's inbox Windows.Media.Ocr does not provide on Windows 10/11).
/// Keeps InputGuard.exe 100% lightweight until requested, validates downloaded files atomically,
/// and invokes libtesseract C ABI directly in memory (~20ms, 0 temp files, full Unicode path support).
/// </summary>
public sealed class TesseractAddonManager
{
    private const string LeptonicaDllName = "leptonica-1.82.0.dll";
    private const string TesseractDllName = "tesseract50.dll";
    private const long MaxDownloadBytes = 25 * 1024 * 1024;
    private const long MinTrainedDataBytes = 100 * 1024;

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint TessCreateDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TessInit3Delegate(nint handle, byte[] datapathUtf8, byte[] languageUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TessSetImageDelegate(nint handle, nint imagedata, int width, int height, int bytesPerPixel, int bytesPerLine);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint TessGetUtf8TextDelegate(nint handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TessDeleteTextDelegate(nint textPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TessDeleteApiDelegate(nint handle);

    private readonly string _addonRootDir;
    private readonly string _tessdataDir;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly object _nativeLock = new();

    private bool _nativeLoaded;
    private TessCreateDelegate? _fnCreate;
    private TessInit3Delegate? _fnInit3;
    private TessSetImageDelegate? _fnSetImage;
    private TessGetUtf8TextDelegate? _fnGetUtf8;
    private TessDeleteTextDelegate? _fnDeleteText;
    private TessDeleteApiDelegate? _fnDeleteApi;

    public TesseractAddonManager(string? customAddonRootDir = null)
    {
        _addonRootDir = customAddonRootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InputGuard",
            "ocr-addons");

        _tessdataDir = Path.Combine(_addonRootDir, "tessdata");
    }

    public bool IsDownloading => _downloadGate.CurrentCount == 0;

    public bool IsEngineInstalled()
    {
        string lep = Path.Combine(_addonRootDir, LeptonicaDllName);
        string tess = Path.Combine(_addonRootDir, TesseractDllName);
        return HasValidFile(lep, 500_000) && HasValidFile(tess, 500_000);
    }

    public bool IsLanguagePackInstalled(string tessLangCode)
    {
        if (!IsEngineInstalled())
        {
            return false;
        }

        IReadOnlyList<string> parts = OcrCandidateSelector.ParseValidAddonSpec(tessLangCode);
        if (parts.Count == 0)
        {
            return false;
        }

        foreach (string code in parts)
        {
            string path = Path.Combine(_tessdataDir, $"{code}.traineddata");
            if (!HasValidFile(path, MinTrainedDataBytes))
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<string> GetInstalledSingleCodes()
    {
        var codes = new List<string>();
        if (!IsEngineInstalled() || !Directory.Exists(_tessdataDir))
        {
            return codes;
        }

        foreach (var pack in OcrCandidateSelector.AvailableAddons)
        {
            if (IsLanguagePackInstalled(pack.TessLangCode))
            {
                codes.Add(pack.TessLangCode);
            }
        }

        return codes;
    }

    public IReadOnlyList<OcrLanguageInfo> GetInstalledAddonLanguages()
    {
        var result = new List<OcrLanguageInfo>();
        IReadOnlyList<string> singleCodes = GetInstalledSingleCodes();
        if (singleCodes.Count == 0)
        {
            return result;
        }

        foreach (var (combinedSpec, combinedLabel) in OcrCandidateSelector.GetCombinedAddonEntries(singleCodes))
        {
            result.Add(new OcrLanguageInfo($"tess:{combinedSpec}", combinedLabel));
        }

        foreach (var pack in OcrCandidateSelector.AvailableAddons)
        {
            if (singleCodes.Contains(pack.TessLangCode, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(new OcrLanguageInfo($"tess:{pack.TessLangCode}", pack.DisplayName));
            }
        }

        return result;
    }

    public Task<(bool Success, string Message)> DownloadAndInstallPackAsync(
        string tessLangCode,
        Action<string>? onProgress = null,
        CancellationToken ct = default) =>
        DownloadAndInstallPackBundleAsync([tessLangCode], onProgress, ct);

    public async Task<(bool Success, string Message)> DownloadAndInstallPackBundleAsync(
        IReadOnlyList<string> tessLangCodes,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var validatedPacks = new List<OcrDownloadablePackInfo>();
        foreach (string rawCode in tessLangCodes ?? Array.Empty<string>())
        {
            OcrDownloadablePackInfo? pack = OcrCandidateSelector.GetAddonByCode(rawCode);
            if (pack is null)
            {
                return (false, $"Mã gói ngôn ngữ OCR '{rawCode}' không được hỗ trợ.");
            }

            if (!validatedPacks.Any(p => string.Equals(p.TessLangCode, pack.TessLangCode, StringComparison.OrdinalIgnoreCase)))
            {
                validatedPacks.Add(pack);
            }
        }

        if (validatedPacks.Count == 0)
        {
            return (false, "Chưa chọn gói ngôn ngữ OCR nào để tải.");
        }

        if (!await _downloadGate.WaitAsync(0, ct))
        {
            return (false, "Đang có tiến trình tải gói OCR khác chạy nền, vui lòng đợi vài giây.");
        }

        try
        {
            Directory.CreateDirectory(_addonRootDir);
            Directory.CreateDirectory(_tessdataDir);

            // Step 1: Download & extract official x64 native Tesseract 5 engine once if not yet present
            if (!IsEngineInstalled())
            {
                onProgress?.Invoke("Đang tải nhân nhận diện OCR Offline (Tesseract 5 x64 — ~5.5 MB)...");
                string tmpPkg = Path.Combine(_addonRootDir, $"engine_{Guid.NewGuid():N}.nupkg.tmp");
                try
                {
                    await DownloadUrlToTempFileAsync(OcrCandidateSelector.NuGetTesseractPackageUrl, tmpPkg, ct);

                    string tmpLep = Path.Combine(_addonRootDir, LeptonicaDllName + ".tmp");
                    string tmpTess = Path.Combine(_addonRootDir, TesseractDllName + ".tmp");

                    using (ZipArchive zip = ZipFile.OpenRead(tmpPkg))
                    {
                        ZipArchiveEntry? lepEntry = zip.GetEntry($"x64/{LeptonicaDllName}");
                        ZipArchiveEntry? tessEntry = zip.GetEntry($"x64/{TesseractDllName}");
                        if (lepEntry is null || tessEntry is null)
                        {
                            return (false, "Gói nhân OCR tải về không đúng cấu trúc x64.");
                        }

                        lepEntry.ExtractToFile(tmpLep, overwrite: true);
                        tessEntry.ExtractToFile(tmpTess, overwrite: true);
                    }

                    if (!HasValidPeHeader(tmpLep) || !HasValidPeHeader(tmpTess))
                    {
                        TryDeleteQuietly(tmpLep);
                        TryDeleteQuietly(tmpTess);
                        return (false, "Kiểm tra toàn vẹn thư viện OCR thất bại (PE header không hợp lệ).");
                    }

                    File.Move(tmpLep, Path.Combine(_addonRootDir, LeptonicaDllName), overwrite: true);
                    File.Move(tmpTess, Path.Combine(_addonRootDir, TesseractDllName), overwrite: true);
                }
                finally
                {
                    TryDeleteQuietly(tmpPkg);
                }
            }

            // Step 2: Download requested .traineddata language pack(s) sequentially under the single lock
            foreach (var pack in validatedPacks)
            {
                onProgress?.Invoke($"Đang tải dữ liệu ngôn ngữ {pack.DisplayName}...");
                string targetDataPath = Path.Combine(_tessdataDir, $"{pack.TessLangCode}.traineddata");
                string tmpDataPath = targetDataPath + $".{Guid.NewGuid():N}.tmp";

                try
                {
                    await DownloadUrlToTempFileAsync(pack.TrainedDataUrl, tmpDataPath, ct);
                    var fi = new FileInfo(tmpDataPath);
                    if (!fi.Exists || fi.Length < MinTrainedDataBytes)
                    {
                        return (false, $"Dữ liệu ngôn ngữ '{pack.DisplayName}' tải về bị thiếu hoặc không hợp lệ.");
                    }

                    File.Move(tmpDataPath, targetDataPath, overwrite: true);
                }
                finally
                {
                    TryDeleteQuietly(tmpDataPath);
                }
            }

            string summary = validatedPacks.Count == 1
                ? $"Đã cài đặt thành công gói OCR '{validatedPacks[0].DisplayName}'! Bạn có thể bấm chụp đọc chữ ngay."
                : $"Đã cài đặt trọn bộ OCR Đa ngữ cùng 1 câu ({string.Join(" + ", validatedPacks.Select(p => p.DisplayName))})!";
            return (true, summary);
        }
        catch (OperationCanceledException)
        {
            return (false, "Đã hủy tải gói ngôn ngữ OCR.");
        }
        catch (Exception ex)
        {
            return (false, $"Không thể tải gói OCR (kiểm tra kết nối mạng): {ex.Message}");
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    public bool TryRecognizeBitmap(Bitmap preparedBitmap, string tessLangCode, out string recognizedText)
    {
        recognizedText = string.Empty;
        IReadOnlyList<string> parsedCodes = OcrCandidateSelector.ParseValidAddonSpec(tessLangCode);
        if (parsedCodes.Count == 0)
        {
            return false;
        }

        string normalizedSpec = string.Join('+', parsedCodes);
        if (!IsLanguagePackInstalled(normalizedSpec))
        {
            return false;
        }

        lock (_nativeLock)
        {
            if (!EnsureNativeFunctionsBoundLocked())
            {
                return false;
            }

            nint api = 0;
            nint utf8Ptr = 0;
            try
            {
                api = _fnCreate!();
                if (api == 0)
                {
                    return false;
                }

                byte[] datapathUtf8 = Encoding.UTF8.GetBytes(_tessdataDir + '\0');
                byte[] langUtf8 = Encoding.UTF8.GetBytes(normalizedSpec + '\0');

                if (_fnInit3!(api, datapathUtf8, langUtf8) != 0)
                {
                    return false;
                }

                Bitmap? ownedArgb = null;
                Bitmap target = preparedBitmap;
                if (target.PixelFormat != PixelFormat.Format32bppArgb)
                {
                    ownedArgb = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppArgb);
                    using var g = Graphics.FromImage(ownedArgb);
                    g.DrawImage(target, 0, 0, target.Width, target.Height);
                    target = ownedArgb;
                }

                try
                {
                    BitmapData bd = target.LockBits(
                        new Rectangle(0, 0, target.Width, target.Height),
                        ImageLockMode.ReadOnly,
                        PixelFormat.Format32bppArgb);
                    try
                    {
                        _fnSetImage!(api, bd.Scan0, bd.Width, bd.Height, 4, bd.Stride);
                        utf8Ptr = _fnGetUtf8!(api);
                    }
                    finally
                    {
                        target.UnlockBits(bd);
                    }
                }
                finally
                {
                    ownedArgb?.Dispose();
                }

                if (utf8Ptr == 0)
                {
                    return false;
                }

                string rawOut = (Marshal.PtrToStringUTF8(utf8Ptr) ?? string.Empty).Trim();
                bool hasCjkModel = parsedCodes.Any(c => c is "chi_sim" or "jpn" or "kor");
                recognizedText = hasCjkModel
                    ? OcrCandidateSelector.NormalizeCjkInterCharacterSpacing(rawOut)
                    : rawOut;
                return recognizedText.Length > 0;
            }
            catch
            {
                recognizedText = string.Empty;
                return false;
            }
            finally
            {
                if (utf8Ptr != 0)
                {
                    try { _fnDeleteText!(utf8Ptr); } catch { /* ignore */ }
                }

                if (api != 0)
                {
                    try { _fnDeleteApi!(api); } catch { /* ignore */ }
                }
            }
        }
    }

    private bool EnsureNativeFunctionsBoundLocked()
    {
        if (_nativeLoaded)
        {
            return true;
        }

        string lepPath = Path.Combine(_addonRootDir, LeptonicaDllName);
        string tessPath = Path.Combine(_addonRootDir, TesseractDllName);
        if (!File.Exists(lepPath) || !File.Exists(tessPath))
        {
            return false;
        }

        nint hLep = NativeMethods.LoadLibraryW(lepPath);
        nint hTess = NativeMethods.LoadLibraryW(tessPath);
        if (hLep == 0 || hTess == 0)
        {
            return false;
        }

        nint pCreate = NativeMethods.GetProcAddress(hTess, "TessBaseAPICreate");
        nint pInit3 = NativeMethods.GetProcAddress(hTess, "TessBaseAPIInit3");
        nint pSetImg = NativeMethods.GetProcAddress(hTess, "TessBaseAPISetImage");
        nint pGetTxt = NativeMethods.GetProcAddress(hTess, "TessBaseAPIGetUTF8Text");
        nint pDelTxt = NativeMethods.GetProcAddress(hTess, "TessDeleteText");
        nint pDelApi = NativeMethods.GetProcAddress(hTess, "TessBaseAPIDelete");

        if (pCreate == 0 || pInit3 == 0 || pSetImg == 0 || pGetTxt == 0 || pDelTxt == 0 || pDelApi == 0)
        {
            return false;
        }

        _fnCreate = Marshal.GetDelegateForFunctionPointer<TessCreateDelegate>(pCreate);
        _fnInit3 = Marshal.GetDelegateForFunctionPointer<TessInit3Delegate>(pInit3);
        _fnSetImage = Marshal.GetDelegateForFunctionPointer<TessSetImageDelegate>(pSetImg);
        _fnGetUtf8 = Marshal.GetDelegateForFunctionPointer<TessGetUtf8TextDelegate>(pGetTxt);
        _fnDeleteText = Marshal.GetDelegateForFunctionPointer<TessDeleteTextDelegate>(pDelTxt);
        _fnDeleteApi = Marshal.GetDelegateForFunctionPointer<TessDeleteApiDelegate>(pDelApi);
        _nativeLoaded = true;
        return true;
    }

    private static async Task DownloadUrlToTempFileAsync(string url, string destinationPath, CancellationToken ct)
    {
        using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (resp.Content.Headers.ContentLength is { } contentLen && contentLen > MaxDownloadBytes)
        {
            throw new InvalidOperationException("Kích thước tệp vượt quá giới hạn an toàn.");
        }

        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768, useAsync: true);

        byte[] buffer = new byte[32768];
        long totalRead = 0;
        while (true)
        {
            int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            totalRead += read;
            if (totalRead > MaxDownloadBytes)
            {
                throw new InvalidOperationException("Kích thước tệp tải xuống vượt quá giới hạn an toàn.");
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static bool HasValidFile(string path, long minBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length >= minBytes;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasValidPeHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 500_000) return false;
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            return b0 == 'M' && b1 == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("InputGuard-OcrDownloader/1.0");
        return client;
    }
}
