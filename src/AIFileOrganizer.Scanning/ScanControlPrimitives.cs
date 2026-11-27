using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Scanning;

/// <summary>
/// Cooperative in-session pause/resume gate.
/// Ensures workers pause cleanly between items without losing or duplicating queued candidates.
/// </summary>
public sealed class ScanPauseController : IScanPauseController
{
    private readonly object _sync = new();
    private TaskCompletionSource<bool> _resumeTcs = CreateCompletedSource();
    private volatile bool _isPaused;

    public bool IsPaused => _isPaused;

    public void Pause()
    {
        lock (_sync)
        {
            if (_isPaused)
            {
                return;
            }

            _isPaused = true;
            _resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (!_isPaused)
            {
                return;
            }

            _isPaused = false;
            _resumeTcs.TrySetResult(true);
        }
    }

    public Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_sync)
        {
            if (!_isPaused)
            {
                return Task.CompletedTask;
            }

            waitTask = _resumeTcs.Task;
        }

        return waitTask.WaitAsync(cancellationToken);
    }

    private static TaskCompletionSource<bool> CreateCompletedSource()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(true);
        return tcs;
    }
}

/// <summary>
/// Default read-only file stream opener used strictly by Deep scan parsers (never by Surface scan).
/// </summary>
public sealed class DefaultFileStreamFactory : IFileStreamFactory
{
    public Stream OpenRead(string canonicalPath, int bufferSize = 4096)
    {
        return new FileStream(
            canonicalPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufferSize,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
    }
}
