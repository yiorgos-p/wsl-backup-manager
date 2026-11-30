using WslBackupManager.Core.Offsite;

namespace WslBackupManager.Core.Fakes;

/// <summary>
/// An off-site destination in memory, for tests and demo mode. Can be made to fail: <see cref="FailWritesAfter"/> cuts the next
/// write short after that many bytes (an interrupted upload), <see cref="CorruptWrites"/> flips a bit in what is stored
/// (damage on the way), <see cref="Offline"/> refuses everything.
/// </summary>
public sealed class MemoryOffsiteStore : IOffsiteStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _times = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal) { "" };

    public string Description { get; init; } = "folder (memory)";

    public bool Offline { get; set; }

    /// <summary>The next write stops, and fails, once this many bytes have been written to it (then this resets).</summary>
    public long? FailWritesAfter { get; set; }

    /// <summary>The next write stores one byte wrong (then this resets).</summary>
    public bool CorruptWrites { get; set; }

    /// <summary>The offset each write was opened at (0: from the start).</summary>
    public List<long> WriteOffsets { get; } = [];

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public IReadOnlyDictionary<string, byte[]> Files
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, byte[]>(_files);
        }
    }

    public List<string> Calls { get; } = [];

    public void Put(string path, byte[] content, DateTimeOffset? at = null)
    {
        lock (_gate)
        {
            _files[path] = content;
            _times[path] = at ?? Time.GetUtcNow();
            AddDirectories(RemotePath.Parent(path));
        }
    }

    public Task<IReadOnlyList<string>> ListDirectoriesAsync(string directory, CancellationToken cancellationToken)
    {
        Check("list-dirs " + directory);
        lock (_gate)
        {
            var prefix = directory.Length == 0 ? "" : directory + "/";
            return Task.FromResult<IReadOnlyList<string>>(_directories
                .Where(d => d.Length > prefix.Length && d.StartsWith(prefix, StringComparison.Ordinal) && !d[prefix.Length..].Contains('/'))
                .Select(d => d[prefix.Length..]).Order(StringComparer.Ordinal).ToList());
        }
    }

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string directory, CancellationToken cancellationToken)
    {
        Check("list-files " + directory);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RemoteFile>>(_files.Where(f => RemotePath.Parent(f.Key) == directory)
                .Select(f => new RemoteFile(RemotePath.NameOf(f.Key), f.Value.Length, _times[f.Key])).OrderBy(f => f.Name, StringComparer.Ordinal).ToList());
        }
    }

    public Task<RemoteFile?> StatAsync(string path, CancellationToken cancellationToken)
    {
        Check("stat " + path);
        lock (_gate)
        {
            return Task.FromResult(_files.TryGetValue(path, out var content) ? new RemoteFile(RemotePath.NameOf(path), content.Length, _times[path]) : null);
        }
    }

    public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken cancellationToken)
    {
        Check("read " + path);
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var content))
                throw new OffsiteIoException($"{path} isn't there.");
            return Task.FromResult<Stream>(new MemoryStream(content, (int)offset, content.Length - (int)offset, writable: false));
        }
    }

    public Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken cancellationToken)
    {
        Check("write " + path);
        lock (_gate)
        {
            var existing = _files.GetValueOrDefault(path) ?? [];
            if (offset > existing.Length)
                throw new OffsiteIoException($"{path} is shorter than the {offset} bytes it was meant to continue from.");
            var failAfter = FailWritesAfter;
            FailWritesAfter = null;
            var corrupt = CorruptWrites;
            CorruptWrites = false;
            WriteOffsets.Add(offset);
            AddDirectories(RemotePath.Parent(path));
            _files[path] = existing[..(int)offset];
            _times[path] = Time.GetUtcNow();
            return Task.FromResult<Stream>(new WriteStream(this, path, failAfter, corrupt));
        }
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        Check($"move {from} {to}");
        lock (_gate)
        {
            if (!_files.TryGetValue(from, out var content))
                throw new OffsiteIoException($"{from} isn't there.");
            _files.Remove(from);
            _files[to] = content;
            _times[to] = Time.GetUtcNow();
            _times.Remove(from);
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        Check("delete " + path);
        lock (_gate)
        {
            _files.Remove(path);
            _times.Remove(path);
        }
        return Task.CompletedTask;
    }

    public Task EnsureDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        Check("mkdir " + directory);
        lock (_gate)
            AddDirectories(directory);
        return Task.CompletedTask;
    }

    public Task RemoveDirectoryIfEmptyAsync(string directory, CancellationToken cancellationToken)
    {
        Check("rmdir " + directory);
        lock (_gate)
        {
            var prefix = directory + "/";
            if (directory.Length > 0 && !_files.Keys.Any(f => f.StartsWith(prefix, StringComparison.Ordinal))
                && !_directories.Any(d => d.StartsWith(prefix, StringComparison.Ordinal)))
                _directories.Remove(directory);
        }
        return Task.CompletedTask;
    }

    /// <summary>The directories there are (v0.12.1 tests).</summary>
    public IReadOnlyCollection<string> Directories
    {
        get
        {
            lock (_gate)
                return _directories.ToList();
        }
    }

    public void Dispose()
    {
    }

    private void Check(string call)
    {
        lock (_gate)
            Calls.Add(call);
        if (Offline)
            throw new OffsiteIoException("The destination can't be reached (memory store is offline).");
    }

    private void AddDirectories(string directory)
    {
        var path = "";
        foreach (var part in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = path.Length == 0 ? part : path + "/" + part;
            _directories.Add(path);
        }
    }

    private sealed class WriteStream(MemoryOffsiteStore store, string path, long? failAfter, bool corrupt) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;

        public override long Length
        {
            get
            {
                lock (store._gate)
                    return store._files[path].Length;
            }
        }

        public override long Position { get => Length; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (store._gate)
            {
                if (failAfter is { } limit && _written + count > limit)
                {
                    var keep = (int)Math.Max(0, limit - _written);
                    Append(buffer.AsSpan(offset, keep));
                    _written += keep;
                    throw new OffsiteIoException("The connection dropped (memory store).");
                }
                Append(buffer.AsSpan(offset, count));
                _written += count;
            }
        }

        private void Append(ReadOnlySpan<byte> data)
        {
            var existing = store._files[path];
            var combined = new byte[existing.Length + data.Length];
            existing.CopyTo(combined, 0);
            data.CopyTo(combined.AsSpan(existing.Length));
            if (corrupt && combined.Length > 0)
                combined[^1] ^= 1;
            store._files[path] = combined;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
