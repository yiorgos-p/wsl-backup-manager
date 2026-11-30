using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Fakes;

/// <summary>Rescue (v0.13): distros that don't start, with WSL's own words as measured on WSL 3.0.3.</summary>
public sealed partial class FakeWsl
{
    public const string MissingDiskMessage = "Failed to attach disk '{0}' to WSL2: The system cannot find the file specified. \nError code: Wsl/Service/CreateInstance/MountDisk/ERROR_FILE_NOT_FOUND\n" +
        "If this error was unexpected, please consider searching for existing issues or filing a new issue at https://github.com/microsoft/WSL/issues.\n";
    public const string ReadOnlyDiskMessage = "Failed to attach disk '{0}' to WSL2: Access is denied. \nError code: Wsl/Service/CreateInstance/MountDisk/HCS/E_ACCESSDENIED\n";
    public const string DamagedDiskMessage = "The distribution failed to start because its virtual disk is corrupted.\nError code: Wsl/Service/CreateInstance/WSL_E_DISK_CORRUPTED\n";

    /// <summary>
    /// The smallest file that has what <see cref="VhdxInfo"/> reads ([MS-VHDX] file identifier, region table with a metadata region,
    /// metadata table with the virtual disk size), 1 MiB: a stand-in disk that says how large it may grow.
    /// </summary>
    public static byte[] BuildVhdx(long virtualSize)
    {
        var file = new byte[1024 * 1024];
        "vhdxfile"u8.CopyTo(file);
        var region = 192 * 1024;
        "regi"u8.CopyTo(file.AsSpan(region));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(region + 8), 1);
        const int metadataStart = 320 * 1024;
        new Guid("8B7CA206-4790-4B9A-B8FE-575F050F886E").TryWriteBytes(file.AsSpan(region + 16));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(region + 32), metadataStart);
        "metadata"u8.CopyTo(file.AsSpan(metadataStart));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(metadataStart + 10), 2);
        // item 1: something else; item 2: the virtual disk size, whose value sits 64 KiB into the region.
        new Guid("CAA16737-FA36-4D43-B3B6-33F0AA44E76B").TryWriteBytes(file.AsSpan(metadataStart + 32));
        new Guid("2FA54224-CD1B-4876-B211-5DBED83BF4B8").TryWriteBytes(file.AsSpan(metadataStart + 64));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(metadataStart + 64 + 16), 65536 + 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(metadataStart + 65536 + 8), (ulong)virtualSize);
        return file;
    }

    /// <summary>Extra files (path in the distro, contents) in every tar archive the fake exports: a shell to put back, say.</summary>
    public Dictionary<string, byte[]> ArchiveExtraFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>Distros whose file system is damaged: they don't start until a resize (e2fsck) repairs them.</summary>
    public HashSet<string> DamagedDisks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths that are gone inside a distro (by distro): a shell, /bin/sh. Putting a path back (<see cref="DistroFiles"/>) brings it back.</summary>
    public Dictionary<string, HashSet<string>> MissingInside { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The users in a distro's /etc/passwd: root and "user" (uid 1000), with /bin/bash, unless a test says otherwise.</summary>
    public Dictionary<string, List<(int Uid, string Name, string Shell)>> PasswdOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Distros WSL itself fails to start, for a reason that isn't their disk (its words, exit code -1): root doesn't get in either.</summary>
    public Dictionary<string, string> VmFailures { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Distros that have systemd (wsl.conf's systemd = true is fine there).</summary>
    public HashSet<string> WithSystemd { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void SetDiskLocation(Guid id, string folder, string vhdFileName)
    {
        lock (_gate)
        {
            var index = _distros.FindIndex(d => d.Id == id);
            if (index < 0)
                throw new WbmException("Couldn't find the distro's registry entry to point it at its disk.");
            _distros[index] = _distros[index] with { BasePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), VhdFileName = vhdFileName };
        }
    }

    private List<(int Uid, string Name, string Shell)> Passwd(string distro) =>
        PasswdOf.TryGetValue(distro, out var users) ? users : [(0, "root", "/bin/bash"), (1000, "user", "/bin/bash")];

    private bool IsThere(string distro, string path)
    {
        if (!MissingInside.TryGetValue(distro, out var missing) || !missing.Contains(path))
            return true;
        // Put back since: the fake's put-back keeps it (merged /usr: /usr/bin/sh for /bin/sh).
        var files = DistroFiles.GetValueOrDefault(distro);
        return files is not null && (files.ContainsKey(path.TrimStart('/')) || files.ContainsKey("usr" + path));
    }

    /// <summary>Why it can't attach its disk, as WSL words it; null when it can.</summary>
    private string? AttachFailure(DistroRegistration distro)
    {
        if (distro.VhdPath is not { } vhd)
            return null;
        if (!File.Exists(vhd))
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, MissingDiskMessage, vhd);
        if ((File.GetAttributes(vhd) & FileAttributes.ReadOnly) != 0)
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, ReadOnlyDiskMessage, vhd);
        if (DamagedDisks.Contains(distro.Name))
            return DamagedDiskMessage;
        return null;
    }

    public Task<ProcessResult> ProbeStartAsync(string distro, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var call = $"start {distro}";
        Begin(call);
        var registration = Require(distro, call);
        if ((AttachFailure(registration) ?? VmFailures.GetValueOrDefault(distro)) is { } failure)
            return Task.FromResult(new ProcessResult(-1, "", failure));
        SetRunning(distro, true);
        var conf = WslConf.Parse(WslConfOf(distro));
        var users = Passwd(distro);
        var warnings = "";
        var confUser = conf.Get("user", "default");
        var user = confUser is not null ? users.FirstOrDefault(u => u.Name == confUser) : users.FirstOrDefault(u => u.Uid == registration.DefaultUid);
        if (user.Name is null)
        {
            warnings += confUser is not null ? $"<3>WSL (11) ERROR: CreateProcessParseCommon:1040: getpwnam({confUser}) failed 0\n"
                : $"<3>WSL (11) ERROR: CreateProcessParseCommon:1040: getpwuid({registration.DefaultUid}) failed 2\n";
            user = users.First(u => u.Uid == 0);
        }
        if (string.Equals(conf.Get("boot", "systemd"), "true", StringComparison.OrdinalIgnoreCase) && !WithSystemd.Contains(distro))
            warnings += "wsl: Failed to start the systemd user session for 'root'. See journalctl for more details.\n";
        if (!IsThere(distro, user.Shell))
            return Task.FromResult(new ProcessResult(1, "", warnings + $"<3>WSL (16 - Relay) ERROR: CreateProcessCommon:875: execvpe({user.Shell}) failed: No such file or directory\n"));
        return Task.FromResult(new ProcessResult(0, "", warnings));
    }

    public Task<ProcessResult> ExecAsRootAsync(string distro, IReadOnlyList<string> command, string? input, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var call = $"exec-root {distro}: {string.Join(' ', command)}";
        Begin(call);
        var registration = Require(distro, call);
        if ((AttachFailure(registration) ?? VmFailures.GetValueOrDefault(distro)) is { } failure)
            return Task.FromResult(new ProcessResult(-1, "", failure));
        SetRunning(distro, true);
        if (command is ["/usr/bin/test", "-e", var path])
            return Task.FromResult(new ProcessResult(IsThere(distro, path) ? 0 : 1, "", ""));
        // The fake has /bin/sh and /bin/bash (unless gone); no busybox, no dash.
        if (command[0] is not ("/bin/sh" or "/bin/bash" or "/usr/bin/sh" or "/usr/bin/bash") || !IsThere(distro, command[0].Replace("/usr/bin/", "/bin/")))
            return Task.FromResult(new ProcessResult(1, "", $"<3>WSL (16 - Relay) ERROR: CreateProcessCommon:875: execvpe({command[0]}) failed: No such file or directory\n"));
        if (input != RescueService.InsideScript)
            return Task.FromResult(new ProcessResult(0, "", ""));
        var output = new System.Text.StringBuilder("wbm-inside\n");
        output.Append(IsThere(distro, "/bin/sh") ? "binsh=1\n" : "binsh=0\n");
        if (WithSystemd.Contains(distro))
            output.Append("systemd=1\n");
        foreach (var (uid, name, shell) in Passwd(distro))
            output.Append($"pw:{uid}:{(IsThere(distro, shell) ? 1 : 0)}:{name}:{shell}\n");
        if (WslConfOf(distro) is { } conf)
            foreach (var line in conf.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
                output.Append($"conf:{line}\n");
        output.Append("df:1055762868:1000000000\n");
        return Task.FromResult(new ProcessResult(0, output.ToString(), ""));
    }
}
