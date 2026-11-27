using System.Text;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Sanitizes untrusted extracted document strings by removing dangerous control/bidi characters
/// and enforcing strict character length caps.
/// </summary>
public static class TextSanitizer
{
    public static string SanitizeAndTruncate(string? rawText, int maxChars)
    {
        if (string.IsNullOrEmpty(rawText) || maxChars <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(rawText.Length, maxChars));
        foreach (var ch in rawText)
        {
            if (builder.Length >= maxChars)
            {
                break;
            }

            if (IsDisallowedControlChar(ch))
            {
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString().Trim();
    }

    private static bool IsDisallowedControlChar(char ch)
    {
        if (ch is '\r' or '\n' or '\t')
        {
            return false;
        }

        if (ch < 0x20 || ch == 0x7F)
        {
            return true;
        }

        // C1 controls
        if (ch is >= '\u0080' and <= '\u009F')
        {
            return true;
        }

        // Unicode bidirectional override / isolate characters
        if (ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
        {
            return true;
        }

        return false;
    }
}

/// <summary>
/// Wraps a read-only stream to enforce a maximum readable byte budget and cooperative cancellation
/// on both synchronous and asynchronous reads.
/// </summary>
public sealed class BoundedCancellationStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxReadableBytes;
    private readonly CancellationToken _cancellationToken;
    private long _totalReadBytes;

    public BoundedCancellationStream(Stream inner, long maxReadableBytes, CancellationToken cancellationToken)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _maxReadableBytes = maxReadableBytes;
        _cancellationToken = cancellationToken;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => Math.Min(_inner.Length, _maxReadableBytes);

    public override long Position
    {
        get => _inner.Position;
        set
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (value < 0 || value > _maxReadableBytes)
            {
                throw new InvalidDataException($"Stream seek position {value} exceeds allowed limit {_maxReadableBytes}.");
            }
            _inner.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var allowed = ComputeAllowedReadCount(count);
        if (allowed == 0)
        {
            return 0;
        }

        var read = _inner.Read(buffer, offset, allowed);
        _totalReadBytes += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();

        var allowed = ComputeAllowedReadCount(buffer.Length);
        if (allowed == 0)
        {
            return 0;
        }

        var read = await _inner.ReadAsync(buffer[..allowed], linked.Token).ConfigureAwait(false);
        _totalReadBytes += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _inner.Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0 || target > _maxReadableBytes)
        {
            throw new InvalidDataException($"Stream seek position {target} exceeds allowed limit {_maxReadableBytes}.");
        }

        return _inner.Seek(target, SeekOrigin.Begin);
    }

    public override void Flush() => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }

    private int ComputeAllowedReadCount(int requested)
    {
        var remainingByPosition = _maxReadableBytes - _inner.Position;
        var remainingByBudget = (_maxReadableBytes * 4L) - _totalReadBytes; // Guard against seek-loop amplification
        var remaining = Math.Min(remainingByPosition, remainingByBudget);
        if (remaining <= 0)
        {
            return 0;
        }

        return (int)Math.Min(requested, remaining);
    }
}
