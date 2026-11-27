using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.UnitTests;

public sealed class DirectoryMetadataServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly DirectoryMetadataService _sut = new();

    public DirectoryMetadataServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-phase2-meta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateDirectoryAsync_WhenEmpty_ReturnsEmpty(string? path)
    {
        var result = await _sut.ValidateDirectoryAsync(path);

        Assert.Equal(TargetValidationStatus.Empty, result.Status);
        Assert.False(result.IsValid);
        Assert.Null(result.CanonicalPath);
    }

    [Fact]
    public async Task ValidateDirectoryAsync_WhenPathContainsInvalidChars_ReturnsInvalidFormat()
    {
        var invalidPath = Path.Combine(_tempRoot, "bad|name<test>");

        var result = await _sut.ValidateDirectoryAsync(invalidPath);

        Assert.Equal(TargetValidationStatus.InvalidFormat, result.Status);
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task ValidateDirectoryAsync_WhenDirectoryDoesNotExist_ReturnsNotFound()
    {
        var missingPath = Path.Combine(_tempRoot, "does-not-exist");

        var result = await _sut.ValidateDirectoryAsync(missingPath);

        Assert.Equal(TargetValidationStatus.NotFound, result.Status);
        Assert.False(result.IsValid);
        Assert.Equal(Path.GetFullPath(missingPath), result.CanonicalPath);
    }

    [Fact]
    public async Task ValidateDirectoryAsync_WhenValidDirectoryWithLockedFile_VerifiesMetadataOnlyWithoutReadingFileContents()
    {
        var sampleFile = Path.Combine(_tempRoot, "locked-sample.txt");
        await File.WriteAllTextAsync(sampleFile, "sensitive content that must not be read in phase 2");

        // Hold an exclusive lock on the file; directory metadata validation must still succeed
        // because Phase 2 never opens files or reads file contents.
        using var exclusiveLock = new FileStream(sampleFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await _sut.ValidateDirectoryAsync(_tempRoot);

        Assert.Equal(TargetValidationStatus.Valid, result.Status);
        Assert.True(result.IsValid);
        Assert.Equal(Path.GetFullPath(_tempRoot), result.CanonicalPath);
        Assert.False(result.IsDriveRoot);
        Assert.False(string.IsNullOrWhiteSpace(result.DriveFormat));
    }

    [Fact]
    public async Task ValidateDirectoryAsync_WhenDriveRoot_SetsIsDriveRootTrue()
    {
        var root = Path.GetPathRoot(_tempRoot)!;

        var result = await _sut.ValidateDirectoryAsync(root);

        Assert.True(result.IsValid);
        Assert.True(result.IsDriveRoot);
    }

    [Fact]
    public void GetAvailableDrives_ReturnsReadyDrives()
    {
        var drives = _sut.GetAvailableDrives();

        Assert.NotEmpty(drives);
        Assert.All(drives, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.RootPath));
            Assert.False(string.IsNullOrWhiteSpace(d.DriveFormat));
        });
    }
}
