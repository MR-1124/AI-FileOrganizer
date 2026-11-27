using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;

namespace AIFileOrganizer.AITests;

public sealed class DpapiSecretStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _vaultPath;

    public DpapiSecretStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"afo-dpapi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _vaultPath = Path.Combine(_tempDir, "secrets.dpapi");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FakeSecretStore_SaveReadReplaceDelete_WorksCleanly()
    {
        var store = new InMemorySecretStore();
        const string key = "cloud:openai:apikey";

        Assert.False(await store.HasSecretAsync(key));

        var save = await store.SaveSecretAsync(key, "sk-fake-111");
        Assert.True(save.Succeeded);

        var read1 = await store.GetSecretAsync(key);
        Assert.True(read1.IsFound);
        Assert.Equal("sk-fake-111", read1.SecretValue);

        var replace = await store.SaveSecretAsync(key, "sk-fake-222");
        Assert.True(replace.Succeeded);
        Assert.Equal("sk-fake-222", (await store.GetSecretAsync(key)).SecretValue);

        var del = await store.DeleteSecretAsync(key);
        Assert.True(del.Succeeded);
        Assert.False(await store.HasSecretAsync(key));
    }

    [Fact]
    public async Task DpapiSecretStore_WindowsIsolatedVault_EncryptsOnDiskAndHandlesCorruptionSafely()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new DpapiSecretStore(_vaultPath);
        const string secretKey = "cloud:anthropic:apikey";
        const string fakeKey = "sk-ant-test-never-real-12345";

        var save = await store.SaveSecretAsync(secretKey, fakeKey);
        Assert.True(save.Succeeded);
        Assert.True(File.Exists(_vaultPath));

        // Verify file bytes on disk do NOT contain plaintext API key
        var rawDiskText = await File.ReadAllTextAsync(_vaultPath);
        Assert.DoesNotContain(fakeKey, rawDiskText, StringComparison.Ordinal);

        // Read back decrypted secret
        var read = await store.GetSecretAsync(secretKey);
        Assert.True(read.IsFound);
        Assert.Equal(fakeKey, read.SecretValue);

        // Replace
        await store.SaveSecretAsync(secretKey, "sk-ant-replaced-99999");
        var read2 = await store.GetSecretAsync(secretKey);
        Assert.Equal("sk-ant-replaced-99999", read2.SecretValue);

        // Delete
        var del = await store.DeleteSecretAsync(secretKey);
        Assert.True(del.Succeeded);
        Assert.Equal(SecretReadStatus.NotFound, (await store.GetSecretAsync(secretKey)).Status);

        // Corrupted / undecryptable vault handling: must not throw or leak secret
        await File.WriteAllBytesAsync(_vaultPath, [0x01, 0x02, 0x03, 0x04, 0xFF]);
        var corruptedRead = await store.GetSecretAsync(secretKey);
        Assert.Equal(SecretReadStatus.Corrupted, corruptedRead.Status);
        Assert.Null(corruptedRead.SecretValue);
        Assert.DoesNotContain("sk-ant", corruptedRead.Message);
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

        public Task<SecretStoreOperationResult> SaveSecretAsync(string secretKey, string secretValue, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(secretKey) || string.IsNullOrWhiteSpace(secretValue))
                return Task.FromResult(new SecretStoreOperationResult(false, SecretReadStatus.Error, "Invalid input."));
            _data[secretKey] = secretValue;
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.Found, "Saved."));
        }

        public Task<SecretReadResult> GetSecretAsync(string secretKey, CancellationToken cancellationToken = default)
        {
            return _data.TryGetValue(secretKey, out var val)
                ? Task.FromResult(new SecretReadResult(SecretReadStatus.Found, val, "Found."))
                : Task.FromResult(new SecretReadResult(SecretReadStatus.NotFound, null, "Not found."));
        }

        public Task<SecretStoreOperationResult> DeleteSecretAsync(string secretKey, CancellationToken cancellationToken = default)
        {
            _data.Remove(secretKey);
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Deleted."));
        }

        public Task<bool> HasSecretAsync(string secretKey, CancellationToken cancellationToken = default)
            => Task.FromResult(_data.ContainsKey(secretKey));
    }
}
