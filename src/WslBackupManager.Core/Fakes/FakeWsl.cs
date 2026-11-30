using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Fakes;

/// <summary>
/// In-memory stand-in for wsl.exe and the Lxss registry, used by unit tests and the app's demo mode.
/// Exports write small but real archives (tar/tar.gz contain an etc/os-release), so verify and
/// restore paths run against genuine files. Mirrors the real behaviours that matter: export stops
/// a running distro, imports register with uid 0, unregister deletes the disk image.
/// </summary>
public sealed partial class FakeWsl : IWslClient, IDistroRegistry
{
    private readonly object _gate = new();
    private readonly List<DistroRegistration> _distros = [];
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _everStarted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _attached = new(StringComparer.OrdinalIgnoreCase);
    private Guid? _defaultId;

    public static WslCapabilities FullCapabilities { get; } = new()
    {
        ExportFormats = BackupFormatExtensions.All.ToHashSet(),
        VhdExport = VhdExportSyntax.FormatOption,
        ImportVhd = true,
        ImportInPlace = true,
        ImportVersionOption = true,
        ManageSetDefaultUser = true,
        ManageMove = true,
        ManageResize = true,
        ManageSetSparse = true,
        ManageCompact = true,
        Install = true,
        InstallFromFile = true,
        InstallWebDownload = true,
        InstallVersion = true,
        InstallDiskSize = true,
    };

    public WslCapabilities Capabilities { get; set; } = FullCapabilities;

    /// <summary>Spreads each export over this long so progress bars have something to show.</summary>
    public TimeSpan OperationDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Filler bytes added to every export, to make archives a realistic-looking size.</summary>
    public int ArchivePaddingBytes { get; set; } = 64 * 1024;

    /// <summary>Every call, e.g. <c>export Ubuntu C:\x.tar.gz tar.gz</c>, for assertions.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Return an exception to make the matching call fail (matched against the <see cref="Calls"/> text).</summary>
    public Func<string, Exception?>? FailWhen { get; set; }

    /// <summary>Called with the distro's name when an export has finished (the distro is stopped then): a test can start it again, as a person could during a long backup.</summary>
    public Action<string>? AfterExport { get; set; }

    public DistroRegistration AddDistro(string name, int version = 2, int defaultUid = 1000, bool running = false,
        bool isDefault = false, string? basePath = null, string? packageFamilyName = null, long diskBytes = 0, bool setupPending = false,
        int state = DistroRegistration.StateInstalled)
    {
        var registration = new DistroRegistration
        {
            Id = Guid.NewGuid(),
            Name = name,
            State = state,
            BasePath = basePath ?? Path.Combine(Path.GetTempPath(), "fake-wsl", name),
            Version = version,
            DefaultUid = defaultUid,
            PackageFamilyName = packageFamilyName,
            Flavor = "fakelinux",
            OsVersion = "1.0",
            SetupPending = setupPending,
            IsModern = setupPending,
        };
        if (setupPending)
            registration = registration with { DefaultUid = 0 };
        if (diskBytes > 0 && registration.VhdPath is { } vhd)
        {
            Directory.CreateDirectory(registration.BasePath);
            using var disk = new FileStream(vhd, FileMode.Create, FileAccess.Write);
            disk.SetLength(diskBytes);
        }
        lock (_gate)
        {
            _distros.Add(registration);
            if (running)
            {
                _running.Add(name);
                _attached.Add(name);
            }
            if (isDefault)
                _defaultId = registration.Id;
        }
        return registration;
    }

    public void SetRunning(string name, bool running)
    {
        lock (_gate)
        {
            if (running)
            {
                _running.Add(name);
                _attached.Add(name);
                _everStarted.Add(name);
            }
            else
            {
                _running.Remove(name);
            }
        }
    }

    /// <summary>
    /// Distros whose disk the fake VM holds. Like real WSL, a disk is attached from first use (running, a tar
    /// export or a tar import) until the VM stops, and an attached disk can't be exported as a VHD.
    /// </summary>
    public IReadOnlySet<string> AttachedDisks
    {
        get
        {
            lock (_gate)
                return new HashSet<string>(_attached, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>A few realistic distros under <paramref name="sandbox"/> for the app's demo mode.</summary>
    public static FakeWsl CreateDemo(string sandbox)
    {
        var fake = new FakeWsl { OperationDelay = TimeSpan.FromSeconds(3), ArchivePaddingBytes = 4 * 1024 * 1024 };
        fake.AddDistro("Ubuntu-24.04", running: true, isDefault: true, basePath: Path.Combine(sandbox, "distros", "Ubuntu-24.04"), diskBytes: 8L << 20);
        fake.AddDistro("Debian", basePath: Path.Combine(sandbox, "distros", "Debian"), diskBytes: 3L << 20);
        fake.AddDistro("AlmaLinux-10", basePath: Path.Combine(sandbox, "distros", "AlmaLinux-10"),
            packageFamilyName: "AlmaLinuxOSFoundation.AlmaLinuxOS10_demo", diskBytes: 5L << 20);
        fake.AddDistro("Legacy-WSL1", version: 1, basePath: Path.Combine(sandbox, "distros", "Legacy-WSL1"));
        fake.AddDistro("docker-desktop", defaultUid: 0, basePath: Path.Combine(sandbox, "distros", "docker-desktop"), diskBytes: 1L << 20);
        return fake;
    }

    // ---- IDistroRegistry ----

    public IReadOnlyList<DistroRegistration> GetAll()
    {
        lock (_gate)
            return _distros.ToList();
    }

    public Guid? GetDefaultId()
    {
        lock (_gate)
            return _defaultId;
    }

    public void SetDefaultUid(Guid id, int uid)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == id);
            if (index < 0)
                throw new WbmException("Couldn't find the distro's registry entry to set its default user.");
            _distros[index] = _distros[index] with { DefaultUid = uid };
        }
    }

    public void Rename(Guid id, string newName)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == id);
            if (index < 0)
                throw new WbmException("Couldn't find the distro's registry entry to rename it.");
            var old = _distros[index].Name;
            _distros[index] = _distros[index] with { Name = newName };
            if (DistroFiles.Remove(old, out var files))
                DistroFiles[newName] = files;
            Calls.Add($"rename {old} {newName}");
        }
    }

    public void SetShortcutPath(Guid id, string path)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == id);
            _distros[index] = _distros[index] with { ShortcutPath = path };
        }
    }

    /// <summary>Changes a distro's registration as a test needs (its release as WSL recorded it, say).</summary>
    public void Update(string name, Func<DistroRegistration, DistroRegistration> change)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            _distros[index] = change(_distros[index]);
        }
    }

    /// <summary>The distros kept from Windows (<see cref="IsolateFromWindows"/>), and whether that came before they were first started.</summary>
    public Dictionary<string, bool> Isolated { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void IsolateFromWindows(Guid id)
    {
        string name;
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == id);
            if (index < 0)
                throw new WbmException("Couldn't find the distro's registry entry to keep it from Windows' drives.");
            _distros[index] = _distros[index] with { Flags = _distros[index].Flags & ~7 };
            name = _distros[index].Name;
            Isolated[name] = !_everStarted.Contains(name);
            Calls.Add($"isolate {name}");
        }
    }

    // ---- IWslClient ----

    public Task<WslCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Capabilities);

    /// <summary>What <c>wsl --version</c> reports; null plays the inbox wsl.exe, which has no --version.</summary>
    public WslVersionInfo? VersionInfo { get; set; } = WslVersionInfo.Parse("""
        WSL version: 3.0.3.0
        Kernel version: 6.18.54.1-1
        WSLg version: 1.0.79
        MSRDC version: 1.2.7391
        Direct3D version: 1.611.1-81528511
        DXCore version: 10.0.26100.1-240331-1435.ge-release
        Windows version: 10.0.26300.9711
        """);

    public Task<WslVersionInfo?> GetVersionAsync(CancellationToken cancellationToken = default) => Task.FromResult(VersionInfo);

    /// <summary>What <c>wsl --list --quiet</c> says, when it isn't what the registry holds (a WSL that keeps its list elsewhere).</summary>
    public Func<IReadOnlyList<string>?>? WslLists { get; set; }

    public Task<IReadOnlyList<string>?> ListNamesAsync(CancellationToken cancellationToken = default)
    {
        if (WslLists is { } lists)
            return Task.FromResult(lists());
        lock (_gate)
            return Task.FromResult<IReadOnlyList<string>?>(_distros.Select(d => d.Name).ToList());
    }

    /// <summary>What asking WSL which distros run fails with (a WSL service that is down), if anything.</summary>
    public Exception? FailRunning { get; set; }

    public Task<IReadOnlySet<string>> GetRunningAsync(CancellationToken cancellationToken = default)
    {
        if (FailRunning is { } failure)
            return Task.FromException<IReadOnlySet<string>>(failure);
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(_running, StringComparer.OrdinalIgnoreCase));
    }

    public async Task ExportAsync(string distro, string outputFile, BackupFormat format, CancellationToken cancellationToken = default)
    {
        var call = $"export {distro} {outputFile} {format.WslFormatName()}";
        Begin(call);
        var registration = Require(distro, call);
        if (!Capabilities.Supports(format) || (format == BackupFormat.Vhd && registration.Version < 2))
            throw Fail(call, $"The export format '{format.WslFormatName()}' is not supported.");
        if (format == BackupFormat.Vhd && !outputFile.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
            throw Fail(call, "The specified file must have the .vhdx file extension. Error code: Wsl/Service/WSL_E_EXPORT_FAILED");
        lock (_gate)
        {
            if (format == BackupFormat.Vhd && _attached.Contains(distro))
                throw Fail(call, "The process cannot access the file because it is being used by another process. Error code: Wsl/Service/ERROR_SHARING_VIOLATION");
            if (format != BackupFormat.Vhd)
                _attached.Add(distro); // a tar export runs inside the distro
        }
        SetRunning(distro, false);
        await WriteSlowlyAsync(outputFile, BuildArchive(registration, format), cancellationToken);
        AfterExport?.Invoke(distro);
    }

    /// <summary>
    /// Answers for commands run inside distros, by distro and script; null falls back to the defaults: GNU tar's version
    /// for the live-backup probe, and exit code 0 with no output for anything else.
    /// </summary>
    public Func<string, string, ProcessResult?>? OnRunInDistro { get; set; }

    /// <summary>The exit code tar gives in live backups (1: files changed while read; 2: failed).</summary>
    public int LiveTarExitCode { get; set; }

    /// <summary>What tar says on stderr when <see cref="LiveTarExitCode"/> is 1.</summary>
    public string LiveTarChanged { get; set; } = "tar: ./var/log/syslog: file changed as we read it\n";

    /// <summary>When set, a live backup's stream ends without tar's exit line, as when wsl.exe dies mid-stream.</summary>
    public bool LiveTarCutOff { get; set; }

    public async Task<ProcessResult> RunInDistroAsync(string distro, string script, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        // A before/after command comes wrapped (DistroOptions.CommandScript): answer and record the command itself.
        script = UnwrapCommand(script);
        var call = $"run {distro}: {script.Split('\n')[0]}";
        Begin(call);
        Require(distro, call);
        SetRunning(distro, true); // running a command starts the distro
        if (OperationDelay > TimeSpan.Zero)
            await Task.Delay(OperationDelay / 10, cancellationToken);
        if (DamagedDisks.Contains(distro))
            return new ProcessResult(-1, "", DamagedDiskMessage);
        if (!IsThere(distro, "/bin/sh"))
            return new ProcessResult(1, "", "<3>WSL (16 - Relay) ERROR: CreateProcessCommon:875: execvpe(sh) failed: No such file or directory\n");
        return OnRunInDistro?.Invoke(distro, script)
            ?? (script == Backups.LiveTar.ProbeScript ? new ProcessResult(0, "tar (GNU tar) 1.35\n", "")
                : script == PackageManager.DetectScript ? new ProcessResult(0, "ID=debian\nPM=apt-get\n", "")
                : script == PackageManager.Apt.Script ? new ProcessResult(0, "Reading package lists...\n2 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.\n", "")
                : script == WslConfService.ReadScript ? ReadWslConf(distro)
                : script == WslConfService.InstallScript ? MoveSideFile(distro, WslConfService.NewFilePath, WslConfService.FilePath)
                : script.StartsWith("rm -f '", StringComparison.Ordinal) ? RemoveSideFile(distro, script)
                : script.StartsWith("rm -rf '", StringComparison.Ordinal) ? RemoveSideFolder(distro, script)
                : script.StartsWith("while IFS= read -r p; do if [ -e", StringComparison.Ordinal) ? new ProcessResult(0, ExistingAmong(distro, script), "")
                : new ProcessResult(0, "", ""));
    }

    /// <summary>Records (like <c>R./a\0T./b\0</c>) added to the top folder's list in every increment the fake makes, to try renames.</summary>
    public string? IncrementRootListExtra { get; set; }

    /// <summary>Files made inside a distro by commands (a tar snapshot file in /tmp), by "distro|path".</summary>
    public Dictionary<string, byte[]> SideFiles { get; } = new(StringComparer.Ordinal);

    private static string SideKey(string distro, string path) => distro.ToLowerInvariant() + "|" + path;

    /// <summary>A distro's /etc/wsl.conf, as the fake keeps it (a side file).</summary>
    public string? WslConfOf(string distro) =>
        SideFiles.TryGetValue(SideKey(distro, WslConfService.FilePath), out var bytes) ? System.Text.Encoding.UTF8.GetString(bytes) : null;

    public void SetWslConf(string distro, string? text)
    {
        if (text is null)
            SideFiles.Remove(SideKey(distro, WslConfService.FilePath));
        else
            SideFiles[SideKey(distro, WslConfService.FilePath)] = System.Text.Encoding.UTF8.GetBytes(text);
    }

    private ProcessResult ReadWslConf(string distro) =>
        WslConfOf(distro) is { } text ? new ProcessResult(0, "wbm-present\n" + text, "") : new ProcessResult(0, "wbm-absent\n", "");

    private ProcessResult MoveSideFile(string distro, string from, string to)
    {
        if (!SideFiles.Remove(SideKey(distro, from), out var bytes))
            return new ProcessResult(1, "", $"mv: cannot stat '{from}': No such file or directory\n");
        SideFiles[SideKey(distro, to)] = bytes;
        return new ProcessResult(0, "", "");
    }

    private ProcessResult RemoveSideFile(string distro, string script)
    {
        SideFiles.Remove(SideKey(distro, script["rm -f '".Length..].TrimEnd().TrimEnd('\'')));
        return new ProcessResult(0, "", "");
    }

    private ProcessResult RemoveSideFolder(string distro, string script)
    {
        var prefix = SideKey(distro, script["rm -rf '".Length..].TrimEnd().TrimEnd('\'') + "/");
        foreach (var key in SideFiles.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            SideFiles.Remove(key);
        return new ProcessResult(0, "", "");
    }

    /// <summary>Makes <c>cat &gt; file</c> keep what it is given, and <c>tar -x --listed-incremental=/dev/null</c> unpack an increment onto <see cref="DistroFiles"/>.</summary>
    public Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, string inputFile, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var call = $"run-input {distro}: {script.Split('\n')[0]} < {Path.GetFileName(inputFile)}";
        Begin(call);
        Require(distro, call);
        SetRunning(distro, true);
        if (OnRunInDistro?.Invoke(distro, script) is { } custom)
            return Task.FromResult(custom);
        if (script.StartsWith("cat > '", StringComparison.Ordinal))
        {
            SideFiles[SideKey(distro, script["cat > '".Length..].TrimEnd('\''))] = File.ReadAllBytes(inputFile);
        }
        else if (script.Contains("--listed-incremental=/dev/null", StringComparison.Ordinal))
        {
            if (!DistroFiles.TryGetValue(distro, out var files))
                DistroFiles[distro] = files = new(StringComparer.Ordinal);
            using var stream = File.OpenRead(inputFile);
            FakeIncrementalTar.Apply(files, stream);
        }
        return Task.FromResult(new ProcessResult(0, "", ""));
    }

    /// <summary>What each fake distro holds, as paths from its root ("home/me/a.txt") to contents; folders map to null. Files put back by a restore land here.</summary>
    public Dictionary<string, Dictionary<string, byte[]?>> DistroFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    private string ExistingAmong(string distro, string script)
    {
        var files = DistroFiles.GetValueOrDefault(distro);
        var lines = script.Split('\n');
        var first = Array.FindIndex(lines, l => l.Contains("<<'WBM_END_", StringComparison.Ordinal));
        var marker = lines[first][(lines[first].IndexOf("<<'", StringComparison.Ordinal) + 3)..^1];
        var start = first + 1;
        var end = Array.IndexOf(lines, marker);
        var found = lines[start..end].Where(l => files is not null && files.ContainsKey(l));
        return string.Join("\n", found) + "\n";
    }

    public Task<ProcessResult> ExtractTarAsync(string distro, string tarFile, CancellationToken cancellationToken = default)
    {
        var call = $"extract-tar {distro} {Path.GetFileName(tarFile)}";
        Begin(call);
        Require(distro, call);
        SetRunning(distro, true);
        if (!DistroFiles.TryGetValue(distro, out var files))
            DistroFiles[distro] = files = new(StringComparer.Ordinal);
        LastExtractedTar = File.ReadAllBytes(tarFile);
        using var stream = File.OpenRead(tarFile);
        using var reader = new Backups.TarArchiveReader(stream);
        while (reader.NextAsync(cancellationToken).AsTask().GetAwaiter().GetResult() is { } entry)
        {
            var name = entry.Name.TrimStart('.', '/').TrimEnd('/');
            if (entry.Records.Count > 0)
                ExtractedAttributes[name] = entry.Records.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Last().Value);
            ExtractedModes[name] = entry.Mode;
            ExtractedOwners[name] = (entry.Uid, entry.Gid);
            if (entry.Kind == Backups.TarKind.Directory)
            {
                files[name] = null;
                continue;
            }
            using var data = new MemoryStream();
            entry.Data.CopyTo(data);
            files[name] = data.ToArray();
        }
        return Task.FromResult(new ProcessResult(0, "", ""));
    }

    /// <summary>Archives put back from a stream, as read (the plain tar, whatever it was sealed with on the way).</summary>
    public int StreamedExtracts { get; private set; }

    public async Task<ProcessResult> ExtractTarAsync(string distro, Func<Stream> tar, CancellationToken cancellationToken = default)
    {
        var spool = Path.Combine(Path.GetTempPath(), $"wbm-fake-extract-{Guid.NewGuid():N}.tar");
        try
        {
            await using (var source = tar())
            await using (var file = File.Create(spool))
                await source.CopyToAsync(file, cancellationToken);
            StreamedExtracts++;
            return await ExtractTarAsync(distro, spool, cancellationToken);
        }
        finally
        {
            File.Delete(spool);
        }
    }

    /// <summary>The bytes of the last archive unpacked into a distro, as tar would have read them.</summary>
    public byte[]? LastExtractedTar { get; private set; }

    /// <summary>The modes and owners of what <see cref="ExtractTarAsync(string, string, CancellationToken)"/> unpacked.</summary>
    public Dictionary<string, int> ExtractedModes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, (int Uid, int Gid)> ExtractedOwners { get; } = new(StringComparer.Ordinal);

    /// <summary>The extended attributes (pax records) of what <see cref="ExtractTarAsync"/> unpacked.</summary>
    public Dictionary<string, Dictionary<string, string>> ExtractedAttributes { get; } = new(StringComparer.Ordinal);

    public async Task<ProcessResult> StreamFromDistroAsync(string distro, string script, Stream output, CancellationToken cancellationToken = default)
    {
        var call = $"stream {distro}: {script}";
        Begin(call);
        var registration = Require(distro, call);
        SetRunning(distro, true);
        var exitLine = LiveTarCutOff ? "" : $"wbm-tar-exit={LiveTarExitCode}\n";
        if (script.StartsWith("cat '", StringComparison.Ordinal))
        {
            var key = SideKey(distro, script["cat '".Length..].TrimEnd().TrimEnd('\''));
            if (!SideFiles.TryGetValue(key, out var side))
                return new ProcessResult(1, "", "cat: No such file or directory\n");
            await output.WriteAsync(side, cancellationToken);
            return new ProcessResult(0, "", "");
        }
        if (LiveTarExitCode >= 2)
            return new ProcessResult(LiveTarCutOff ? 1 : 0, "", "tar: ./: Cannot open: Permission denied\ntar: Exiting with failure status due to previous errors\n" + exitLine);
        byte[] bytes;
        if (script.Contains("--listed-incremental=", StringComparison.Ordinal))
        {
            // The snapshot file's name is in the script; an increment finds the old one there, a full backup finds nothing.
            var marker = "--listed-incremental='";
            var at = script.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            var snapshotPath = script[at..script.IndexOf('\'', at)];
            SideFiles.TryGetValue(SideKey(distro, snapshotPath), out var old);
            if (!DistroFiles.TryGetValue(distro, out var tree))
                DistroFiles[distro] = tree = new(StringComparer.Ordinal);
            var (archive, snapshot) = FakeIncrementalTar.Build(tree, old, old is { Length: > 0 } ? IncrementRootListExtra : null);
            SideFiles[SideKey(distro, snapshotPath)] = snapshot;
            bytes = archive;
        }
        else
        {
            bytes = BuildArchive(registration, BackupFormat.Tar);
        }
        const int chunks = 10;
        var chunkSize = Math.Max(1, (bytes.Length + chunks - 1) / chunks);
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            await output.WriteAsync(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)), cancellationToken);
            if (OperationDelay > TimeSpan.Zero)
                await Task.Delay(OperationDelay / chunks, cancellationToken);
        }
        return new ProcessResult(LiveTarCutOff ? 1 : 0, "", (LiveTarExitCode == 1 ? LiveTarChanged : "") + exitLine);
    }

    private static string UnwrapCommand(string script)
    {
        const string prefix = "exec sh -c '", suffix = "' </dev/null";
        var last = script.Split('\n').Last().TrimEnd('\r');
        if (!script.StartsWith("if command -v timeout", StringComparison.Ordinal) || !last.StartsWith(prefix, StringComparison.Ordinal) || !last.EndsWith(suffix, StringComparison.Ordinal))
            return script;
        return last[prefix.Length..^suffix.Length].Replace("'\\''", "'", StringComparison.Ordinal);
    }

    public Task ImportAsync(string distro, string installDirectory, string file, ImportOptions options, CancellationToken cancellationToken = default) =>
        ImportCore($"import {distro} {installDirectory} {file}" + (options.IsVhd ? " --vhd" : options.Version is { } v ? $" --version {v}" : ""),
            distro, installDirectory, file, options);

    /// <summary>When the stream an import reads fails part way, register the distro from what was read anyway (what real WSL may do).</summary>
    public bool StreamImportKeepsWhatItGot { get; set; }

    /// <summary>What the last import from a stream read (the plain bytes of an encrypted backup).</summary>
    public byte[]? LastStreamImport { get; private set; }

    public async Task ImportFromStreamAsync(string distro, string installDirectory, Func<Stream> input, ImportOptions options, CancellationToken cancellationToken = default)
    {
        var call = $"import {distro} {installDirectory} -" + (options.Version is { } v ? $" --version {v}" : "");
        if (options.IsVhd)
            throw Fail(call, "--vhd can't read standard input.");
        // Read first, as wsl.exe takes it all in: a source that fails (a damaged backup) fails the import.
        using var buffer = new MemoryStream();
        try
        {
            await using var source = input();
            await source.CopyToAsync(buffer, cancellationToken);
        }
        catch when (StreamImportKeepsWhatItGot)
        {
            // As real WSL may: the pipe closed, tar took what it got for the whole archive, and the distro is registered.
            var partial = Path.Combine(Path.GetTempPath(), $"wbm-fake-stdin-{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(partial, buffer.ToArray(), CancellationToken.None);
            try
            {
                await ImportCore(call, distro, installDirectory, partial, options);
            }
            finally
            {
                File.Delete(partial);
            }
            throw;
        }
        LastStreamImport = buffer.ToArray();
        var spool = Path.Combine(Path.GetTempPath(), $"wbm-fake-stdin-{Guid.NewGuid():N}");
        await File.WriteAllBytesAsync(spool, LastStreamImport, cancellationToken);
        try
        {
            await ImportCore(call, distro, installDirectory, spool, options);
        }
        finally
        {
            File.Delete(spool);
        }
    }

    public async Task ExportToStreamAsync(string distro, BackupFormat format, Stream output, CancellationToken cancellationToken = default)
    {
        var call = $"export {distro} - {format.WslFormatName()}";
        Begin(call);
        var registration = Require(distro, call);
        if (format == BackupFormat.Vhd || !Capabilities.Supports(format))
            throw Fail(call, $"The export format '{format.WslFormatName()}' is not supported.");
        lock (_gate)
            _attached.Add(distro);
        SetRunning(distro, false);
        var bytes = BuildArchive(registration, format);
        const int chunks = 20;
        var chunkSize = Math.Max(1, (bytes.Length + chunks - 1) / chunks);
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            await output.WriteAsync(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)), cancellationToken);
            if (OperationDelay > TimeSpan.Zero)
                await Task.Delay(OperationDelay / chunks, cancellationToken);
        }
        AfterExport?.Invoke(distro);
    }

    public async Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, Func<Stream> input, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var spool = Path.Combine(Path.GetTempPath(), $"wbm-fake-stdin-{Guid.NewGuid():N}");
        try
        {
            await using (var source = input())
            await using (var file = File.Create(spool))
                await source.CopyToAsync(file, cancellationToken);
            return await RunInDistroWithInputAsync(distro, script, spool, timeout, cancellationToken);
        }
        finally
        {
            File.Delete(spool);
        }
    }

    private Task ImportCore(string call, string distro, string installDirectory, string file, ImportOptions options)
    {
        Begin(call);
        if (!File.Exists(file))
            throw Fail(call, "The system cannot find the file specified.");
        var vhd = Path.Combine(installDirectory, "ext4.vhdx");
        lock (_gate)
        {
            if (_distros.Any(d => string.Equals(d.Name, distro, StringComparison.OrdinalIgnoreCase)))
                throw Fail(call, "A distribution with the supplied name already exists. Error code: Wsl/Service/RegisterDistro/ERROR_ALREADY_EXISTS");
            if (File.Exists(vhd))
                throw Fail(call, "The file exists. Error code: Wsl/Service/RegisterDistro/ERROR_FILE_EXISTS");
            Directory.CreateDirectory(installDirectory);
            File.Copy(file, vhd);
            // A full backup that starts a chain (made by --listed-incremental) says what the distro holds.
            if (!options.IsVhd && FakeIncrementalTar.HasDumpdirs(File.ReadAllBytes(file)))
            {
                var imported = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
                using var archive = File.OpenRead(file);
                FakeIncrementalTar.Apply(imported, archive);
                DistroFiles[distro] = imported;
            }
            _distros.Add(new DistroRegistration
            {
                Id = Guid.NewGuid(),
                Name = distro,
                BasePath = installDirectory,
                Version = options.IsVhd ? 2 : options.Version ?? 2,
                DefaultUid = 0,
            });
            if (!options.IsVhd)
                _attached.Add(distro); // a tar import unpacks inside the VM
        }
        return Task.CompletedTask;
    }

    /// <summary>What <c>wsl --list --online</c> offers (a few of the real list of 2026-11).</summary>
    public List<OnlineDistro> OnlineDistros { get; } =
    [
        new("Ubuntu", "Ubuntu"),
        new("Ubuntu-24.04", "Ubuntu 24.04 LTS"),
        new("Debian", "Debian GNU/Linux"),
        new("kali-linux", "Kali Linux Rolling"),
        new("AlmaLinux-10", "AlmaLinux OS 10"),
        new("archlinux", "Arch Linux"),
        new("FedoraLinux-44", "Fedora Linux 44"),
        new("openSUSE-Tumbleweed", "openSUSE Tumbleweed"),
    ];

    public Task<IReadOnlyList<OnlineDistro>> ListOnlineAsync(CancellationToken cancellationToken = default)
    {
        Begin("list --online");
        return Task.FromResult<IReadOnlyList<OnlineDistro>>(OnlineDistros.ToList());
    }

    /// <summary>
    /// Like <c>wsl --install --no-launch</c>: registers the distro (as root, its first-run setup still to come, the way WSL 2.4+ records a
    /// tar-based install) with a small disk image in the folder. The same refusals as the real one for a taken or invalid name.
    /// </summary>
    public async Task InstallAsync(InstallSpec spec, CancellationToken cancellationToken = default)
    {
        var call = string.Join(' ', spec.Arguments()).Replace("--install ", "install ", StringComparison.Ordinal);
        Begin(call);
        if (spec.Name.Length == 0 || !spec.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            throw Fail(call, $"Invalid distribution name: \"{spec.Name}\".{(char)10}Error code: Wsl/Service/RegisterDistro/E_INVALIDARG");
        OnlineDistro? online = null;
        if (spec.FromFile is { } file)
        {
            if (!File.Exists(file))
                throw Fail(call, $"The system cannot find the file specified.{(char)10}Error code: Wsl/InstallDistro/ERROR_FILE_NOT_FOUND");
        }
        else
        {
            online = OnlineDistros.FirstOrDefault(d => string.Equals(d.Name, spec.Distro, StringComparison.OrdinalIgnoreCase))
                ?? throw Fail(call, $"Invalid distribution name: '{spec.Distro}'.{(char)10}To get a list of valid distributions, use 'wsl.exe --list --online'.{(char)10}Error code: Wsl/InstallDistro/WSL_E_DISTRO_NOT_FOUND");
        }
        lock (_gate)
        {
            if (_distros.Any(d => string.Equals(d.Name, spec.Name, StringComparison.OrdinalIgnoreCase)))
                throw Fail(call, $"A distribution with the supplied name already exists. Use --name to choose a different name.{(char)10}Error code: Wsl/Service/RegisterDistro/ERROR_ALREADY_EXISTS");
        }
        var version = spec.Version ?? DefaultVersion;
        Directory.CreateDirectory(spec.Location);
        if (version >= 2)
            await WriteSlowlyAsync(Path.Combine(spec.Location, "ext4.vhdx"), new byte[Math.Max(ArchivePaddingBytes, 4096)], cancellationToken);
        else
            Directory.CreateDirectory(Path.Combine(spec.Location, "rootfs"));
        var flavor = online is null ? "fakelinux" : online.Name.Split('-', '_')[0].ToLowerInvariant();
        lock (_gate)
        {
            _distros.Add(new DistroRegistration
            {
                Id = Guid.NewGuid(),
                Name = spec.Name,
                BasePath = spec.Location,
                Version = version,
                DefaultUid = 0,
                Flavor = flavor,
                OsVersion = online is null ? "1.0" : "13",
                SetupPending = true,
                IsModern = true,
            });
        }
    }

    /// <summary>Plays the person finishing a new distro's first-run setup in a terminal: a user with uid 1000, which it now opens as.</summary>
    public void CompleteSetup(string name)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new WbmException($"There's no WSL distro named '{name}'.");
            _distros[index] = _distros[index] with { SetupPending = false, DefaultUid = 1000 };
        }
    }

    public Task ImportInPlaceAsync(string distro, string vhdPath, CancellationToken cancellationToken = default)
    {
        var call = $"import-in-place {distro} {vhdPath}";
        Begin(call);
        if (!File.Exists(vhdPath))
            throw Fail(call, "The system cannot find the file specified.");
        lock (_gate)
        {
            if (_distros.Any(d => string.Equals(d.Name, distro, StringComparison.OrdinalIgnoreCase)))
                throw Fail(call, "A distribution with the supplied name already exists.");
            _distros.Add(new DistroRegistration
            {
                Id = Guid.NewGuid(),
                Name = distro,
                BasePath = Path.GetDirectoryName(vhdPath)!,
                VhdFileName = Path.GetFileName(vhdPath),
                Version = 2,
                DefaultUid = 0,
            });
        }
        return Task.CompletedTask;
    }

    public Task TerminateAsync(string distro, CancellationToken cancellationToken = default)
    {
        var call = $"terminate {distro}";
        Begin(call);
        Require(distro, call);
        SetRunning(distro, false);
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(string distro, CancellationToken cancellationToken = default)
    {
        var call = $"unregister {distro}";
        Begin(call);
        var registration = Require(distro, call);
        lock (_gate)
        {
            _distros.Remove(registration);
            _running.Remove(distro);
            _attached.Remove(distro);
            if (_defaultId == registration.Id)
                _defaultId = null;
        }
        if (registration.VhdPath is { } vhd && File.Exists(vhd))
            File.Delete(vhd);
        return Task.CompletedTask;
    }

    public Task SetDefaultAsync(string distro, CancellationToken cancellationToken = default)
    {
        var call = $"set-default {distro}";
        Begin(call);
        var registration = Require(distro, call);
        lock (_gate)
            _defaultId = registration.Id;
        return Task.CompletedTask;
    }

    /// <summary>The largest size each distro's disk was last resized to.</summary>
    public Dictionary<string, long> ResizedTo { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A resize to less than this fails the way WSL does when the files don't fit.</summary>
    public long MinimumResizeBytes { get; set; }

    /// <summary>Output the next resize fails with (once), to try the e2fsck exit-code-1 case of WSL before 3.0.4.</summary>
    public string? NextResizeFailure { get; set; }

    /// <summary>Users that exist in every fake distro besides root.</summary>
    public HashSet<string> KnownUsers { get; } = new(StringComparer.Ordinal) { "user" };

    public Task MoveAsync(string distro, string folder, CancellationToken cancellationToken = default)
    {
        var call = $"manage {distro} --move {folder}";
        Begin(call);
        var registration = Require(distro, call);
        RequireStopped(distro, call);
        var oldDisk = registration.VhdPath;
        Directory.CreateDirectory(folder);
        if (oldDisk is not null && File.Exists(oldDisk))
            File.Move(oldDisk, Path.Combine(folder, registration.VhdFileName));
        lock (_gate)
        {
            var index = _distros.IndexOf(registration);
            _distros[index] = registration with { BasePath = folder };
        }
        return Task.CompletedTask;
    }

    public Task ResizeAsync(string distro, string size, CancellationToken cancellationToken = default)
    {
        var call = $"manage {distro} --resize {size}";
        Begin(call);
        Require(distro, call);
        RequireStopped(distro, call);
        if (NextResizeFailure is { } failure)
        {
            NextResizeFailure = null;
            throw Fail(call, failure);
        }
        // As WSL before 3.0.4: e2fsck repairs the file system, and its "errors fixed" fails the resize.
        if (DamagedDisks.Remove(distro))
            throw Fail(call, "e2fsck 1.47.0 (5-Feb-2023)\n/usr/sbin/e2fsck: Superblock invalid, trying backup blocks...\nPass 1: Checking inodes, blocks, and sizes\n" +
                "Free blocks count wrong for group #2 (248, counted=7).\nFix? yes\n\nFree inodes count wrong for group #0 (8180, counted=7659).\nFix? yes\n\n" +
                "Failed to resize disk.\nError code: Wsl/Service/E_FAIL");
        DistroManageService.TryParseSize(size, out var bytes, out _);
        if (bytes < MinimumResizeBytes)
            throw Fail(call, $"e2fsck 1.47.0 (5-Feb-2023)\nresize2fs 1.47.0 (5-Feb-2023)\n/usr/sbin/resize2fs: New size smaller than minimum ({MinimumResizeBytes / 4096})\n\nFailed to resize disk.\nError code: Wsl/Service/E_FAIL");
        lock (_gate)
            ResizedTo[distro] = bytes;
        return Task.CompletedTask;
    }

    public Task CompactAsync(string distro, CancellationToken cancellationToken = default)
    {
        var call = $"manage {distro} --compact";
        Begin(call);
        var registration = Require(distro, call);
        RequireStopped(distro, call);
        if (registration.VhdPath is { } vhd && File.Exists(vhd))
        {
            using var disk = new FileStream(vhd, FileMode.Open, FileAccess.Write);
            disk.SetLength(disk.Length * 7 / 10);
        }
        return Task.CompletedTask;
    }

    /// <summary>The version new distros get (<c>wsl --set-default-version</c>).</summary>
    public int DefaultVersion { get; private set; } = 2;

    public Task SetVersionAsync(string distro, int version, CancellationToken cancellationToken = default)
    {
        var call = $"set-version {distro} {version}";
        Begin(call);
        var registration = Require(distro, call);
        RequireStopped(distro, call);
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == registration.Id);
            _distros[index] = _distros[index] with { Version = version };
        }
        return Task.CompletedTask;
    }

    public Task SetDefaultVersionAsync(int version, CancellationToken cancellationToken = default)
    {
        Begin($"set-default-version {version}");
        DefaultVersion = version;
        return Task.CompletedTask;
    }

    public Task<string> GetStatusTextAsync(CancellationToken cancellationToken = default)
    {
        Begin("status");
        var defaultName = _distros.FirstOrDefault(d => d.Id == _defaultId)?.Name;
        return Task.FromResult((defaultName is null ? "" : $"Default Distribution: {defaultName}\n") + $"Default Version: {DefaultVersion}");
    }

    public Task SetDefaultUserAsync(string distro, string user, CancellationToken cancellationToken = default)
    {
        var call = $"manage {distro} --set-default-user {user}";
        Begin(call);
        var registration = Require(distro, call);
        if (user != "root" && !KnownUsers.Contains(user))
            throw new WslCommandException("wsl " + call, 1, $"id: unknown user {user}");
        SetDefaultUid(registration.Id, user == "root" ? 0 : 1000);
        return Task.CompletedTask;
    }

    // A disk that is running, or that the VM still holds, can't be changed: the real wsl.exe says this with WSL_E_DISTRO_NOT_STOPPED.
    private void RequireStopped(string distro, string call)
    {
        lock (_gate)
        {
            if (_running.Contains(distro) || _attached.Contains(distro))
                throw Fail(call, "The operation could not be completed because the VHD is currently in use. Error code: Wsl/Service/WSL_E_DISTRO_NOT_STOPPED");
        }
    }

    public Task<bool> WaitForVmToStopAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Begin("wait-for-vm-stop");
        lock (_gate)
        {
            // A running distro keeps the VM up for good; otherwise it stops and lets go of every disk.
            if (_running.Count > 0)
                return Task.FromResult(false);
            _attached.Clear();
            return Task.FromResult(true);
        }
    }

    // ---- helpers ----

    private void Begin(string call)
    {
        lock (_gate)
            Calls.Add(call);
        if (FailWhen?.Invoke(call) is { } error)
            throw error;
    }

    private DistroRegistration Require(string distro, string call) =>
        this.Find(distro) ?? throw Fail(call, "There is no distribution with the supplied name. Error code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND");

    private static WslCommandException Fail(string call, string message) => new("wsl " + call, -1, message);

    private byte[] BuildArchive(DistroRegistration distro, BackupFormat format)
    {
        var padding = new byte[ArchivePaddingBytes];
        Random.Shared.NextBytes(padding);
        if (format is BackupFormat.Vhd or BackupFormat.TarXz)
            return padding; // Opaque formats: only size and checksum matter to the app.

        using var tarBytes = new MemoryStream();
        using (var writer = new TarWriter(tarBytes, TarEntryFormat.Pax, leaveOpen: true))
        {
            AddFile(writer, "./etc/os-release", Encoding.UTF8.GetBytes($"NAME=\"Fake Linux\"\nPRETTY_NAME=\"Fake Linux ({distro.Name})\"\nID=fakelinux\n"));
            AddFile(writer, "./home/user/notes.txt", Encoding.UTF8.GetBytes($"Backup of {distro.Name}\n"));
            AddFile(writer, "./var/lib/filler.bin", padding);
            foreach (var (name, contents) in ArchiveExtraFiles)
                AddFile(writer, "./" + name.TrimStart('/'), contents);
        }
        if (format == BackupFormat.Tar)
            return tarBytes.ToArray();

        using var gzBytes = new MemoryStream();
        using (var gzip = new GZipStream(gzBytes, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(tarBytes.GetBuffer(), 0, (int)tarBytes.Length);
        return gzBytes.ToArray();
    }

    private static void AddFile(TarWriter writer, string name, byte[] contents) =>
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(contents) });

    private async Task WriteSlowlyAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        const int chunks = 20;
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        var chunkSize = Math.Max(1, (bytes.Length + chunks - 1) / chunks);
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            await file.WriteAsync(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)), ct);
            await file.FlushAsync(ct);
            if (OperationDelay > TimeSpan.Zero)
                await Task.Delay(OperationDelay / chunks, ct);
        }
    }
}
