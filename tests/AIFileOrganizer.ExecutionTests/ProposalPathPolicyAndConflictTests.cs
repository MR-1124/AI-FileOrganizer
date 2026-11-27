using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.ExecutionTests;

public sealed class ProposalPathPolicyAndConflictTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _destRoot;

    public ProposalPathPolicyAndConflictTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p6-policy-{Guid.NewGuid():N}");
        _destRoot = Path.Combine(_tempRoot, "Sorted");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_destRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"..\Outside\secret.txt", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Sub\..\..\Escape.txt", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts", ProposalValidationStatus.OutOfScope)]
    [InlineData(@"D:\AnotherFolder\doc.txt", ProposalValidationStatus.OutOfScope)]
    [InlineData(@"\\fileserver\public\dump.txt", ProposalValidationStatus.OutOfScope)]
    [InlineData(@"CON.txt", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"NUL", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Docs\LPT1.pdf", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Docs\bad<name>.txt", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Docs\trailingdot.", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Docs\trailingspace ", ProposalValidationStatus.InvalidPath)]
    [InlineData(@"Docs.\file.txt", ProposalValidationStatus.InvalidPath)]
    public void PathPolicy_RejectsTraversalEscapesReservedInvalidAndTrailingSyntax(
        string rawCandidate,
        ProposalValidationStatus expectedStatus)
    {
        var source = Path.Combine(_tempRoot, "source.txt");
        var res = ProposalPathPolicyValidator.ValidateProposedPath(source, _destRoot, rawCandidate);

        Assert.False(res.IsValid);
        Assert.Equal(expectedStatus, res.Status);
    }

    [Fact]
    public void PathPolicy_RejectsUncShareEscape_LongPaths_Exclusions_AndSourceAliasing()
    {
        // Sibling prefix trap: C:\Temp\Sorted2 must NOT match C:\Temp\Sorted
        var siblingEscape = Path.Combine(_tempRoot, "Sorted2", "file.txt");
        var rSibling = ProposalPathPolicyValidator.ValidateProposedPath(Path.Combine(_tempRoot, "a.txt"), _destRoot, siblingEscape);
        Assert.Equal(ProposalValidationStatus.OutOfScope, rSibling.Status);

        // UNC share escape when root itself is a UNC share
        var uncEscape = ProposalPathPolicyValidator.ValidateProposedPath(
            @"\\nas\share\a.txt",
            @"\\nas\share\Sorted",
            @"\\nas\othershare\a.txt");
        Assert.Equal(ProposalValidationStatus.OutOfScope, uncEscape.Status);

        // Drive-root containment allows subfolder under drive root
        var driveValid = ProposalPathPolicyValidator.ValidateProposedPath(
            @"D:\Unsorted\a.txt",
            @"D:\",
            @"Finance\2026\a.txt");
        Assert.True(driveValid.IsValid);

        // Long path (> 260 chars)
        var veryLongSub = new string('a', 260);
        var rLong = ProposalPathPolicyValidator.ValidateProposedPath(
            Path.Combine(_tempRoot, "a.txt"),
            _destRoot,
            Path.Combine(veryLongSub, "file.txt"),
            maxPathLength: 260);
        Assert.False(rLong.IsValid);
        Assert.Equal(ProposalValidationStatus.PathTooLong, rLong.Status);

        // Excluded destination
        var excl = new ExclusionRuleEvaluator(DefaultConfigurationCatalog.CreateDefaultExclusions());
        var rExcl = ProposalPathPolicyValidator.ValidateProposedPath(
            Path.Combine(_tempRoot, "a.txt"),
            _destRoot,
            Path.Combine(".git", "config"),
            excl.CreateDestinationPredicate());
        Assert.Equal(ProposalValidationStatus.ExcludedDestination, rExcl.Status);

        // Source/destination aliasing
        var srcInDest = Path.Combine(_destRoot, "Docs", "report.pdf");
        var rAlias = ProposalPathPolicyValidator.ValidateProposedPath(
            srcInDest,
            _destRoot,
            Path.Combine("Docs", "REPORT.pdf"));
        Assert.False(rAlias.IsValid);
        Assert.Equal(ProposalValidationStatus.AliasedToSource, rAlias.Status);
    }

    [Fact]
    public void ConflictDetection_DetectsExistingCaseOnlyInternalAndCycles_WithZeroOverwriteOption()
    {
        // Prove overwrite and delete enums do not exist anywhere in v1 contracts
        Assert.False(Enum.IsDefined(typeof(ConflictResolutionChoice), "Overwrite"));
        Assert.False(Enum.IsDefined(typeof(ProposalAction), "Delete"));
        Assert.False(Enum.IsDefined(typeof(ProposalAction), "Overwrite"));

        var existingFile = Path.Combine(_destRoot, "existing.txt");
        var existingLower = Path.Combine(_destRoot, "receipt.pdf");
        File.WriteAllText(existingFile, "existing");
        File.WriteAllText(existingLower, "lower");

        var planId = Guid.NewGuid();
        var s1 = Path.Combine(_tempRoot, "s1.txt");
        var s2 = Path.Combine(_tempRoot, "s2.pdf");
        var s3 = Path.Combine(_tempRoot, "s3.txt");
        var s4 = Path.Combine(_tempRoot, "s4.txt");
        var cycA = Path.Combine(_destRoot, "cycA.txt");
        var cycB = Path.Combine(_destRoot, "cycB.txt");

        var proposals = new[]
        {
            MakeProposal(planId, s1, existingFile, ProposalAction.Move),
            MakeProposal(planId, s2, Path.Combine(_destRoot, "RECEIPT.pdf"), ProposalAction.Move),
            MakeProposal(planId, s3, Path.Combine(_destRoot, "shared.txt"), ProposalAction.Move),
            MakeProposal(planId, s4, Path.Combine(_destRoot, "SHARED.txt"), ProposalAction.Move),
            MakeProposal(planId, cycA, cycB, ProposalAction.Rename),
            MakeProposal(planId, cycB, cycA, ProposalAction.Rename)
        };

        var conflicts = new ConflictAnalysisService().AnalyzeConflicts(proposals);

        Assert.Equal(ConflictKind.ExistingDestination, conflicts[0].ConflictKind);
        Assert.Equal(ConflictKind.CaseOnlyCollision, conflicts[1].ConflictKind);
        Assert.Equal(ConflictKind.BatchInternalCollision, conflicts[2].ConflictKind);
        Assert.Equal(ConflictKind.BatchInternalCollision, conflicts[3].ConflictKind);
        Assert.Equal(ConflictKind.RenameCycle, conflicts[4].ConflictKind);
        Assert.Equal(ConflictKind.RenameCycle, conflicts[5].ConflictKind);

        // Unresolved conflicts must block approval
        var plan = new OrganizationPlanRecord(planId, Guid.NewGuid(), _tempRoot, _destRoot, "Organize", "fp", false, DateTimeOffset.UtcNow, conflicts);
        var blocked = ApprovalPlanBuilder.BuildImmutablePlan(plan, conflicts, out var reason);
        Assert.Null(blocked);
        Assert.Contains("conflict", reason, StringComparison.OrdinalIgnoreCase);

        // Resolve via Skip and KeepBoth
        var resolvedInput = new[]
        {
            conflicts[0] with { ConflictResolution = ConflictResolutionChoice.KeepBoth },
            conflicts[1] with { ConflictResolution = ConflictResolutionChoice.Skip },
            conflicts[2] with { ConflictResolution = ConflictResolutionChoice.KeepBoth },
            conflicts[3] with { ConflictResolution = ConflictResolutionChoice.KeepBoth },
            conflicts[4] with { ConflictResolution = ConflictResolutionChoice.Skip },
            conflicts[5] with { ConflictResolution = ConflictResolutionChoice.Skip }
        };

        var resolved = new ConflictAnalysisService().AnalyzeConflicts(resolvedInput);

        Assert.Equal(Path.Combine(_destRoot, "existing (1).txt"), resolved[0].EffectiveDestinationPath);
        Assert.False(resolved[1].IsSelected); // Skipped
        Assert.Equal(Path.Combine(_destRoot, "shared (1).txt"), resolved[2].EffectiveDestinationPath);
        Assert.Equal(Path.Combine(_destRoot, "SHARED (2).txt"), resolved[3].EffectiveDestinationPath);

        var approved = ApprovalPlanBuilder.BuildImmutablePlan(plan, resolved, out var okReason);
        Assert.NotNull(approved);
        Assert.Null(okReason);
        Assert.True(ApprovalPlanBuilder.VerifyDigest(approved!));

        // Tampering with destination in immutable snapshot breaks PlanDigest check
        var tampered = approved! with
        {
            Items = [approved.Items[0] with { DestinationPath = Path.Combine(_destRoot, "tampered.txt") }, .. approved.Items.Skip(1)]
        };
        Assert.False(ApprovalPlanBuilder.VerifyDigest(tampered));

        // Stale plan blocks approval
        var stalePlan = plan with { IsStale = true };
        Assert.Null(ApprovalPlanBuilder.BuildImmutablePlan(stalePlan, resolved, out _));
    }

    private OrganizationProposal MakeProposal(Guid planId, string src, string dest, ProposalAction action) =>
        new(
            Guid.NewGuid(), planId, Guid.NewGuid(), Guid.NewGuid(),
            src, Path.GetRelativePath(_tempRoot, src), Path.GetFileName(src),
            DeepScanFamily.PlainAndStructuredText, _destRoot, dest, action,
            "Test rationale", "Metadata", ProposalConfidence.High, false, null,
            ProposalValidationStatus.Valid, "Valid", ConflictKind.None, null, ConflictResolutionChoice.None,
            dest, IsSelected: true, IsUserEdited: false, IsStale: false, IsCrossVolume: false,
            new SourceDriftFingerprint(10, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, FileAttributes.Normal, false));
}
