using SiftSync.Core.Models;

namespace SiftSync.Core.Services;

/// <summary>
/// Watches a profile's source directory with debouncing so bursts of file changes
/// trigger a single clean rescan/sync notification.
/// </summary>
public sealed class ProfileWatcher : IDisposable
{
    private sealed record WatchContext(
        string SourceRoot,
        List<string> ExcludePatterns,
        bool RespectGitIgnore,
        string? RelativeDestInsideSource,
        ExclusionMatcher Matcher);

    private readonly object _gate = new();
    private readonly int _debounceMs;
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _debounceTimer;
    private volatile WatchContext? _context;
    private bool _disposed;

    public Guid ProfileId { get; }

    public bool IsWatching
    {
        get
        {
            lock (_gate)
            {
                return _watcher?.EnableRaisingEvents == true;
            }
        }
    }

    public event EventHandler<Guid>? ChangesDetected;
    public event EventHandler<string>? WatcherError;

    public ProfileWatcher(Guid profileId, int debounceMs = 450)
    {
        ProfileId = profileId;
        _debounceMs = Math.Max(100, debounceMs);
    }

    public void Start(SyncProfile profile)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopInternal();

            if (!PathNormalizer.TryNormalizeFullPath(profile.SourcePath, out var sourceRoot, out _) ||
                !Directory.Exists(sourceRoot))
            {
                return;
            }

            string? relDestInsideSource = null;
            if (PathNormalizer.TryNormalizeFullPath(profile.DestinationPath, out var destRoot, out _))
            {
                if (PathNormalizer.IsSubPathOf(destRoot, sourceRoot))
                {
                    relDestInsideSource = PathNormalizer.NormalizeRelativePath(
                        Path.GetRelativePath(sourceRoot, destRoot));
                }
                else if (PathNormalizer.TryResolveRealPath(sourceRoot, out var realSource) &&
                         PathNormalizer.TryResolveRealPath(destRoot, out var realDest) &&
                         PathNormalizer.IsSubPathOf(realDest, realSource))
                {
                    relDestInsideSource = PathNormalizer.NormalizeRelativePath(
                        Path.GetRelativePath(realSource, realDest));
                }
            }

            var patternsCopy = new List<string>(profile.ExcludePatterns);
            var matcher = new ExclusionMatcher(
                patternsCopy,
                sourceRoot,
                profile.RespectGitIgnore,
                relDestInsideSource);

            _context = new WatchContext(
                sourceRoot,
                patternsCopy,
                profile.RespectGitIgnore,
                relDestInsideSource,
                matcher);

            try
            {
                _watcher = new FileSystemWatcher(sourceRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName
                                 | NotifyFilters.DirectoryName
                                 | NotifyFilters.LastWrite
                                 | NotifyFilters.Size
                                 | NotifyFilters.CreationTime,
                    InternalBufferSize = 64 * 1024
                };

                _watcher.Changed += OnFsEvent;
                _watcher.Created += OnFsEvent;
                _watcher.Deleted += OnFsEvent;
                _watcher.Renamed += OnRenamedEvent;
                _watcher.Error += OnErrorEvent;
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                StopInternal();
                WatcherError?.Invoke(this, $"ファイル監視の開始に失敗しました: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _context = null;

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFsEvent;
            _watcher.Created -= OnFsEvent;
            _watcher.Deleted -= OnFsEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Error -= OnErrorEvent;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (ShouldIgnoreEvent(e.FullPath))
        {
            return;
        }

        ScheduleDebounce();
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (ShouldIgnoreEvent(e.FullPath) && ShouldIgnoreEvent(e.OldFullPath))
        {
            return;
        }

        ScheduleDebounce();
    }

    private void OnErrorEvent(object sender, ErrorEventArgs e)
    {
        var message = e.GetException()?.Message ?? "不明なエラー";
        WatcherError?.Invoke(this, $"監視イベントバッファ警告（再スキャンを実行します）: {message}");
        ScheduleDebounce();
    }

    private bool ShouldIgnoreEvent(string fullPath)
    {
        var ctx = _context;
        if (ctx is null || string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        try
        {
            if (fullPath.EndsWith(".siftsync.tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var rawRel = Path.GetRelativePath(ctx.SourceRoot, fullPath);
            if (!PathNormalizer.TryNormalizeSafeRelativePath(rawRel, out var rel) || rel == ".")
            {
                return true;
            }

            // Always react to root or subdirectory .gitignore changes (unless inside nested destination)
            if (ctx.RespectGitIgnore &&
                string.Equals(Path.GetFileName(rel), ".gitignore", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(ctx.RelativeDestInsideSource) &&
                    PathNormalizer.IsSameOrDescendantRelative(rel, ctx.RelativeDestInsideSource))
                {
                    return true;
                }

                if (string.Equals(rel, ".gitignore", StringComparison.OrdinalIgnoreCase))
                {
                    var refreshedMatcher = new ExclusionMatcher(
                        ctx.ExcludePatterns,
                        ctx.SourceRoot,
                        ctx.RespectGitIgnore,
                        ctx.RelativeDestInsideSource);

                    lock (_gate)
                    {
                        if (!_disposed && _watcher is not null && ReferenceEquals(_context, ctx))
                        {
                            _context = ctx with { Matcher = refreshedMatcher };
                        }
                    }
                }

                return false;
            }

            if (ctx.Matcher.IsExcluded(rel, isDirectory: Directory.Exists(fullPath), out _))
            {
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private void ScheduleDebounce()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is null)
            {
                return;
            }

            _debounceTimer ??= new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        lock (_gate)
        {
            if (_disposed || _watcher is null)
            {
                return;
            }
        }

        ChangesDetected?.Invoke(this, ProfileId);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopInternal();
        }
    }
}
