using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.ViewModels;

namespace AIFileOrganizer.UnitTests;

public sealed class ScanSetupViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public ScanSetupViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-phase2-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void InitialState_IsEmpty_AndScanExecutionIsDisabled()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));

        Assert.Equal(TargetSelectionState.Empty, vm.SelectionState);
        Assert.True(vm.IsEmptyState);
        Assert.False(vm.HasValidatedTarget);
        Assert.False(vm.CanExecuteScanInCurrentPhase);
        Assert.Equal(ScanMode.Surface, vm.SelectedScanMode);
        Assert.True(vm.IsSurfaceMode);
        Assert.False(vm.IsDeepMode);
        Assert.NotEmpty(vm.Exclusions);
    }

    [Fact]
    public async Task BrowseFolder_WhenCancelledWithNoPriorSelection_SetsPickerCancelledState()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(IsCancelled: true, SelectedPath: null)));

        await vm.BrowseFolderCommand.ExecuteAsync(null);

        Assert.Equal(TargetSelectionState.PickerCancelled, vm.SelectionState);
        Assert.True(vm.IsPickerCancelled);
        Assert.Null(vm.ValidatedTargetPath);
    }

    [Fact]
    public async Task BrowseFolder_WhenCancelledAfterValidSelection_PreservesPriorValidatedTarget()
    {
        var picker = new QueueFolderPickerService(
            new FolderPickResult(IsCancelled: false, SelectedPath: _tempRoot),
            new FolderPickResult(IsCancelled: true, SelectedPath: null));
        var vm = CreateViewModel(picker);

        await vm.BrowseFolderCommand.ExecuteAsync(null);
        Assert.Equal(TargetSelectionState.Valid, vm.SelectionState);

        await vm.BrowseFolderCommand.ExecuteAsync(null);

        Assert.Equal(TargetSelectionState.Valid, vm.SelectionState);
        Assert.Equal(Path.GetFullPath(_tempRoot), vm.ValidatedTargetPath);
        Assert.Contains("cancelled", vm.TargetStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowseFolder_WhenPickerReturnsError_SetsErrorState()
    {
        var vm = CreateViewModel(new StubFolderPickerService(
            new FolderPickResult(IsCancelled: false, SelectedPath: null, ErrorMessage: "Window handle unavailable")));

        await vm.BrowseFolderCommand.ExecuteAsync(null);

        Assert.Equal(TargetSelectionState.Error, vm.SelectionState);
        Assert.True(vm.HasValidationError);
        Assert.Contains("Window handle unavailable", vm.TargetStatusMessage);
    }

    [Fact]
    public async Task ApplyPathInput_WhenMissingOrInvalid_SetsErrorState_AndClearResetsToEmpty()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));
        vm.PathInput = Path.Combine(_tempRoot, "missing-folder");

        await vm.ApplyPathInputCommand.ExecuteAsync(null);

        Assert.Equal(TargetSelectionState.Error, vm.SelectionState);
        Assert.True(vm.HasValidationError);
        Assert.Null(vm.ValidatedTargetPath);

        vm.ClearTargetCommand.Execute(null);

        Assert.Equal(TargetSelectionState.Empty, vm.SelectionState);
        Assert.True(vm.IsEmptyState);
        Assert.Equal(string.Empty, vm.PathInput);
    }

    [Fact]
    public async Task ApplyPathInput_WhenValidDirectory_SetsValidatedTargetAndAllowsDriveSync()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));
        vm.PathInput = _tempRoot;

        await vm.ApplyPathInputCommand.ExecuteAsync(null);

        Assert.Equal(TargetSelectionState.Valid, vm.SelectionState);
        Assert.True(vm.HasValidatedTarget);
        Assert.Equal(Path.GetFullPath(_tempRoot), vm.ValidatedTargetPath);
    }

    [Fact]
    public void ScanMode_SwitchingBetweenSurfaceAndDeep_UpdatesConfigurationSnapshot()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));

        vm.IsDeepMode = true;
        vm.EnableVisionAnalysis = true;
        var deepSnapshot = vm.BuildConfigurationSnapshot();

        Assert.Equal(ScanMode.Deep, deepSnapshot.Mode);
        Assert.NotEmpty(deepSnapshot.EnabledFamilies);
        Assert.True(deepSnapshot.EnableVisionAnalysis);

        vm.IsSurfaceMode = true;
        var surfaceSnapshot = vm.BuildConfigurationSnapshot();

        Assert.Equal(ScanMode.Surface, surfaceSnapshot.Mode);
        Assert.Empty(surfaceSnapshot.EnabledFamilies);
        Assert.False(surfaceSnapshot.EnableVisionAnalysis);
    }

    [Fact]
    public void Exclusions_AddDuplicateBlankRemoveAndReset_BehavesCorrectly()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));
        var defaultCount = vm.Exclusions.Count;

        // Blank rejected
        vm.NewExclusionPattern = "   ";
        vm.AddCustomExclusionCommand.Execute(null);
        Assert.True(vm.HasExclusionInputError);
        Assert.Equal(defaultCount, vm.Exclusions.Count);

        // Custom added
        vm.NewExclusionPattern = "*.tmp";
        vm.AddCustomExclusionCommand.Execute(null);
        Assert.False(vm.HasExclusionInputError);
        Assert.Equal(defaultCount + 1, vm.Exclusions.Count);
        Assert.Equal(string.Empty, vm.NewExclusionPattern);

        // Duplicate rejected case-insensitively
        vm.NewExclusionPattern = "*.TMP";
        vm.AddCustomExclusionCommand.Execute(null);
        Assert.True(vm.HasExclusionInputError);
        Assert.Equal(defaultCount + 1, vm.Exclusions.Count);

        // Default rule cannot be removed
        var defaultRule = vm.Exclusions.First(r => r.IsDefault);
        vm.RemoveExclusionCommand.Execute(defaultRule);
        Assert.Equal(defaultCount + 1, vm.Exclusions.Count);

        // Custom rule can be removed
        var customRule = vm.Exclusions.Single(r => !r.IsDefault);
        vm.RemoveExclusionCommand.Execute(customRule);
        Assert.Equal(defaultCount, vm.Exclusions.Count);

        // Disabled default rule is restored on Reset
        defaultRule.IsEnabled = false;
        vm.ResetExclusionsCommand.Execute(null);
        Assert.All(vm.Exclusions, r => Assert.True(r.IsEnabled));
    }

    [Fact]
    public void NotifyScanUnavailable_NeverEnablesExecutionAndUpdatesStatus()
    {
        var vm = CreateViewModel(new StubFolderPickerService(new FolderPickResult(true, null)));

        vm.NotifyScanUnavailableCommand.Execute(null);

        Assert.False(vm.CanExecuteScanInCurrentPhase);
        Assert.Contains("Phase 3", vm.ScanAvailabilityMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static ScanSetupViewModel CreateViewModel(IFolderPickerService picker)
    {
        return new ScanSetupViewModel(picker, new DirectoryMetadataService());
    }

    private sealed class StubFolderPickerService(FolderPickResult result) : IFolderPickerService
    {
        public Task<FolderPickResult> PickFolderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(result);
    }

    private sealed class QueueFolderPickerService(params FolderPickResult[] results) : IFolderPickerService
    {
        private readonly Queue<FolderPickResult> _queue = new(results);

        public Task<FolderPickResult> PickFolderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_queue.Dequeue());
    }
}
