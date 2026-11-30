using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InputGuard.App.Interop;

/// <summary>
/// Resolves crisp Windows application icons (via AUMID shell:AppsFolder, ms-appdata ToastCollectionIcons,
/// or executable paths) and local/in-memory notification preview images with bounded caching.
/// </summary>
internal static class AppIconResolver
{
    private const int MaxIconCacheEntries = 48;
    private const int MaxPreviewCacheEntries = 16;
    private const long MaxPreviewFileBytes = 8 * 1024 * 1024;
    private const int SiigbfBiggerSizeOk = 0x01;
    private const int SiigbfIconOnly = 0x04;

    private static readonly Guid IidShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    private static readonly (string Token, Environment.SpecialFolder Folder, string? Suffix)[] KnownFolderTokens =
    {
        ("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", Environment.SpecialFolder.System, null),
        ("{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}", Environment.SpecialFolder.SystemX86, null),
        ("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles, null),
        ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86, null),
        ("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", Environment.SpecialFolder.Windows, null),
        ("{905E63B6-C1BF-494E-B29C-65B732D3D21A}", Environment.SpecialFolder.ProgramFiles, null),
        ("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Environment.SpecialFolder.LocalApplicationData, null),
        ("{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}", Environment.SpecialFolder.ApplicationData, @"Microsoft\Windows\Start Menu\Programs")
    };

    private static readonly ConcurrentDictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ImageSource> InMemoryPreviewCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> InMemoryPreviewOrder = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out nint phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        out IShellItemImageFactory? ppv);

    public static ImageSource? ResolveAppIcon(string? primarySource, string? fallbackSource = null)
    {
        if (string.IsNullOrWhiteSpace(primarySource) && string.IsNullOrWhiteSpace(fallbackSource))
        {
            return null;
        }

        string cacheKey = $"{primarySource ?? string.Empty}|{fallbackSource ?? string.Empty}";
        if (IconCache.TryGetValue(cacheKey, out ImageSource? cached))
        {
            return cached;
        }

        ImageSource? resolved = TryResolveSingleIcon(primarySource, fallbackSource)
            ?? TryResolveSingleIcon(fallbackSource, primarySource);

        if (IconCache.Count >= MaxIconCacheEntries)
        {
            IconCache.Clear();
        }

        IconCache[cacheKey] = resolved;
        return resolved;
    }

    public static string? StoreInMemoryPreview(Bitmap bitmap)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        nint hBitmap = 0;
        try
        {
            hBitmap = bitmap.GetHbitmap();
            BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                0,
                Int32Rect.Empty,
                BitmapSizeOptions.FromHeight(72));
            src.Freeze();

            string key = "mem://" + Guid.NewGuid().ToString("N");
            InMemoryPreviewCache[key] = src;
            InMemoryPreviewOrder.Enqueue(key);

            while (InMemoryPreviewOrder.Count > MaxPreviewCacheEntries && InMemoryPreviewOrder.TryDequeue(out string? oldKey))
            {
                InMemoryPreviewCache.TryRemove(oldKey, out _);
            }

            return key;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != 0)
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }
    }

    public static ImageSource? ResolvePreviewImage(string? previewSource, string? packageContextId = null)
    {
        if (string.IsNullOrWhiteSpace(previewSource))
        {
            return null;
        }

        if (previewSource.StartsWith("mem://", StringComparison.Ordinal))
        {
            return InMemoryPreviewCache.TryGetValue(previewSource, out ImageSource? img) ? img : null;
        }

        return TryLoadLocalImageFile(ResolveLocalResourcePath(previewSource, packageContextId), decodePixelHeight: 72);
    }

    private static ImageSource? TryResolveSingleIcon(string? candidate, string? packageContextId)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        string trimmed = candidate.Trim();

        // 1. Local file path / file:// / ms-appdata:///local/...
        string? localPath = ResolveLocalResourcePath(trimmed, packageContextId);
        if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
        {
            if (localPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                ImageSource? exeIcon = TryExtractExeIcon(localPath);
                if (exeIcon is not null)
                {
                    return exeIcon;
                }
            }
            else
            {
                ImageSource? imgIcon = TryLoadLocalImageFile(localPath, decodePixelHeight: 48);
                if (imgIcon is not null)
                {
                    return imgIcon;
                }
            }
        }

        // 2. Windows Shell AppsFolder AUMID lookup (works for Store/UWP, PWAs, Edge/Chrome, Win32 AUMIDs)
        ImageSource? shellIcon = TryExtractAppsFolderIcon(trimmed);
        if (shellIcon is not null)
        {
            return shellIcon;
        }

        // 3. If Web Push URL-suffixed PrimaryId (e.g. MicrosoftEdge!...https://...), try base AUMID prefix
        int bang = trimmed.IndexOf('!');
        if (bang > 0 && trimmed.Contains("http", StringComparison.OrdinalIgnoreCase))
        {
            string baseAumid = trimmed[..bang] + "!App";
            return TryExtractAppsFolderIcon(baseAumid);
        }

        return null;
    }

    private static ImageSource? TryExtractExeIcon(string exePath)
    {
        try
        {
            using Icon? icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon is null)
            {
                return null;
            }

            BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(48, 48));
            bs.Freeze();
            return bs;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? TryExtractAppsFolderIcon(string aumid)
    {
        nint hBitmap = 0;
        try
        {
            Guid iid = IidShellItemImageFactory;
            int hr = SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", 0, ref iid, out IShellItemImageFactory? factory);
            if (hr != 0 || factory is null)
            {
                return null;
            }

            try
            {
                hr = factory.GetImage(new NativeSize { cx = 48, cy = 48 }, SiigbfBiggerSizeOk | SiigbfIconOnly, out hBitmap);
                if (hr != 0 || hBitmap == 0)
                {
                    return null;
                }

                BitmapSource bs = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    0,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(48, 48));
                bs.Freeze();
                return bs;
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != 0)
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }
    }

    private static ImageSource? TryLoadLocalImageFile(string? path, int decodePixelHeight)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxPreviewFileBytes)
            {
                return null;
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelHeight = decodePixelHeight;
            bmp.UriSource = new Uri(info.FullName, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveLocalResourcePath(string raw, string? packageContextId)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        // Handle ms-appdata:///local/... using package family name from PrimaryId or ParentId
        if (raw.StartsWith("ms-appdata://", StringComparison.OrdinalIgnoreCase))
        {
            string? pfn = ExtractPackageFamilyName(packageContextId);
            if (string.IsNullOrEmpty(pfn))
            {
                return null;
            }

            const string localPrefix = "ms-appdata:///local/";
            if (raw.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string rel = raw[localPrefix.Length..].Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                if (rel.Contains("..", StringComparison.Ordinal))
                {
                    return null;
                }

                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages",
                    pfn,
                    "LocalState",
                    rel);
            }

            return null;
        }

        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) && uri.IsFile ? uri.LocalPath : null;
        }

        // Expand KnownFolder GUID prefixes (e.g. {1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\...)
        foreach (var (token, folder, suffix) in KnownFolderTokens)
        {
            if (raw.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            {
                string rest = raw[token.Length..].TrimStart('\\', '/');
                string baseDir = Environment.GetFolderPath(folder);
                if (!string.IsNullOrEmpty(suffix))
                {
                    baseDir = Path.Combine(baseDir, suffix);
                }

                return Path.Combine(baseDir, rest);
            }
        }

        // Reject remote HTTP(S) or arbitrary schemes; only accept grounded local paths
        if (raw.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        return Path.IsPathRooted(raw) ? raw : null;
    }

    private static string? ExtractPackageFamilyName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        int bang = id.IndexOf('!');
        string candidate = bang > 0 ? id[..bang].Trim() : id.Trim();
        // Valid PackageFamilyName has PublisherId suffix like "_8wekyb3d8bbwe"
        int underscore = candidate.LastIndexOf('_');
        return underscore > 0 && candidate.Length - underscore >= 10 ? candidate : null;
    }
}
