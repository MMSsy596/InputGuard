using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using InputGuard.App.Interop;

namespace InputGuard.App.Services;

internal sealed record RecordingPicture(string Name, nint Handle, uint ProcessId, Rectangle Bounds, Rectangle? Region = null)
{
    public static List<RecordingPicture> Windows()
    {
        var result = new List<RecordingPicture>();
        var title = new char[512];
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return true;
            if (NativeMethods.DwmGetWindowAttributeInt(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            if ((NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOOLWINDOW) != 0)
                return true;
            int length = NativeMethods.GetWindowTextW(hwnd, title, title.Length);
            if (length > 0) result.Add(new(new string(title, 0, length), hwnd, pid, Rectangle.Empty));
            return true;
        }, 0);
        return result;
    }

    public static IEnumerable<RecordingPicture> Displays() =>
        NativeMethods.GetAllDisplayMonitors().Select((m, index) => new RecordingPicture(
            $"Màn hình {index + 1} · {m.MonitorWidthPx} × {m.MonitorHeightPx}{(m.IsPrimary ? " · Chính" : "")}",
            m.Handle, 0, new Rectangle(m.MonitorRect.Left, m.MonitorRect.Top, m.MonitorWidthPx, m.MonitorHeightPx)));

    public bool Available()
    {
        if (ProcessId == 0) return Displays().Any(m => m.Handle == Handle && m.Bounds == Bounds);
        NativeMethods.GetWindowThreadProcessId(Handle, out uint pid);
        return ProcessId == pid && NativeMethods.IsWindowVisible(Handle) && !NativeMethods.IsIconic(Handle);
    }

    public string Filter(bool preview, string? pixelFormat = null)
    {
        if (!Available()) throw new InvalidOperationException("Nguồn hình đã đóng, thu nhỏ hoặc thay đổi. Hãy chọn lại.");
        string target = ProcessId == 0 ? $"hmonitor={Handle}" : $"hwnd={Handle}";
        string filter = $"gfxcapture={target}:display_border=1:max_framerate=30:resize_mode=scale_aspect,hwdownload,format=bgra";
        if (Region is Rectangle rect)
            filter += $",crop={rect.Width}:{rect.Height}:{rect.X - Bounds.X}:{rect.Y - Bounds.Y}:exact=1";
        string pixFmt = string.IsNullOrEmpty(pixelFormat) ? "yuv420p" : pixelFormat;
        return filter + (preview ? ",scale=480:-2" : $",pad=ceil(iw/2)*2:ceil(ih/2)*2,format={pixFmt}") + "[v]";
    }
}

internal sealed class RecorderService
{
    private readonly record struct VideoEncoderProfile(string Name, string PixelFormat, string[] Options);

    private static readonly VideoEncoderProfile SoftwareEncoder = new(
        "libx264", "yuv420p", ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "24", "-threads", "2"]);

    private static readonly VideoEncoderProfile[] HardwareEncoders =
    [
        new("h264_nvenc", "nv12", ["-c:v", "h264_nvenc", "-preset", "p1", "-cq", "24"]),
        new("h264_qsv", "nv12", ["-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "24"]),
        new("h264_amf", "nv12", ["-c:v", "h264_amf", "-quality", "speed", "-qp_i", "24", "-qp_p", "24"])
    ];

    private static readonly Lazy<VideoEncoderProfile> SelectedEncoder = new(DetectBestVideoEncoder);

    private readonly RecordingPicture? _picture;
    private readonly RecordingAudioSource? _sound;
    private readonly RecordingAudioSource? _microphone;
    private readonly string _destination;
    private readonly string _directory;
    private readonly List<string> _parts = new();
    private readonly Stopwatch _elapsed = new();
    private Process? _encoder;
    private RecorderAudio? _audio;
    private Task<string>? _log;

    public TimeSpan Duration => _elapsed.Elapsed;
    public bool Running => _encoder is not null;
    public bool Interrupted => _encoder is { HasExited: true } || _audio?.Error != null
        || (_picture != null && !_picture.Available()) || _sound?.Exited == true;

    public RecorderService(RecordingPicture? picture, RecordingAudioSource? sound, RecordingAudioSource? microphone, string destination)
    {
        _picture = picture;
        _sound = sound;
        _microphone = microphone;
        _destination = destination;
        _directory = Path.Combine(Path.GetDirectoryName(destination)!, $".InputGuard-{Guid.NewGuid():N}");
    }

    private static ProcessStartInfo Command(params string[] arguments)
    {
        string tool = Path.Combine(AppContext.BaseDirectory, "Recorder", "ffmpeg.exe");
        if (!File.Exists(tool)) throw new FileNotFoundException("Thiếu thư mục Recorder cạnh InputGuard.exe.");
        var info = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostats" }.Concat(arguments))
            info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task<BitmapSource> PreviewAsync(RecordingPicture picture, CancellationToken token)
    {
        var info = Command("-filter_complex", picture.Filter(true), "-map", "[v]", "-frames:v", "1", "-f", "image2pipe", "-c:v", "png", "pipe:1");
        info.RedirectStandardOutput = true;
        using var process = Process.Start(info)!;
        var log = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (output.Length == 0) throw new IOException("Không xem được nguồn hình. " + await log);
            output.Position = 0;
            var image = BitmapFrame.Create(output, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image.Freeze();
            return image;
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    private static VideoEncoderProfile DetectBestVideoEncoder()
    {
        foreach (var candidate in HardwareEncoders)
        {
            try
            {
                var info = Command(
                    "-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.1",
                    "-frames:v", "1", "-pix_fmt", candidate.PixelFormat,
                    "-c:v", candidate.Name, "-f", "null", "-");
                using var process = Process.Start(info);
                if (process is null) continue;
                if (!process.WaitForExit(4000))
                {
                    process.Kill();
                    continue;
                }
                if (process.ExitCode == 0) return candidate;
            }
            catch
            {
                // Hardware encoder unavailable; try next candidate
            }
        }
        return SoftwareEncoder;
    }

    public async Task StartAsync(CancellationToken token)
    {
        if (_picture == null && _sound == null && _microphone == null)
            throw new InvalidOperationException("Hãy chọn nguồn âm thanh.");
        if (_sound?.Exited == true) throw new InvalidOperationException("Ứng dụng phát tiếng đã đóng. Hãy chọn lại nguồn.");
        VideoEncoderProfile encoder = _picture != null
            ? await Task.Run(() => SelectedEncoder.Value, token).ConfigureAwait(false)
            : SoftwareEncoder;
        var args = new List<string>();
        if (_picture != null) args.AddRange(["-filter_complex", _picture.Filter(false, encoder.PixelFormat)]);
        Directory.CreateDirectory(_directory);
        string part = Path.Combine(_directory, $"{_parts.Count:D4}{Path.GetExtension(_destination)}");
        try
        {
            if (_sound != null || _microphone != null)
            {
                _audio = new RecorderAudio();
                if (_sound != null) await _audio.AddAsync(_sound, false).ConfigureAwait(false);
                if (_microphone != null) await _audio.AddAsync(_microphone, true).ConfigureAwait(false);
                args.AddRange(["-thread_queue_size", "128", "-f", "s16le", "-ar", "48000", "-ac", "2",
                    "-probesize", "32", "-analyzeduration", "1", "-i", @"\\.\pipe\" + _audio.PipeName]);
            }
            if (_picture != null)
            {
                args.AddRange(["-map", "[v]"]);
                args.AddRange(encoder.Options);
                args.AddRange(["-r", "30"]);
            }
            if (_audio != null) args.AddRange(["-map", "0:a", "-c:a", "aac", "-b:a", "160k"]);
            args.AddRange(["-progress", "pipe:1", "-stats_period", "0.2", part]);
            token.ThrowIfCancellationRequested();
            var info = Command(args.ToArray());
            info.RedirectStandardOutput = true;
            _audio?.Start();
            _encoder = Process.Start(info)!;
            _log = _encoder.StandardError.ReadToEndAsync();
            // Chỉ báo đang ghi sau khi bộ mã hóa thực sự nhận dữ liệu.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                string? line = await _encoder.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line == null) throw new IOException("Không khởi động được bộ ghi. " + await _log);
                if (line.StartsWith("progress=")) break;
            }
            _ = _encoder.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            _parts.Add(part);
            _elapsed.Start();
        }
        catch
        {
            if (_encoder is { HasExited: false })
            {
                _encoder.Kill();
                await _encoder.WaitForExitAsync().ConfigureAwait(false);
            }
            Release();
            if (File.Exists(part)) File.Delete(part);
            if (_parts.Count == 0) Cleanup();
            throw;
        }
    }

    private void Release()
    {
        _audio?.Dispose();
        _audio = null;
        _encoder?.Dispose();
        _encoder = null;
    }

    public async Task PauseAsync()
    {
        if (_encoder == null) return;
        _elapsed.Stop();
        try
        {
            if (!_encoder.HasExited)
            {
                await _encoder.StandardInput.WriteLineAsync("q").ConfigureAwait(false);
                await _encoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }
            if (_encoder.ExitCode != 0) throw new IOException("Bộ ghi bị gián đoạn. " + await _log!);
        }
        finally
        {
            if (!_encoder.HasExited) _encoder.Kill();
            Release();
        }
    }

    public async Task SaveAsync()
    {
        try
        {
            await PauseAsync().ConfigureAwait(false);
            if (_parts.Count == 0) return;
            string result = _parts[0];
            if (_parts.Count > 1)
            {
                // Ghép các đoạn sau khi tạm dừng, giữ nguyên dữ liệu đã mã hóa.
                var list = Path.Combine(_directory, "parts.txt");
                await File.WriteAllLinesAsync(list, _parts.Select(p => $"file '{Path.GetFileName(p)}'"), new UTF8Encoding(false)).ConfigureAwait(false);
                result = Path.Combine(_directory, "merged" + Path.GetExtension(_destination));
                using var join = Process.Start(Command("-f", "concat", "-safe", "1", "-i", list, "-c", "copy", result))!;
                var log = join.StandardError.ReadToEndAsync();
                await join.WaitForExitAsync().ConfigureAwait(false);
                if (join.ExitCode != 0) throw new IOException("Ghép bản ghi thất bại. " + await log);
            }
            if (new FileInfo(result).Length == 0) throw new IOException("Bản ghi trống.");
            File.Move(result, _destination, overwrite: true);
            Cleanup();
        }
        catch (Exception ex)
        {
            throw new IOException($"Bản ghi tạm tại {_directory}. {ex.Message}", ex);
        }
    }

    private void Cleanup()
    {
        try
        {
            foreach (string path in _parts) File.Delete(path);
            File.Delete(Path.Combine(_directory, "parts.txt"));
            Directory.Delete(_directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
