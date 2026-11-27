using System.Text.Json;
using System.Text.RegularExpressions;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.AI;

/// <summary>
/// Options controlling read-only proposal generation from scanned inventory + user instructions.
/// Never touches user files or creates directories.
/// </summary>
public sealed record ProposalGenerationOptions(
    Guid SessionId,
    string SourceRootPath,
    string DestinationRootPath,
    string Instruction,
    IReadOnlyList<ScannedFileRecord> ScannedItems,
    IReadOnlyList<ExclusionRule> ActiveExclusions,
    AnalysisRoutingPolicy? RoutingPolicy = null,
    Func<ScannedFileRecord, string, CancellationToken, Task<string?>>? RawModelJsonSuggester = null,
    IDiskCollisionProbe? DiskCollisionProbe = null,
    int MaxPathLength = ProposalPathPolicyValidator.DefaultMaxPathLength);

/// <summary>
/// Advisory planner producing staged, validated, conflict-checked <see cref="OrganizationPlanRecord"/>
/// instances from scan metadata, semantic signals, and user instructions without touching the filesystem.
/// </summary>
public sealed partial class ProposalGenerationService
{
    private readonly RoutedFileAnalysisService? _routedAnalysisService;
    private readonly IOrganizationStore? _organizationStore;

    public ProposalGenerationService(
        RoutedFileAnalysisService? routedAnalysisService = null,
        IOrganizationStore? organizationStore = null)
    {
        _routedAnalysisService = routedAnalysisService;
        _organizationStore = organizationStore;
    }

    public async Task<OrganizationPlanRecord> GeneratePlanAsync(
        ProposalGenerationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.DestinationRootPath))
        {
            throw new ArgumentException("Destination root path cannot be empty.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.Instruction))
        {
            throw new ArgumentException("Organization instruction cannot be empty.", nameof(options));
        }

        // If an earlier plan exists for this session and inventory/instruction changed, mark old plans stale.
        if (_organizationStore is not null)
        {
            await _organizationStore.MarkPlansStaleForSessionAsync(options.SessionId, cancellationToken).ConfigureAwait(false);
        }

        var normalizedDestRoot = Path.GetFullPath(options.DestinationRootPath.Trim());
        var normalizedSourceRoot = Path.GetFullPath(options.SourceRootPath.Trim());
        var planId = Guid.NewGuid();
        var exclusionEvaluator = new ExclusionRuleEvaluator(options.ActiveExclusions);
        var destinationExcluded = exclusionEvaluator.CreateDestinationPredicate();

        // Optional on-demand AI semantic signal enrichment using RoutedFileAnalysisService (metadata-only if no raw text retained).
        // Enforces Phase 6A CloudBatchManifest + CloudBatchConsentToken if a cloud provider is active.
        var enrichedSignals = await TryEnrichMissingSemanticSignalsAsync(options, cancellationToken).ConfigureAwait(false);

        var rawProposals = new List<OrganizationProposal>(options.ScannedItems.Count);
        foreach (var item in options.ScannedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var proposal = await BuildSingleProposalAsync(
                planId,
                normalizedDestRoot,
                options,
                item,
                enrichedSignals.TryGetValue(item.ItemId, out var freshSignal) ? freshSignal : null,
                destinationExcluded,
                cancellationToken).ConfigureAwait(false);

            rawProposals.Add(proposal);
        }

        // Run deterministic non-destructive conflict analysis across all generated rows.
        var conflictService = new ConflictAnalysisService(options.DiskCollisionProbe);
        var analyzedProposals = conflictService.AnalyzeConflicts(
            rawProposals,
            destinationExcluded,
            options.MaxPathLength);

        var inventoryFingerprint = OrganizationPlanRecord.ComputeInventoryFingerprint(
            options.SessionId,
            normalizedSourceRoot,
            normalizedDestRoot,
            options.Instruction,
            options.ScannedItems);

        var plan = new OrganizationPlanRecord(
            PlanId: planId,
            SessionId: options.SessionId,
            SourceRootPath: normalizedSourceRoot,
            DestinationRootPath: normalizedDestRoot,
            Instruction: options.Instruction.Trim(),
            InventoryFingerprint: inventoryFingerprint,
            IsStale: false,
            CreatedUtc: DateTimeOffset.UtcNow,
            Proposals: analyzedProposals);

        if (_organizationStore is not null)
        {
            await _organizationStore.SavePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        }

        return plan;
    }

    private async Task<Dictionary<Guid, FileSemanticSignal>> TryEnrichMissingSemanticSignalsAsync(
        ProposalGenerationOptions options,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, FileSemanticSignal>();
        var policy = options.RoutingPolicy;

        if (_routedAnalysisService is null || policy is null || !policy.IsAnalysisEnabled)
        {
            return result;
        }

        var itemsNeedingAi = options.ScannedItems
            .Where(item => !HasPersistedSemanticCategory(item) && !IsLowEvidenceStatus(item))
            .ToList();

        if (itemsNeedingAi.Count == 0)
        {
            return result;
        }

        // Build ephemeral metadata-only inputs strictly for items missing semantic signals.
        // If cloud is selected, RoutedFileAnalysisService validates ApprovedManifest item-by-item against DisclosedScope & ConsentToken!
        var inputs = new List<EphemeralAnalysisInput>(itemsNeedingAi.Count);
        foreach (var item in itemsNeedingAi)
        {
            inputs.Add(new EphemeralAnalysisInput(
                correlationId: item.ItemId,
                leafFileName: item.FileName,
                extension: item.Extension,
                sizeBytes: item.SizeBytes,
                modifiedUtc: item.ModifiedUtc,
                detectedFamily: item.DetectedFamily,
                safeMetadata: ParseSafeMetadataDictionary(item.SafeMetadataJson),
                ephemeralTextExcerpt: null,
                ownedImageBytes: null,
                imageMimeType: null));
        }

        var responses = await _routedAnalysisService
            .AnalyzeBatchAsync(inputs, policy, cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < itemsNeedingAi.Count && i < responses.Count; i++)
        {
            if (responses[i].IsSuccess && responses[i].Signal is { } sig)
            {
                result[itemsNeedingAi[i].ItemId] = sig;
            }
        }

        return result;
    }

    private static async Task<OrganizationProposal> BuildSingleProposalAsync(
        Guid planId,
        string normalizedDestRoot,
        ProposalGenerationOptions options,
        ScannedFileRecord item,
        FileSemanticSignal? enrichedSignal,
        Func<string, string, bool> destinationExcluded,
        CancellationToken cancellationToken)
    {
        var sourceSnapshot = SourceDriftFingerprint.FromScannedFile(item);

        // 1. Optional untrusted AI proposal override hook (used for model proposal testing / custom model adapters).
        if (options.RawModelJsonSuggester is not null)
        {
            var rawJson = await options.RawModelJsonSuggester(item, options.Instruction, cancellationToken).ConfigureAwait(false);
            var parsed = ProposalAiResponseValidator.ParseUntrustedJson(rawJson);

            if (!parsed.IsValidSchema)
            {
                return CreateBlockedOrAbstainedProposal(
                    planId, normalizedDestRoot, item, sourceSnapshot,
                    ProposalValidationStatus.InvalidPath,
                    ProposalConfidence.Abstain,
                    isAbstained: true,
                    reasonSummary: parsed.ReasonSummary,
                    evidenceSummary: "Untrusted AI JSON validation failed",
                    validationOrAbstainMessage: parsed.SchemaRejectionReason ?? parsed.ReasonSummary);
            }

            if (parsed.IsAbstained || parsed.Action == ProposalAction.NoChange || parsed.Confidence == ProposalConfidence.Abstain)
            {
                return CreateBlockedOrAbstainedProposal(
                    planId, normalizedDestRoot, item, sourceSnapshot,
                    ProposalValidationStatus.Abstained,
                    parsed.Confidence,
                    isAbstained: true,
                    reasonSummary: parsed.ReasonSummary,
                    evidenceSummary: "AI Model Abstention",
                    validationOrAbstainMessage: parsed.AbstentionReason ?? parsed.ReasonSummary);
            }

            return ValidateAndStageCandidate(
                planId, normalizedDestRoot, item, sourceSnapshot,
                parsed.RelativeDestinationPath,
                parsed.ReasonSummary,
                "AI Proposal Suggestion",
                parsed.Confidence,
                destinationExcluded,
                options.MaxPathLength);
        }

        // 2. Safety & ambiguity abstention for corrupt, encrypted, access-denied, or zero-evidence unknown binary files.
        if (IsLowEvidenceStatus(item))
        {
            return CreateBlockedOrAbstainedProposal(
                planId, normalizedDestRoot, item, sourceSnapshot,
                ProposalValidationStatus.Abstained,
                ProposalConfidence.Abstain,
                isAbstained: true,
                reasonSummary: $"Abstained: extraction status is {item.ExtractionStatus}. Keeping in place.",
                evidenceSummary: $"Scan metadata ({item.ExtractionStatus})",
                validationOrAbstainMessage: item.StatusReason ?? $"Extraction status {item.ExtractionStatus} provides insufficient safe evidence.");
        }

        var safeMeta = ParseSafeMetadataDictionary(item.SafeMetadataJson);
        var (candidateRelativePath, reason, evidence, confidence) = DeriveDeterministicSuggestion(
            item,
            safeMeta,
            enrichedSignal,
            options.Instruction);

        if (candidateRelativePath is null || confidence == ProposalConfidence.Abstain)
        {
            return CreateBlockedOrAbstainedProposal(
                planId, normalizedDestRoot, item, sourceSnapshot,
                ProposalValidationStatus.Abstained,
                ProposalConfidence.Abstain,
                isAbstained: true,
                reasonSummary: reason,
                evidenceSummary: evidence,
                validationOrAbstainMessage: reason);
        }

        return ValidateAndStageCandidate(
            planId, normalizedDestRoot, item, sourceSnapshot,
            candidateRelativePath,
            reason,
            evidence,
            confidence,
            destinationExcluded,
            options.MaxPathLength);
    }

    private static OrganizationProposal ValidateAndStageCandidate(
        Guid planId,
        string normalizedDestRoot,
        ScannedFileRecord item,
        SourceDriftFingerprint sourceSnapshot,
        string? rawCandidatePath,
        string reasonSummary,
        string evidenceSummary,
        ProposalConfidence confidence,
        Func<string, string, bool> destinationExcluded,
        int maxPathLength)
    {
        var validation = ProposalPathPolicyValidator.ValidateProposedPath(
            item.CanonicalPath,
            normalizedDestRoot,
            rawCandidatePath,
            destinationExcluded,
            maxPathLength);

        if (!validation.IsValid)
        {
            return new OrganizationProposal(
                ProposalId: Guid.NewGuid(),
                PlanId: planId,
                SessionId: item.SessionId,
                SourceItemId: item.ItemId,
                SourceCanonicalPath: item.CanonicalPath,
                SourceRelativePath: item.RelativePath,
                SourceFileName: item.FileName,
                FileFamily: item.DetectedFamily,
                DestinationRootPath: normalizedDestRoot,
                ProposedDestinationPath: rawCandidatePath,
                Action: ProposalAction.NoChange,
                ReasonSummary: reasonSummary,
                EvidenceSummary: evidenceSummary,
                Confidence: confidence,
                IsAbstained: false,
                AbstentionReason: null,
                ValidationStatus: validation.Status,
                ValidationMessage: validation.Message,
                ConflictKind: ConflictKind.None,
                ConflictMessage: null,
                ConflictResolution: ConflictResolutionChoice.None,
                EffectiveDestinationPath: null,
                IsSelected: false,
                IsUserEdited: false,
                IsStale: false,
                IsCrossVolume: false,
                SourceSnapshot: sourceSnapshot);
        }

        var isActionable = validation.ComputedAction != ProposalAction.NoChange;

        return new OrganizationProposal(
            ProposalId: Guid.NewGuid(),
            PlanId: planId,
            SessionId: item.SessionId,
            SourceItemId: item.ItemId,
            SourceCanonicalPath: item.CanonicalPath,
            SourceRelativePath: item.RelativePath,
            SourceFileName: item.FileName,
            FileFamily: item.DetectedFamily,
            DestinationRootPath: normalizedDestRoot,
            ProposedDestinationPath: validation.NormalizedDestinationPath,
            Action: validation.ComputedAction,
            ReasonSummary: reasonSummary,
            EvidenceSummary: evidenceSummary,
            Confidence: confidence,
            IsAbstained: false,
            AbstentionReason: null,
            ValidationStatus: ProposalValidationStatus.Valid,
            ValidationMessage: validation.Message,
            ConflictKind: ConflictKind.None,
            ConflictMessage: null,
            ConflictResolution: ConflictResolutionChoice.None,
            EffectiveDestinationPath: isActionable ? validation.NormalizedDestinationPath : null,
            IsSelected: isActionable && confidence >= ProposalConfidence.Medium,
            IsUserEdited: false,
            IsStale: false,
            IsCrossVolume: validation.IsCrossVolume,
            SourceSnapshot: sourceSnapshot);
    }

    private static OrganizationProposal CreateBlockedOrAbstainedProposal(
        Guid planId,
        string normalizedDestRoot,
        ScannedFileRecord item,
        SourceDriftFingerprint sourceSnapshot,
        ProposalValidationStatus status,
        ProposalConfidence confidence,
        bool isAbstained,
        string reasonSummary,
        string evidenceSummary,
        string validationOrAbstainMessage) =>
        new(
            ProposalId: Guid.NewGuid(),
            PlanId: planId,
            SessionId: item.SessionId,
            SourceItemId: item.ItemId,
            SourceCanonicalPath: item.CanonicalPath,
            SourceRelativePath: item.RelativePath,
            SourceFileName: item.FileName,
            FileFamily: item.DetectedFamily,
            DestinationRootPath: normalizedDestRoot,
            ProposedDestinationPath: null,
            Action: ProposalAction.NoChange,
            ReasonSummary: reasonSummary,
            EvidenceSummary: evidenceSummary,
            Confidence: confidence,
            IsAbstained: isAbstained,
            AbstentionReason: isAbstained ? validationOrAbstainMessage : null,
            ValidationStatus: status,
            ValidationMessage: validationOrAbstainMessage,
            ConflictKind: ConflictKind.None,
            ConflictMessage: null,
            ConflictResolution: ConflictResolutionChoice.None,
            EffectiveDestinationPath: null,
            IsSelected: false,
            IsUserEdited: false,
            IsStale: false,
            IsCrossVolume: false,
            SourceSnapshot: sourceSnapshot);

    private static (string? RelativePath, string Reason, string Evidence, ProposalConfidence Confidence) DeriveDeterministicSuggestion(
        ScannedFileRecord item,
        IReadOnlyDictionary<string, string> meta,
        FileSemanticSignal? enrichedSignal,
        string instruction)
    {
        var lowerInstruction = instruction.ToLowerInvariant();
        var aiCategory = enrichedSignal?.DetectedCategory ?? (meta.TryGetValue("ai_category", out var c) ? c : null);
        var aiAbstained = enrichedSignal?.IsAbstained ?? (meta.TryGetValue("ai_abstained", out var a) && string.Equals(a, "true", StringComparison.OrdinalIgnoreCase));
        var aiConfidence = enrichedSignal is not null
            ? (ProposalConfidence)(int)enrichedSignal.Confidence
            : (meta.TryGetValue("ai_confidence", out var confStr) && Enum.TryParse<ProposalConfidence>(confStr, true, out var parsedConf)
                ? parsedConf
                : ProposalConfidence.Medium);

        if (aiAbstained)
        {
            return (null, "Abstained: prior AI analysis flagged uncertain evidence.", "Semantic Signal (Abstained)", ProposalConfidence.Abstain);
        }

        if (item.DetectedFamily is null && string.IsNullOrWhiteSpace(aiCategory) && string.IsNullOrWhiteSpace(item.Extension))
        {
            return (null, "Abstained: unsupported file without extension or semantic classification.", "Metadata only (Unknown type)", ProposalConfidence.Abstain);
        }

        var safeLeaf = SanitizeLeafName(item.FileName);
        var year = item.ModifiedUtc.Year.ToString("D4");
        var yearMonth = item.ModifiedUtc.ToString("yyyy-MM");

        var wantsDate = lowerInstruction.Contains("year") || lowerInstruction.Contains("date") || lowerInstruction.Contains("month");
        var wantsRenameDatePrefix = lowerInstruction.Contains("yyyy-mm-dd") || lowerInstruction.Contains("normalize filename");
        var wantsFinance = lowerInstruction.Contains("invoice") || lowerInstruction.Contains("receipt") || lowerInstruction.Contains("tax") || lowerInstruction.Contains("finance");

        var targetName = wantsRenameDatePrefix && !StartsWithIsoDateRegex().IsMatch(safeLeaf)
            ? $"{item.ModifiedUtc:yyyy-MM-dd}_{safeLeaf}"
            : safeLeaf;

        // 1. Semantic AI category present
        if (!string.IsNullOrWhiteSpace(aiCategory))
        {
            var folderCat = SanitizeFolderSegment(aiCategory);
            var folder = wantsDate ? Path.Combine(folderCat, year) : folderCat;
            return (
                Path.Combine(folder, targetName),
                $"Grouped under '{folder.Replace('\\', '/')}' based on semantic category '{folderCat}'.",
                $"Semantic Signal ({aiCategory}, {aiConfidence})",
                aiConfidence == ProposalConfidence.Abstain ? ProposalConfidence.Medium : aiConfidence);
        }

        // 2. Finance / invoice / receipt filename hints
        var lowerName = item.FileName.ToLowerInvariant();
        if (wantsFinance && (lowerName.Contains("invoice") || lowerName.Contains("receipt") || lowerName.Contains("tax")))
        {
            var sub = lowerName.Contains("tax") ? "Tax" : (lowerName.Contains("receipt") ? "Receipts" : "Invoices");
            var folder = wantsDate ? Path.Combine("Finance", sub, year) : Path.Combine("Finance", sub);
            return (
                Path.Combine(folder, targetName),
                $"Matched finance keyword in filename and grouped into '{folder.Replace('\\', '/')}'.",
                "Filename + Modified Date + Instruction",
                ProposalConfidence.High);
        }

        // 3. Recognized family deterministic folder grouping
        var familyFolder = item.DetectedFamily switch
        {
            DeepScanFamily.PdfDocuments or DeepScanFamily.OfficeOpenXml => "Documents",
            DeepScanFamily.PlainAndStructuredText => "TextAndCode",
            DeepScanFamily.RasterImages => wantsDate ? Path.Combine("Media", "Images", yearMonth) : Path.Combine("Media", "Images"),
            DeepScanFamily.AudioAndVideoMetadata => wantsDate ? Path.Combine("Media", "AudioVideo", year) : Path.Combine("Media", "AudioVideo"),
            DeepScanFamily.ZipManifests => "Archives",
            _ => null
        };

        if (familyFolder is null)
        {
            return (null, "Abstained: unsupported or uncategorized file type. Leaving in place.", "Metadata only (Unsupported family)", ProposalConfidence.Abstain);
        }

        if (wantsDate && item.DetectedFamily != DeepScanFamily.RasterImages && item.DetectedFamily != DeepScanFamily.AudioAndVideoMetadata)
        {
            familyFolder = Path.Combine(familyFolder, year);
        }

        return (
            Path.Combine(familyFolder, targetName),
            $"Grouped by file family ({item.DetectedFamily}) into '{familyFolder.Replace('\\', '/')}'.",
            $"File family ({item.DetectedFamily}) + Modified ({year})",
            ProposalConfidence.Medium);
    }

    private static bool IsLowEvidenceStatus(ScannedFileRecord item) =>
        item.ExtractionStatus is ExtractionStatus.Corrupt or ExtractionStatus.Encrypted or ExtractionStatus.AccessDenied or ExtractionStatus.Error;

    private static bool HasPersistedSemanticCategory(ScannedFileRecord item)
    {
        var dict = ParseSafeMetadataDictionary(item.SafeMetadataJson);
        return dict.ContainsKey("ai_category") || dict.ContainsKey("ai_abstained");
    }

    private static IReadOnlyDictionary<string, string> ParseSafeMetadataDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static string SanitizeFolderSegment(string raw)
    {
        var cleaned = SemanticSignalValidator.SanitizeText(raw, 48)
            .Replace('\\', '_')
            .Replace('/', '_')
            .Trim('.', ' ');

        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            cleaned = cleaned.Replace(ch, '_');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? "Uncategorized" : cleaned;
    }

    private static string SanitizeLeafName(string fileName) => fileName;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}_")]
    private static partial Regex StartsWithIsoDateRegex();
}
