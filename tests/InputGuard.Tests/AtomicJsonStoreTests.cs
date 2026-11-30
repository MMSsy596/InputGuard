using InputGuard.Core.Configuration;
using InputGuard.Core.Persistence;

namespace InputGuard.Tests;

public sealed class AtomicJsonStoreTests : IDisposable
{
    private readonly string _tempDir;

    public AtomicJsonStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"InputGuardStoreTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup race
        }
    }

    [Fact]
    public async Task LoadAndSave_HandlesMissingFoundAndCorruptedStatesExplicitly()
    {
        string path = Path.Combine(_tempDir, "config.json");
        var store = new AtomicJsonStore<AppConfig>(path, cfg => cfg.Validate().IsValid);

        Assert.Equal(StoreLoadStatus.Missing, store.Load().Status);

        var config = AppConfig.CreateDefault() with { AllowMediaKeys = false };
        await store.SaveAsync(config);

        var loaded = store.Load();
        Assert.Equal(StoreLoadStatus.Found, loaded.Status);
        Assert.NotNull(loaded.Value);
        Assert.False(loaded.Value!.AllowMediaKeys);

        // Ensure no leftover .tmp files exist
        Assert.Single(Directory.GetFiles(_tempDir));

        // Corrupt JSON -> returns Corrupted, never silently invents defaults
        await File.WriteAllTextAsync(path, "{ broken");
        Assert.Equal(StoreLoadStatus.Corrupted, store.Load().Status);

        // Structurally invalid schema version -> returns Corrupted
        await File.WriteAllTextAsync(path, """{"schemaVersion": 999}""");
        Assert.Equal(StoreLoadStatus.Corrupted, store.Load().Status);
    }
}
