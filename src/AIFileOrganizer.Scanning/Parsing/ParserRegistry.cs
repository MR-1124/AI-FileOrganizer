using System.Text.Json;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Selects parsers by content signature (magic bytes / structural header) rather than extension alone,
/// enforces timeouts and byte caps, and ensures ephemeral text is never persisted to SQLite.
/// </summary>
public sealed class ParserRegistry : IDeepInspectionAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IReadOnlyList<IFileContentParser> _parsers;
    private readonly IFileStreamFactory _streamFactory;
    private readonly ExtractionLimits _limits;
    private readonly IEphemeralExtractionConsumer? _ephemeralConsumer;
    private const long MaxVisionImageBytes = 2L * 1024 * 1024;

    public ParserRegistry(
        IEnumerable<IFileContentParser> parsers,
        IFileStreamFactory? streamFactory = null,
        ExtractionLimits? limits = null,
        IEphemeralExtractionConsumer? ephemeralConsumer = null)
    {
        ArgumentNullException.ThrowIfNull(parsers);
        _parsers = parsers.OrderByDescending(p => p.Priority).ToList();
        _streamFactory = streamFactory ?? new DefaultFileStreamFactory();
        _limits = limits ?? new ExtractionLimits();
        _ephemeralConsumer = ephemeralConsumer;
    }

    public async Task<DeepInspectionOutcome> InspectAsync(
        EnumeratedFileCandidate candidate,
        ScanConfiguration configuration,
        CancellationToken cancellationToken)
    {
        byte[]? imageBytes = null;
        string? imageMimeType = null;

        var extraction = await ExtractInternalAsync(candidate, configuration, cancellationToken).ConfigureAwait(false);
        var mergedMeta = new Dictionary<string, string>(extraction.SafeMetadata, StringComparer.OrdinalIgnoreCase);

        if (_ephemeralConsumer is not null
            && (extraction.Status == ExtractionStatus.Success || extraction.Status == ExtractionStatus.Partial))
        {
            try
            {
                if (configuration.EnableVisionAnalysis
                    && extraction.Family == DeepScanFamily.RasterImages
                    && candidate.SizeBytes > 0
                    && candidate.SizeBytes <= MaxVisionImageBytes)
                {
                    (imageBytes, imageMimeType) = await TryReadBoundedImageBytesAsync(candidate, cancellationToken)
                        .ConfigureAwait(false);
                }

                using var handoff = new EphemeralExtractionHandoff(candidate, extraction, imageBytes, imageMimeType);
                var safeTags = await _ephemeralConsumer
                    .ConsumeAsync(handoff, configuration, cancellationToken)
                    .ConfigureAwait(false);

                if (safeTags is not null)
                {
                    foreach (var kv in safeTags)
                    {
                        // Guard against accidental raw-content key injection
                        if (!kv.Key.Contains("text", StringComparison.OrdinalIgnoreCase)
                            && !kv.Key.Contains("image", StringComparison.OrdinalIgnoreCase))
                        {
                            mergedMeta[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            finally
            {
                if (imageBytes is not null)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(imageBytes);
                }
            }
        }

        // Phase 3/4 invariant: EphemeralText and image bytes are discarded via handoff.Dispose() and never persisted.
        string? metadataJson = mergedMeta.Count > 0
            ? JsonSerializer.Serialize(mergedMeta, JsonOptions)
            : null;

        return new DeepInspectionOutcome(
            DetectedFamily: extraction.Family,
            Status: extraction.Status,
            SafeMetadataJson: metadataJson,
            StatusReason: extraction.StatusReason);
    }

    private async Task<(byte[]? Bytes, string? MimeType)> TryReadBoundedImageBytesAsync(
        EnumeratedFileCandidate candidate,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = _streamFactory.OpenRead(candidate.CanonicalPath, 4096);
            if (candidate.SizeBytes > MaxVisionImageBytes)
            {
                return (null, null);
            }

            var buffer = new byte[candidate.SizeBytes];
            int total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }

            if (total != buffer.Length)
            {
                Array.Resize(ref buffer, total);
            }

            var mime = candidate.Extension.ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            return (buffer, mime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Runs bounded sniffing and parser execution, returning ephemeral extraction output for testing or Phase 4+ in-memory consumers.
    /// </summary>
    public async Task<ParserExtractionResult> ExtractForTestingAsync(
        EnumeratedFileCandidate candidate,
        ScanConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        return await ExtractInternalAsync(candidate, configuration, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ParserExtractionResult> ExtractInternalAsync(
        EnumeratedFileCandidate candidate,
        ScanConfiguration configuration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (configuration.Mode != ScanMode.Deep)
        {
            return new ParserExtractionResult(
                null,
                ExtractionStatus.NotRequested,
                null,
                new Dictionary<string, string>(),
                "Surface mode does not read file contents.");
        }

        if (candidate.SizeBytes == 0)
        {
            return new ParserExtractionResult(
                null,
                ExtractionStatus.Unsupported,
                null,
                new Dictionary<string, string>(),
                "Empty (0-byte) file.");
        }

        Stream rawStream;
        try
        {
            rawStream = _streamFactory.OpenRead(candidate.CanonicalPath, _limits.MaxHeaderSniffBytes);
        }
        catch (UnauthorizedAccessException)
        {
            return new ParserExtractionResult(
                null,
                ExtractionStatus.AccessDenied,
                null,
                new Dictionary<string, string>(),
                "Access denied while opening file for content sniffing.");
        }
        catch (IOException ex)
        {
            return new ParserExtractionResult(
                null,
                ExtractionStatus.Error,
                null,
                new Dictionary<string, string>(),
                $"Unable to open file: {ex.Message}");
        }

        await using (rawStream.ConfigureAwait(false))
        {
            var sniffBuffer = new byte[_limits.MaxHeaderSniffBytes];
            int sniffedLength;
            try
            {
                sniffedLength = await ReadUpToAsync(rawStream, sniffBuffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                return new ParserExtractionResult(
                    null, ExtractionStatus.AccessDenied, null, new Dictionary<string, string>(),
                    "Access denied while reading header bytes.");
            }
            catch (IOException ex)
            {
                return new ParserExtractionResult(
                    null, ExtractionStatus.Error, null, new Dictionary<string, string>(),
                    $"Error reading header bytes: {ex.Message}");
            }

            var headerMemory = sniffBuffer.AsMemory(0, sniffedLength);
            var matchedParser = FindMatchingParser(headerMemory.Span, candidate.Extension);

            if (matchedParser is null)
            {
                var hintMatch = _parsers.FirstOrDefault(p => p.HintExtensions.Contains(candidate.Extension));
                var reason = hintMatch is not null
                    ? $"Extension/content mismatch: header does not match expected {hintMatch.Family} signature."
                    : "Unsupported or unrecognized binary format (metadata only).";

                return new ParserExtractionResult(
                    null,
                    ExtractionStatus.Unsupported,
                    null,
                    new Dictionary<string, string>(),
                    reason);
            }

            if (!configuration.EnabledFamilies.Contains(matchedParser.Family))
            {
                return new ParserExtractionResult(
                    matchedParser.Family,
                    ExtractionStatus.NotRequested,
                    null,
                    new Dictionary<string, string>(),
                    $"File family '{matchedParser.Family}' is disabled in scan configuration.");
            }

            if (rawStream.CanSeek)
            {
                rawStream.Seek(0, SeekOrigin.Begin);
            }

            var timeout = matchedParser.Timeout > TimeSpan.Zero
                ? matchedParser.Timeout
                : _limits.DefaultParserTimeout;

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var parserInput = new ParserInput(candidate, rawStream, headerMemory);
            var extractTask = Task.Run(
                () => matchedParser.ExtractAsync(parserInput, _limits, linkedCts.Token),
                CancellationToken.None);

            // Ensure any delayed exception after timeout/cancellation never becomes an unobserved task exception.
            _ = extractTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            try
            {
                var result = await extractTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                var sanitized = string.IsNullOrEmpty(result.EphemeralText)
                    ? null
                    : TextSanitizer.SanitizeAndTruncate(result.EphemeralText, _limits.MaxExtractedChars);

                return result with { EphemeralText = sanitized };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new ParserExtractionResult(
                    matchedParser.Family,
                    ExtractionStatus.Timeout,
                    null,
                    new Dictionary<string, string>(),
                    $"Parser '{matchedParser.ParserId}' exceeded timeout ({timeout.TotalSeconds:0.#}s).");
            }
            catch (UnauthorizedAccessException)
            {
                return new ParserExtractionResult(
                    matchedParser.Family,
                    ExtractionStatus.AccessDenied,
                    null,
                    new Dictionary<string, string>(),
                    "Access denied during extraction.");
            }
            catch (Exception ex)
            {
                return new ParserExtractionResult(
                    matchedParser.Family,
                    ExtractionStatus.Corrupt,
                    null,
                    new Dictionary<string, string>(),
                    $"Parser failure ({ex.GetType().Name}): {ex.Message}");
            }
        }
    }

    private IFileContentParser? FindMatchingParser(ReadOnlySpan<byte> header, string extension)
    {
        foreach (var parser in _parsers)
        {
            if (parser.CanParse(header, extension))
            {
                return parser;
            }
        }

        return null;
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
