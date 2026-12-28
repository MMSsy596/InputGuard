using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputGuard.App.Services;

internal sealed record RecordingAudioSource(string Name, string? DeviceId = null, uint ProcessId = 0)
{
    public bool Exited
    {
        get
        {
            if (ProcessId == 0) return false;
            try
            {
                using var process = Process.GetProcessById((int)ProcessId);
                return process.HasExited;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return true;
            }
        }
    }
}

internal sealed class RecorderAudio : IDisposable
{
    private const int SampleRate = 48000;
    private const int ChunkBytes = SampleRate / 50 * 4;
    private readonly List<WasapiRecorder> _recorders = new();
    private readonly List<BufferedWaveProvider> _buffers = new();
    private readonly List<MMDevice> _devices = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly NamedPipeServerStream _pipe;
    private Task? _pump;
    private volatile Exception? _error;

    public string PipeName { get; } = $"InputGuard-{Guid.NewGuid():N}";
    public Exception? Error => _error;

    public RecorderAudio()
    {
        _pipe = new NamedPipeServerStream(PipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public static List<RecordingAudioSource> Devices(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<RecordingAudioSource>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                result.Add(new RecordingAudioSource(device.FriendlyName, device.ID));
            }
        }
        return result;
    }

    public async Task AddAsync(RecordingAudioSource source, bool microphone)
    {
        var format = new WaveFormat(SampleRate, 16, 2);
        var builder = new WasapiRecorderBuilder().WithFormat(format).WithBufferLength(40);
        if (source.ProcessId != 0)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                throw new NotSupportedException("Thu tiếng ứng dụng cần Windows 10 phiên bản 2004 trở lên.");
            builder.WithProcessLoopback(source.ProcessId, ProcessLoopbackMode.IncludeTargetProcessTree);
        }
        else
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(source.DeviceId!);
            _devices.Add(device);
            builder.WithDevice(device);
            if (!microphone) builder.WithLoopbackCapture();
        }

        var recorder = await builder.BuildAsync().ConfigureAwait(false);
        _recorders.Add(recorder);
        var buffer = new BufferedWaveProvider(format, TimeSpan.FromSeconds(2))
        {
            ReadFully = true,
            DiscardOnBufferOverflow = true
        };
        _buffers.Add(buffer);
        recorder.DataAvailable += (data, flags, position, timestamp) => buffer.AddSamples(data);
        recorder.RecordingStopped += (_, e) =>
        {
            if (!_shutdown.IsCancellationRequested)
                _error = e.Exception ?? new IOException("Nguồn âm thanh đã ngắt.");
        };
    }

    public void Start()
    {
        foreach (var recorder in _recorders) recorder.StartRecording();
        _pump = PumpAsync(_shutdown.Token);
    }

    private async Task PumpAsync(CancellationToken token)
    {
        try
        {
            await _pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            var mixed = new byte[ChunkBytes];
            var second = new byte[ChunkBytes];
            var clock = Stopwatch.StartNew();
            long written = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                // WASAPI có thể không trả gói khi loa im lặng. Bù khoảng trống để tiếng không lệch hình.
                while (written < clock.ElapsedMilliseconds / 20)
                {
                    _buffers[0].Read(mixed);
                    if (_buffers.Count == 2)
                    {
                        _buffers[1].Read(second);
                        Mix(mixed, second);
                    }
                    await _pipe.WriteAsync(mixed, token).ConfigureAwait(false);
                    written++;
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _error = ex; }
    }

    private static void Mix(byte[] destination, byte[] other)
    {
        var samples = MemoryMarshal.Cast<byte, short>(destination.AsSpan());
        var input = MemoryMarshal.Cast<byte, short>(other);
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (short)Math.Clamp(samples[i] + input[i], short.MinValue, short.MaxValue);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _pipe.Dispose();
        _pump?.GetAwaiter().GetResult();
        foreach (var recorder in _recorders) recorder.Dispose();
        foreach (var device in _devices) device.Dispose();
        _shutdown.Dispose();
    }
}
