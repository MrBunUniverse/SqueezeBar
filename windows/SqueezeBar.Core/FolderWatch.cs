using System.Collections.Concurrent;

namespace SqueezeBar.Core;

/// <summary>Auto-squeeze watch folder: new media files that appear in the folder are compressed once fully written.</summary>
public sealed class FolderWatch : IDisposable
{
    readonly object _gate = new();
    FileSystemWatcher? _watcher;
    CancellationTokenSource? _cts;
    readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public void Start(string folder, Func<string> suffix, Action<string> onNewFile)
    {
        Stop();
        if (!Directory.Exists(folder)) return;

        CancellationToken token;
        FileSystemWatcher watcher;
        lock (_gate)
        {
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName,
                InternalBufferSize = 65536,
            };
            _watcher = watcher;
        }

        void Handle(string path)
        {
            if (token.IsCancellationRequested) return;
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name) || name.StartsWith('.')) return;

            var sfx = suffix();
            var stem = Path.GetFileNameWithoutExtension(name);
            // Our own outputs land here too; match against stem (not extension) so suffix "mp" never skips .mp4.
            if (!string.IsNullOrEmpty(sfx) && stem.Contains(sfx, StringComparison.OrdinalIgnoreCase)) return;
            if (MediaTypes.Classify(path) == MediaType.Unsupported) return;

            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch { return; }

            // Deduplicate rapid Created + Renamed bursts for the same file.
            if (!_inFlight.TryAdd(fullPath, 0)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (await WaitUntilStableAsync(fullPath, token) && !token.IsCancellationRequested)
                        onNewFile(fullPath);
                }
                catch { }
                finally
                {
                    _inFlight.TryRemove(fullPath, out _);
                }
            }, token);
        }

        // Subscribe before enabling events so initial arrivals aren't missed.
        watcher.Created += (_, e) => Handle(e.FullPath);
        watcher.Renamed += (_, e) => Handle(e.FullPath);
        watcher.Error += (_, _) => { /* buffer overflow or watcher error; stay alive without crashing */ };
        watcher.EnableRaisingEvents = true;
    }

    public void Stop()
    {
        FileSystemWatcher? watcher;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
            cts = _cts;
            _cts = null;
        }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        watcher?.Dispose();
        _inFlight.Clear();
    }

    public void Dispose() => Stop();

    /// <summary>Waits until the size stops changing and the file can be opened (copy finished). Gives up after ~2 minutes.</summary>
    static async Task<bool> WaitUntilStableAsync(string path, CancellationToken cancel)
    {
        long last = -1;
        for (int i = 0; i < 120; i++)
        {
            try { await Task.Delay(1000, cancel); }
            catch (OperationCanceledException) { return false; }

            try
            {
                long size = new FileInfo(path).Length;
                if (size == last && size > 0)
                {
                    using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return true;
                }
                last = size;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (UnauthorizedAccessException) { } // transient AV/copy lock; retry
            catch (IOException) { } // still locked by the writer
        }
        return false;
    }
}
