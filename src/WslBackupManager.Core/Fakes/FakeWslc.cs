using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.Core.Fakes;

/// <summary>
/// In-memory stand-in for wslc.exe, for unit tests and demo mode. Exports and saves write small real
/// tars (a save carries its image reference in a manifest, so loading it brings that image back), and
/// it accepts gzipped input the way real wslc does.
/// </summary>
public sealed class FakeWslc : IWslcClient
{
    private readonly object _gate = new();
    private readonly List<ContainerInfo> _containers = [];
    private readonly List<ImageInfo> _images = [];
    private readonly Dictionary<string, string> _inspect = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 0x1000;
    private readonly Dictionary<string, SortedDictionary<string, string>> _volumes = new(StringComparer.Ordinal);

    public bool IsInstalled { get; set; } = true;

    /// <summary>Spreads each export or save over this long so progress bars have something to show.</summary>
    public TimeSpan OperationDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Every call, e.g. <c>export web C:\x.tar</c>, for assertions.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Containers created through <see cref="CreateContainerAsync"/>, with the spec they were given.</summary>
    public List<ContainerSpec> Created { get; } = [];

    /// <summary>Return an exception to make the matching call fail (matched against the <see cref="Calls"/> text).</summary>
    public Func<string, Exception?>? FailWhen { get; set; }

    /// <summary>Plays the AllowWSLContainer = 0 policy: every call fails the way wslc does then.</summary>
    public bool DisabledByPolicy { get; set; }

    /// <summary>The options of wslc 3.0.3's <c>create</c> and the subcommands of its <c>container</c>.</summary>
    public WslcCapabilities Capabilities { get; set; } = new()
    {
        Version = "3.0.3.0",
        CreateOptions = new HashSet<string>
        {
            "--cidfile", "--cpus", "--dns", "--dns-option", "--dns-search", "--domainname", "--entrypoint", "--env", "--env-file",
            "--gpus", "--health-cmd", "--health-interval", "--health-retries", "--health-start-period", "--health-timeout",
            "--hostname", "--interactive", "--ip", "--label", "--memory", "--mount", "--name", "--network", "--network-alias",
            "--no-healthcheck", "--publish", "--publish-all", "--pull", "--rm", "--shm-size", "--stop-signal", "--stop-timeout",
            "--tmpfs", "--tty", "--ulimit", "--user", "--volume", "--workdir", "--help", "--session",
        },
        ContainerCommands = new HashSet<string>
        {
            "attach", "cp", "create", "exec", "export", "inspect", "kill", "logs", "list", "prune", "remove", "restart", "run", "start", "stats", "stop",
        },
    };

    public WslcSystemInfo? SystemInfo { get; set; } = new(null, "3.0.3", ["wslc-cli-demo"]);

    /// <summary>What demo mode shows as wslc's storage, instead of looking at the real disk.</summary>
    public static WslcStorageInfo DemoStorage { get; } = new(
        @"C:\Users\demo\AppData\Local\wslc\settings.yaml",
        @"C:\Users\demo\AppData\Local",
        IsCustomLocation: false,
        [new WslcSessionDisk("wslc-cli-demo", @"C:\Users\demo\AppData\Local\wslc\sessions\wslc-cli-demo\storage.vhdx", 1_861_000_000)]);

    public ImageInfo AddImage(string repository, string tag = "latest", string size = "8.43MB")
    {
        var image = new ImageInfo { Id = NewId(), Repository = repository, Tag = tag, Size = size, CreatedAt = "2026-10-22 01:37:22 +0300 GMT+3" };
        lock (_gate)
            _images.Add(image);
        return image;
    }

    /// <summary>A volume with these files (name to contents).</summary>
    public void AddVolume(string name, params (string File, string Contents)[] files)
    {
        lock (_gate)
            _volumes[name] = new SortedDictionary<string, string>(files.ToDictionary(f => f.File, f => f.Contents), StringComparer.Ordinal);
    }

    /// <summary>What a volume holds now, file name to contents.</summary>
    public IReadOnlyDictionary<string, string> VolumeFiles(string name)
    {
        lock (_gate)
            return new Dictionary<string, string>(_volumes[name]);
    }

    public bool HasVolume(string name)
    {
        lock (_gate)
            return _volumes.ContainsKey(name);
    }

    /// <summary>The volumes (by name) a container made with <see cref="AddContainer"/> mounts.</summary>
    public ContainerInfo AddContainerWithVolumes(string name, string image, bool running, params string[] volumes) =>
        AddContainer(name, image, running, DefaultInspect(name, image, volumes));

    public ContainerInfo AddContainer(string name, string image = "alpine:latest", bool running = false, string? inspectJson = null)
    {
        var container = new ContainerInfo
        {
            Id = NewId(),
            Name = name,
            Image = image,
            State = running ? "running" : "exited",
            Status = running ? "Up 2 hours" : "Exited (0) 2 hours ago",
            CreatedAt = "2026-10-30 06:02:59 +0200 GMT+2",
            Size = "18B (virtual 8.43MB)",
        };
        lock (_gate)
        {
            _containers.Add(container);
            _inspect[name] = inspectJson ?? DefaultInspect(name, image);
        }
        return container;
    }

    /// <summary>A few containers and images for the app's demo mode.</summary>
    public static FakeWslc CreateDemo()
    {
        var fake = new FakeWslc { OperationDelay = TimeSpan.FromSeconds(2) };
        fake.AddImage("alpine");
        fake.AddImage("postgres", "17", "438MB");
        fake.AddImage("myapp/api", "1.4.2", "212MB");
        fake.AddVolume("pgdata", ("PG_VERSION", "17\n"), ("base/1/1259", "pg_class"), ("postgresql.conf", "max_connections = 100\n"));
        fake.AddVolume("uploads", ("avatars/1.png", "png"), ("avatars/2.png", "png"));
        fake.AddVolume("build-cache", ("layer.tmp", "x"));
        fake.AddContainerWithVolumes("db", "postgres:17", running: true, "pgdata");
        fake.AddContainerWithVolumes("api", "myapp/api:1.4.2", running: true, "uploads");
        fake.AddContainer("scratchpad", "alpine:latest");
        return fake;
    }

    public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        Begin("list");
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ContainerInfo>>(_containers.ToList());
    }

    public Task<IReadOnlyList<ImageInfo>> ListImagesAsync(CancellationToken cancellationToken = default)
    {
        Begin("images");
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ImageInfo>>(_images
                .Select(i => i with { Containers = _containers.Count(c => string.Equals(c.Image, i.Reference, StringComparison.OrdinalIgnoreCase) || c.Image == i.Id) })
                .ToList());
    }

    public Task<string> InspectContainerAsync(string container, CancellationToken cancellationToken = default)
    {
        var call = $"inspect {container}";
        Begin(call);
        lock (_gate)
            return Task.FromResult(_inspect.TryGetValue(RequireContainer(container, call).Name, out var json) ? json : "[]");
    }

    public Task StopContainerAsync(string container, CancellationToken cancellationToken = default)
    {
        SetState(container, "stop", "exited");
        return Task.CompletedTask;
    }

    public Task StartContainerAsync(string container, CancellationToken cancellationToken = default)
    {
        SetState(container, "start", "running");
        return Task.CompletedTask;
    }

    public Task ExportContainerAsync(string container, string outputFile, CancellationToken cancellationToken = default)
    {
        var call = $"export {container} {outputFile}";
        Begin(call);
        var found = RequireContainer(container, call);
        return WriteSlowlyAsync(outputFile, Tar(("marker.txt", $"container {found.Name}\n")), cancellationToken);
    }

    public Task SaveImageAsync(string image, string outputFile, CancellationToken cancellationToken = default)
    {
        var call = $"save {image} {outputFile}";
        Begin(call);
        var found = RequireImage(image, call);
        return WriteSlowlyAsync(outputFile, Tar(("manifest.json", JsonSerializer.Serialize(new[] { new { RepoTags = new[] { found.Reference } } }))), cancellationToken);
    }

    public Task ExportContainerAsync(string container, Stream output, CancellationToken cancellationToken = default)
    {
        var call = $"export {container} -";
        Begin(call);
        var found = RequireContainer(container, call);
        return WriteSlowlyAsync(output, Tar(("marker.txt", $"container {found.Name}\n")), cancellationToken);
    }

    public Task SaveImageAsync(string image, Stream output, CancellationToken cancellationToken = default)
    {
        var call = $"save {image} -";
        Begin(call);
        var found = RequireImage(image, call);
        return WriteSlowlyAsync(output, Tar(("manifest.json", JsonSerializer.Serialize(new[] { new { RepoTags = new[] { found.Reference } } }))), cancellationToken);
    }

    public Task<IReadOnlyList<string>> LoadImagesAsync(string inputFile, CancellationToken cancellationToken = default)
    {
        var call = $"load {inputFile}";
        Begin(call);
        return Task.FromResult(Load(ReadEntry(inputFile, "manifest.json", call)));
    }

    /// <summary>
    /// What a program reading standard input gets: everything, or nothing at all when the input breaks off (the real runner closes the pipe
    /// and the program fails, which here is the input's own error, as the runner passes it on).
    /// </summary>
    private static async Task<byte[]> ReadAllAsync(Func<Stream> input, CancellationToken ct)
    {
        await using var source = input();
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private IReadOnlyList<string> Load(string manifest)
    {
        var references = JsonDocument.Parse(manifest).RootElement.EnumerateArray()
            .SelectMany(e => e.GetProperty("RepoTags").EnumerateArray().Select(t => t.GetString()!))
            .ToList();
        foreach (var reference in references)
            AddOrReplaceImage(reference);
        return references;
    }

    public Task<string> ImportImageAsync(string inputFile, string imageReference, CancellationToken cancellationToken = default)
    {
        var call = $"import {inputFile} {imageReference}";
        Begin(call);
        ReadEntry(inputFile, "marker.txt", call);
        return Task.FromResult(AddOrReplaceImage(imageReference).Id);
    }

    public Task<string> CreateContainerAsync(ContainerSpec spec, CancellationToken cancellationToken = default)
    {
        var call = string.Join(' ', spec.BuildCreate(Capabilities.CreateOptions).Arguments);
        Begin(call);
        RequireImage(spec.Image, call);
        lock (_gate)
        {
            if (spec.Name is { } name && _containers.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw Fail(call, $"Conflict. The container name \"{name}\" is already in use.");
            Created.Add(spec);
        }
        var container = AddContainer(spec.Name ?? $"container-{_nextId}", spec.Image);
        return Task.FromResult(container.Id);
    }

    public Task<WslcCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(IsInstalled ? Capabilities : WslcCapabilities.Unknown);

    public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken cancellationToken = default)
    {
        Begin("volume list");
        lock (_gate)
            return Task.FromResult<IReadOnlyList<VolumeInfo>>(_volumes.Keys.Order(StringComparer.Ordinal).Select(n => new VolumeInfo { Name = n, Driver = "guest" }).ToList());
    }

    public Task<string> InspectVolumeAsync(string volume, CancellationToken cancellationToken = default)
    {
        var call = $"volume inspect {volume}";
        Begin(call);
        RequireVolume(volume, call);
        return Task.FromResult(JsonSerializer.Serialize(new[] { new { Name = volume, Driver = "guest", Scope = "local", Mountpoint = $"/var/lib/docker/volumes/{volume}/_data" } }));
    }

    public Task CreateVolumeAsync(string volume, CancellationToken cancellationToken = default)
    {
        var call = $"volume create {volume}";
        Begin(call);
        lock (_gate)
        {
            if (_volumes.ContainsKey(volume))
                throw Fail(call, $"volume {volume} already exists");
            _volumes[volume] = new SortedDictionary<string, string>(StringComparer.Ordinal);
        }
        return Task.CompletedTask;
    }

    public Task RemoveVolumeAsync(string volume, CancellationToken cancellationToken = default)
    {
        var call = $"volume remove {volume}";
        Begin(call);
        RequireVolume(volume, call);
        lock (_gate)
            _volumes.Remove(volume);
        return Task.CompletedTask;
    }

    public Task<bool> EnsureImageAsync(string reference, CancellationToken cancellationToken = default)
    {
        var call = $"ensure image {reference}";
        Begin(call);
        // Pulled by digest, real wslc lists the image as the repository with no tag ("alpine <none>"), and finds it again by the digest.
        if (reference.IndexOf('@') is var at and > 0)
        {
            lock (_gate)
            {
                if (!_pulledByDigest.Add(reference[at..]))
                    return Task.FromResult(false);
            }
            var name = reference[..at];
            var colon = name.LastIndexOf(':');
            AddImage(colon > name.LastIndexOf('/') ? name[..colon] : name, "<none>");
            return Task.FromResult(true);
        }
        lock (_gate)
        {
            if (ContainerBackupService.FindImage(_images, reference) is not null)
                return Task.FromResult(false);
        }
        AddOrReplaceImage(ContainerBackupService.WithDefaultTag(reference));
        return Task.FromResult(true);
    }

    private readonly HashSet<string> _pulledByDigest = new(StringComparer.OrdinalIgnoreCase);

    public Task ArchiveVolumeAsync(string volume, string helperImage, string outputFile, CancellationToken cancellationToken = default)
    {
        var call = $"archive volume {volume} with {helperImage} {outputFile}";
        Begin(call);
        SortedDictionary<string, string> files;
        lock (_gate)
            files = new SortedDictionary<string, string>(RequireVolume(volume, call), StringComparer.Ordinal);
        return WriteSlowlyAsync(outputFile, VolumeTar(files), cancellationToken);
    }

    public Task ArchiveVolumeAsync(string volume, string helperImage, Stream output, CancellationToken cancellationToken = default)
    {
        var call = $"archive volume {volume} with {helperImage} -";
        Begin(call);
        SortedDictionary<string, string> files;
        lock (_gate)
            files = new SortedDictionary<string, string>(RequireVolume(volume, call), StringComparer.Ordinal);
        return WriteSlowlyAsync(output, VolumeTar(files), cancellationToken);
    }

    public async Task FillVolumeAsync(string volume, string helperImage, Func<Stream> input, bool gzipped, CancellationToken cancellationToken = default)
    {
        var call = $"fill volume {volume} with {helperImage} -";
        Begin(call);
        var target = RequireVolume(volume, call);
        Fill(target, new MemoryStream(await ReadAllAsync(input, cancellationToken)), gzipped, call);
    }

    public Task FillVolumeAsync(string volume, string helperImage, string inputFile, CancellationToken cancellationToken = default)
    {
        var call = $"fill volume {volume} with {helperImage} {inputFile}";
        Begin(call);
        var target = RequireVolume(volume, call);
        if (!File.Exists(inputFile))
            throw Fail(call, "open: The system cannot find the file specified.");
        using var file = File.OpenRead(inputFile);
        var gzipped = file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
        file.Position = 0;
        Fill(target, file, gzipped, call);
        return Task.CompletedTask;
    }

    /// <summary>tar -x(z)pf -: what it reads goes into the volume. Told gzip when it isn't (or not when it is), it fails, as tar does.</summary>
    private void Fill(SortedDictionary<string, string> target, Stream file, bool gzipped, string call)
    {
        try
        {
            using Stream stream = gzipped ? new GZipStream(file, CompressionMode.Decompress) : file;
            using var reader = new TarReader(stream);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType == TarEntryType.RegularFile && entry.DataStream is not null)
                {
                    lock (_gate)
                        target[entry.Name.TrimStart('.', '/')] = new StreamReader(entry.DataStream).ReadToEnd();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw Fail(call, $"tar: invalid tar header ({ex.Message})");
        }
    }

    private SortedDictionary<string, string> RequireVolume(string volume, string call)
    {
        lock (_gate)
            return _volumes.TryGetValue(volume, out var files) ? files : throw Fail(call, $"No such volume: {volume}");
    }

    public Task<WslcSystemInfo?> GetSystemInfoAsync(CancellationToken cancellationToken = default)
    {
        if (!IsInstalled)
            return Task.FromResult<WslcSystemInfo?>(null);
        Begin("info");
        return Task.FromResult(SystemInfo);
    }

    // ---- helpers ----

    private string NewId()
    {
        lock (_gate)
            return (_nextId++).ToString("x12");
    }

    private void Begin(string call)
    {
        lock (_gate)
            Calls.Add(call);
        if (DisabledByPolicy)
            throw new WslcPolicyException(WslcPolicyBlock.ContainersDisabled, Fail(call, "WSL container is disabled by the computer policy.\nError code: WSLC_E_CONTAINER_DISABLED"));
        if (FailWhen?.Invoke(call) is { } error)
            throw error;
    }

    private static WslCommandException Fail(string call, string message) => new("wslc " + call, 1, message);

    private ContainerInfo RequireContainer(string nameOrId, string call)
    {
        lock (_gate)
            return ContainerBackupService.FindContainer(_containers, nameOrId) ?? throw Fail(call, $"No such container: {nameOrId}");
    }

    private ImageInfo RequireImage(string reference, string call)
    {
        lock (_gate)
            return ContainerBackupService.FindImage(_images, reference) ?? throw Fail(call, $"No such image: {reference}");
    }

    private void SetState(string container, string verb, string state)
    {
        var call = $"{verb} {container}";
        Begin(call);
        var found = RequireContainer(container, call);
        lock (_gate)
            _containers[_containers.IndexOf(found)] = found with { State = state };
    }

    private ImageInfo AddOrReplaceImage(string reference)
    {
        var colon = reference.LastIndexOf(':');
        var (repository, tag) = colon > reference.LastIndexOf('/') && colon > 0 ? (reference[..colon], reference[(colon + 1)..]) : (reference, "latest");
        lock (_gate)
            _images.RemoveAll(i => string.Equals(i.Reference, $"{repository}:{tag}", StringComparison.OrdinalIgnoreCase));
        return AddImage(repository, tag);
    }

    /// <summary>What <c>tar -C /data -cf - .</c> prints: the folder itself first, so even an empty volume gives a valid, non-empty archive.</summary>
    private static byte[] VolumeTar(IReadOnlyDictionary<string, string> files)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
            foreach (var (name, contents) in files)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(contents)) });
        }
        return buffer.ToArray();
    }

    private static byte[] Tar(params (string Name, string Contents)[] files)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, contents) in files)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(contents)) });
        }
        return buffer.ToArray();
    }

    /// <summary>Reads one file from a plain or gzipped tar, as wslc load/import accept both.</summary>
    private static string ReadEntry(string archive, string name, string call) =>
        File.Exists(archive) ? ReadEntry(File.ReadAllBytes(archive), name, call) : throw Fail(call, "open: The system cannot find the file specified.");

    private static string ReadEntry(byte[] archive, string name, string call)
    {
        try
        {
            using var file = new MemoryStream(archive);
            var gzipped = file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
            file.Position = 0;
            using Stream stream = gzipped ? new GZipStream(file, CompressionMode.Decompress) : file;
            using var reader = new TarReader(stream);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.Name == name && entry.DataStream is not null)
                    return new StreamReader(entry.DataStream).ReadToEnd();
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw Fail(call, $"archive/tar: invalid tar header ({ex.Message})");
        }
        throw Fail(call, $"{name} not found in the archive");
    }

    private async Task WriteSlowlyAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        await WriteSlowlyAsync((Stream)file, bytes, ct);
    }

    private async Task WriteSlowlyAsync(Stream file, byte[] bytes, CancellationToken ct)
    {
        const int chunks = 10;
        var chunkSize = Math.Max(1, (bytes.Length + chunks - 1) / chunks);
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            await file.WriteAsync(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)), ct);
            // Without this the whole (small) archive sits in FileStream's buffer until the end.
            await file.FlushAsync(ct);
            if (OperationDelay > TimeSpan.Zero)
                await Task.Delay(OperationDelay / chunks, ct);
        }
    }

    private static string DefaultInspect(string name, string image, params string[] volumes) => JsonSerializer.Serialize(new[]
    {
        new
        {
            Name = "/" + name,
            Image = image,
            Config = new
            {
                Cmd = new[] { "sh", "-c", "sleep infinity" },
                Entrypoint = (string[]?)null,
                Env = new[] { "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "APP_MODE=demo" },
                Labels = new Dictionary<string, string> { ["app"] = name },
                WorkingDir = "/srv",
                User = "",
            },
            Ports = new Dictionary<string, object[]> { ["80/tcp"] = [new { HostIp = "", HostPort = "18080" }] },
            Mounts = volumes.Select(v => (object)new { Type = "volume", Name = v, Source = v, Destination = "/data/" + v, ReadWrite = true }).ToArray(),
        },
    });
}
