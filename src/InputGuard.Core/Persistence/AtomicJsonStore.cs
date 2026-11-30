using System.Text;
using System.Text.Json;

namespace InputGuard.Core.Persistence;

public enum StoreLoadStatus
{
    Found = 0,
    Missing = 1,
    Corrupted = 2
}

public sealed record StoreLoadResult<T>(
    StoreLoadStatus Status,
    T? Value,
    string? DiagnosticMessage = null);

/// <summary>
/// Crash-safe atomic JSON file persistence (.tmp write + disk flush + atomic rename).
/// Never silently swallows corrupted files as default values.
/// </summary>
public sealed class AtomicJsonStore<T> where T : class
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly Func<T, bool>? _validator;

    public AtomicJsonStore(string filePath, Func<T, bool>? validator = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Đường dẫn file lưu trữ không hợp lệ.", nameof(filePath));
        }

        _filePath = filePath;
        _validator = validator;
    }

    public string FilePath => _filePath;

    public StoreLoadResult<T> Load()
    {
        if (!File.Exists(_filePath))
        {
            return new StoreLoadResult<T>(StoreLoadStatus.Missing, null);
        }

        try
        {
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new StoreLoadResult<T>(StoreLoadStatus.Corrupted, null, "File lưu trữ rỗng.");
            }

            T? model = JsonSerializer.Deserialize<T>(json, SerializerOptions);
            if (model is null)
            {
                return new StoreLoadResult<T>(StoreLoadStatus.Corrupted, null, "Không thể đọc dữ liệu JSON.");
            }

            if (_validator is not null && !_validator(model))
            {
                return new StoreLoadResult<T>(StoreLoadStatus.Corrupted, null, "Dữ liệu không vượt qua kiểm tra toàn vẹn.");
            }

            return new StoreLoadResult<T>(StoreLoadStatus.Found, model);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new StoreLoadResult<T>(StoreLoadStatus.Corrupted, null, ex.Message);
        }
    }

    public async Task SaveAsync(T value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (_validator is not null && !_validator(value))
        {
            throw new InvalidOperationException("Không thể lưu dữ liệu không hợp lệ xuống ổ cứng.");
        }

        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, SerializerOptions);

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
            TryDeleteTemp(tempPath);
            throw;
        }
    }

    public void DeleteIfExists()
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
