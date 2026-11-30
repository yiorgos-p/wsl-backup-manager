using System.Diagnostics;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Wsl;

public sealed record ImportOptions(int? Version = null, bool IsVhd = false);

/// <summary>Thin, typed wrapper over wsl.exe. Every method throws <see cref="WslCommandException"/> on failure.</summary>
public interface IWslClient
{
    Task<WslCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
    /// <summary><c>wsl --version</c>, or null where it isn't available (the inbox wsl.exe of older Windows).</summary>
    Task<WslVersionInfo?> GetVersionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlySet<string>> GetRunningAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The distros WSL itself lists (<c>wsl --list --quiet</c>), to hold against what the app reads from the registry; null when it
    /// can't be told (the command failed, or this client can't ask).
    /// </summary>
    Task<IReadOnlyList<string>?> ListNamesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(null);
    Task ExportAsync(string distro, string outputFile, BackupFormat format, CancellationToken cancellationToken = default);
    Task ImportAsync(string distro, string installDirectory, string file, ImportOptions options, CancellationToken cancellationToken = default);
    Task ImportInPlaceAsync(string distro, string vhdPath, CancellationToken cancellationToken = default);
    Task TerminateAsync(string distro, CancellationToken cancellationToken = default);
    Task UnregisterAsync(string distro, CancellationToken cancellationToken = default);
    Task SetDefaultAsync(string distro, CancellationToken cancellationToken = default);

    /// <summary><c>wsl --manage &lt;distro&gt; --move &lt;folder&gt;</c>: the distro must be stopped and WSL must have let go of its disk.</summary>
    Task MoveAsync(string distro, string folder, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't move a distro.");

    /// <summary><c>wsl --manage &lt;distro&gt; --resize &lt;size&gt;</c> (a size such as <c>40GB</c>).</summary>
    Task ResizeAsync(string distro, string size, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't resize a distro.");

    /// <summary><c>wsl --manage &lt;distro&gt; --compact</c>.</summary>
    Task CompactAsync(string distro, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't compact a distro.");

    /// <summary><c>wsl --set-version &lt;distro&gt; &lt;1|2&gt;</c>: converts a (stopped) distro between WSL 1 and WSL 2. It can take minutes.</summary>
    Task SetVersionAsync(string distro, int version, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't convert a distro.");

    /// <summary><c>wsl --set-default-version &lt;1|2&gt;</c>: the version new distros get.</summary>
    Task SetDefaultVersionAsync(int version, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't set the default version.");

    /// <summary><c>wsl --status</c>, as printed (its labels are translated, so it is shown rather than parsed).</summary>
    Task<string> GetStatusTextAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't read WSL's status.");

    /// <summary><c>wsl --manage &lt;distro&gt; --set-default-user &lt;user&gt;</c>.</summary>
    Task SetDefaultUserAsync(string distro, string user, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't set a default user.");

    /// <summary><c>wsl --list --online</c>: the distros WSL can install. It asks the internet (or a list set by a company's policy).</summary>
    Task<IReadOnlyList<OnlineDistro>> ListOnlineAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't list the distros to install.");

    /// <summary><c>wsl --install …</c> as <paramref name="spec"/> says, without opening the new distro.</summary>
    Task InstallAsync(InstallSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't install a distro.");

    /// <summary>
    /// Waits for WSL's VM to shut down, which releases every distro disk. Returns false if it's still up
    /// after <paramref name="timeout"/> (it only stops once no distro has run for about a minute).
    /// </summary>
    Task<bool> WaitForVmToStopAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a shell script inside the distro as root (starting the distro if it isn't running) and returns its exit
    /// code and output. Throws <see cref="WbmException"/> when it runs longer than <paramref name="timeout"/>.
    /// </summary>
    Task<ProcessResult> RunInDistroAsync(string distro, string script, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't run commands in a distro.");

    /// <summary>Unpacks a tar archive (a file on this PC) into the distro's root folder as root, keeping owners and permissions.</summary>
    Task<ProcessResult> ExtractTarAsync(string distro, string tarFile, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't unpack files into a distro.");

    /// <summary>As the file form, with the archive read from a stream (one sealed on the way, decrypted as it is read).</summary>
    Task<ProcessResult> ExtractTarAsync(string distro, Func<Stream> tar, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't unpack files into a distro.");

    /// <summary>
    /// Runs <c>sh -c <paramref name="script"/></c> inside the distro as root with the bytes of a file on this PC as its standard input
    /// (an increment for tar to unpack, a snapshot file for <c>cat &gt; file</c>). Throws <see cref="WbmException"/> after <paramref name="timeout"/>.
    /// </summary>
    Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, string inputFile, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't run commands in a distro.");

    /// <summary>As <see cref="RunInDistroWithInputAsync(string, string, string, TimeSpan, CancellationToken)"/>, with the bytes of a stream (an encrypted increment, decrypted as it is read).</summary>
    Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, Func<Stream> input, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't run commands in a distro.");

    /// <summary><c>wsl --export &lt;distro&gt; - [--format]</c>: the export written to <paramref name="output"/> (to be encrypted on the way) instead of a file. Tar formats only.</summary>
    Task ExportToStreamAsync(string distro, BackupFormat format, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't export to a stream.");

    /// <summary><c>wsl --import &lt;distro&gt; &lt;folder&gt; -</c>: a tar backup read from <paramref name="input"/> (an encrypted one, decrypted as it is read).</summary>
    Task ImportFromStreamAsync(string distro, string installDirectory, Func<Stream> input, ImportOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't import from a stream.");

    /// <summary>Creates a file inside the distro (as root) with the contents of a file on this PC.</summary>
    Task<ProcessResult> CopyToDistroAsync(string distro, string localFile, string path, CancellationToken cancellationToken = default) =>
        RunInDistroWithInputAsync(distro, "cat > " + Backups.LiveTar.Quote(path), localFile, TimeSpan.FromMinutes(5), cancellationToken);

    /// <summary>
    /// Starts the distro as it normally starts (<c>wsl -d &lt;distro&gt; -- true</c>: its default user, through that user's shell) and returns
    /// what WSL said. A start that takes longer than <paramref name="timeout"/> is stopped, and comes back as exit code -2.
    /// </summary>
    Task<ProcessResult> ProbeStartAsync(string distro, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't start a distro.");

    /// <summary>
    /// <c>wsl -d &lt;distro&gt; -u root --exec &lt;command…&gt;</c>: runs a program as root without the default user, their shell or a login,
    /// which still works when those are broken (measured on WSL 3.0.3). <paramref name="input"/> is its standard input, if any.
    /// A command that runs longer than <paramref name="timeout"/> is stopped, and comes back as exit code -2.
    /// </summary>
    Task<ProcessResult> ExecAsRootAsync(string distro, IReadOnlyList<string> command, string? input, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't run commands in a distro.");

    /// <summary>Runs a shell script inside the distro as root, with its standard output going to <paramref name="output"/> as raw bytes.</summary>
    Task<ProcessResult> StreamFromDistroAsync(string distro, string script, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't run commands in a distro.");
}

/// <summary>
/// Runs wsl.exe: export, import, unregister, terminate, and commands or scripts inside a distro (as root, except a start the way it opens),
/// never through a shell on the Windows side.
/// </summary>
public sealed class WslClient(IProcessRunner runner, string? wslPath = null) : IWslClient
{
    private static readonly IReadOnlyDictionary<string, string> Utf8Environment =
        new Dictionary<string, string> { ["WSL_UTF8"] = "1" };

    private readonly string _wsl = wslPath ?? DefaultWslPath();
    private readonly SemaphoreSlim _capabilitiesLock = new(1, 1);
    private WslCapabilities? _capabilities;

    public static string DefaultWslPath()
    {
        var system = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        return File.Exists(system) ? system : "wsl.exe";
    }

    public async Task<WslCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        if (_capabilities is not null)
            return _capabilities;
        await _capabilitiesLock.WaitAsync(cancellationToken);
        try
        {
            if (_capabilities is null)
            {
                // `wsl --help` exits non-zero by design; only the text matters.
                var result = await RunAsync(["--help"], cancellationToken);
                var text = result.CombinedOutput;
                // No --export in the help means WSL isn't (fully) installed yet; don't pin that for the
                // lifetime of the process, the user may install it while the app is open.
                if (!text.Contains("--export", StringComparison.Ordinal))
                    return WslCapabilities.Minimal;
                _capabilities = WslCapabilities.Parse(text);
            }
            return _capabilities;
        }
        finally
        {
            _capabilitiesLock.Release();
        }
    }

    public async Task<WslVersionInfo?> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(["--version"], cancellationToken);
        return result.ExitCode == 0 ? WslVersionInfo.Parse(result.StandardOutput) : null;
    }

    public async Task<IReadOnlySet<string>> GetRunningAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(["--list", "--running", "--quiet"], cancellationToken);
        if (result.ExitCode != 0)
        {
            // Non-zero means "nothing installed/running" on several WSL builds. A real error is another matter (v0.16.1): taking it
            // for "nothing runs" would let a backup stop, or a rename change, a distro someone is working in.
            if (IsRealError(result.CombinedOutput))
                throw new WslCommandException("wsl --list --running --quiet", result.ExitCode, result.CombinedOutput);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        return result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<string>?> ListNamesAsync(CancellationToken cancellationToken = default)
    {
        ProcessResult result;
        try
        {
            result = await RunAsync(["--list", "--quiet"], cancellationToken);
        }
        catch (WbmException)
        {
            return null;
        }
        if (result.ExitCode != 0)
            return result.CombinedOutput.Contains("DISTRO_NOT_FOUND", StringComparison.Ordinal) ? [] : null;
        // Only what can be a name: a line of text WSL might print there isn't a distro.
        return result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => DistroNames.Validate(line) is null)
            .ToList();
    }

    // WSL ends its errors with a code ("Error code: Wsl/Service/E_FAIL"), which isn't translated, unlike the message.
    private static readonly System.Text.RegularExpressions.Regex ErrorCode = new(@"Wsl/[A-Za-z0-9_/]+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// WSL said why it failed, and it isn't only that no distro is installed, or that WSL is turned off by policy (nothing runs then,
    /// and the distros are still to be listed: v0.16.2).
    /// </summary>
    internal static bool IsRealError(string output) =>
        ErrorCode.Match(output) is { Success: true } code
        && !code.Value.Contains("DISTRO_NOT_FOUND", StringComparison.Ordinal)
        && !output.Contains("DISABLED_BY_POLICY", StringComparison.Ordinal);

    public async Task ExportAsync(string distro, string outputFile, BackupFormat format, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(outputFile);
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        List<string> args = ["--export", distro, outputFile];
        switch (format)
        {
            case BackupFormat.Tar:
                break;
            case BackupFormat.TarGz or BackupFormat.TarXz when capabilities.Supports(format):
                args.AddRange(["--format", format.WslFormatName()]);
                break;
            case BackupFormat.Vhd when capabilities.VhdExport == VhdExportSyntax.FormatOption:
                args.AddRange(["--format", "vhd"]);
                break;
            case BackupFormat.Vhd when capabilities.VhdExport == VhdExportSyntax.VhdFlag:
                args.Add("--vhd");
                break;
            default:
                throw new WbmException($"This version of WSL can't export {format.DisplayName()} backups. Update WSL or pick another format.");
        }
        await RunCheckedAsync(args, cancellationToken);
    }

    public Task ImportAsync(string distro, string installDirectory, string file, ImportOptions options, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(Path.Combine(installDirectory, "ext4.vhdx"));
        EnsureShortEnough(file);
        List<string> args = ["--import", distro, installDirectory, file];
        if (options.IsVhd)
            args.Add("--vhd");
        else if (options.Version is { } version)
            args.AddRange(["--version", version.ToString()]);
        return RunCheckedAsync(args, cancellationToken);
    }

    public async Task ExportToStreamAsync(string distro, BackupFormat format, Stream output, CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        List<string> args = ["--export", distro, "-"];
        switch (format)
        {
            case BackupFormat.Tar:
                break;
            case BackupFormat.TarGz or BackupFormat.TarXz when capabilities.Supports(format):
                args.AddRange(["--format", format.WslFormatName()]);
                break;
            default:
                throw new WbmException($"{format.DisplayName()} can't be exported to a stream.");
        }
        // Only the archive comes on standard output; what wsl.exe says goes to standard error. That it is one is checked (v0.16.1).
        var head = new Infrastructure.ArchiveHead(output);
        var result = await runner.StreamAsync(new ProcessSpec(_wsl, args) { Environment = Utf8Environment, StartFailureHint = "Is WSL installed?" }, head, cancellationToken);
        if (result.ExitCode != 0)
            throw new WslCommandException("wsl " + string.Join(' ', args), result.ExitCode, result.CombinedOutput);
        head.Require("WSL", format);
    }

    public async Task ImportFromStreamAsync(string distro, string installDirectory, Func<Stream> input, ImportOptions options, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(Path.Combine(installDirectory, "ext4.vhdx"));
        List<string> args = ["--import", distro, installDirectory, "-"];
        if (options.IsVhd)
            throw new WbmException("A disk image can't be imported from a stream.");
        if (options.Version is { } version)
            args.AddRange(["--version", version.ToString()]);
        var result = await runner.RunAsync(new ProcessSpec(_wsl, args) { Environment = Utf8Environment, StartFailureHint = "Is WSL installed?", StandardInputSource = input }, cancellationToken);
        if (result.ExitCode != 0)
            throw new WslCommandException("wsl " + string.Join(' ', args), result.ExitCode, result.CombinedOutput);
    }

    public Task ImportInPlaceAsync(string distro, string vhdPath, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(vhdPath);
        return RunCheckedAsync(["--import-in-place", distro, vhdPath], cancellationToken);
    }

    /// <summary>
    /// The WSL service isn't long-path aware: a path of 260+ characters fails with a misleading
    /// "path not found", even with long paths enabled in Windows. Say what's actually wrong instead.
    /// </summary>
    internal static void EnsureShortEnough(string path)
    {
        const int maxPath = 259;
        var full = Path.GetFullPath(path);
        if (full.Length > maxPath)
            throw new WbmException(
                $"WSL can't use paths longer than {maxPath} characters, and this one is {full.Length}: {full}. " +
                "Choose a shorter backup or install folder (for example D:\\WSL-Backups).");
    }

    public Task TerminateAsync(string distro, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--terminate", distro], cancellationToken);

    public Task UnregisterAsync(string distro, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--unregister", distro], cancellationToken);

    public Task SetDefaultAsync(string distro, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--set-default", distro], cancellationToken);

    public Task MoveAsync(string distro, string folder, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(Path.Combine(folder, "ext4.vhdx"));
        return RunCheckedAsync(["--manage", distro, "--move", folder], cancellationToken);
    }

    public Task ResizeAsync(string distro, string size, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--manage", distro, "--resize", size], cancellationToken);

    public Task CompactAsync(string distro, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--manage", distro, "--compact"], cancellationToken);

    public Task SetDefaultUserAsync(string distro, string user, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--manage", distro, "--set-default-user", user], cancellationToken);

    public async Task<IReadOnlyList<OnlineDistro>> ListOnlineAsync(CancellationToken cancellationToken = default) =>
        OnlineDistroList.Parse((await RunCheckedAsync(["--list", "--online"], cancellationToken)).StandardOutput);

    public Task InstallAsync(InstallSpec spec, CancellationToken cancellationToken = default)
    {
        EnsureShortEnough(Path.Combine(spec.Location, "ext4.vhdx"));
        if (spec.FromFile is { } file)
            EnsureShortEnough(file);
        return RunCheckedAsync(spec.Arguments(), cancellationToken);
    }

    public Task SetVersionAsync(string distro, int version, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--set-version", distro, version.ToString(System.Globalization.CultureInfo.InvariantCulture)], cancellationToken);

    public Task SetDefaultVersionAsync(int version, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["--set-default-version", version.ToString(System.Globalization.CultureInfo.InvariantCulture)], cancellationToken);

    public async Task<string> GetStatusTextAsync(CancellationToken cancellationToken = default) =>
        (await RunCheckedAsync(["--status"], cancellationToken)).StandardOutput.Replace("\0", "").Trim();

    public async Task<bool> WaitForVmToStopAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        // Watch the VM process rather than asking wsl.exe: talking to WSL is what keeps the VM awake.
        var deadline = DateTime.UtcNow + timeout;
        while (IsVmRunning())
        {
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        return true;
    }

    // Windows 11 names the WSL VM's process vmmemWSL; Windows 10 shows every Hyper-V VM, WSL's included, as vmmem.
    private static bool IsVmRunning()
    {
        var processes = Process.GetProcessesByName(Environment.OSVersion.Version.Build >= 22000 ? "vmmemWSL" : "vmmem");
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    public async Task<ProcessResult> RunInDistroAsync(string distro, string script, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await runner.RunAsync(InDistro(distro, script), limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CommandTimedOutException(distro, timeout);
        }
    }

    public async Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, string inputFile, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await runner.RunAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", "sh", "-c", script.ReplaceLineEndings((char)10 + "")])
            {
                Environment = Utf8Environment,
                StartFailureHint = "Is WSL installed?",
                StandardInputFile = inputFile,
            }, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CommandTimedOutException(distro, timeout);
        }
    }

    public async Task<ProcessResult> RunInDistroWithInputAsync(string distro, string script, Func<Stream> input, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await runner.RunAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", "sh", "-c", script.ReplaceLineEndings((char)10 + "")])
            {
                Environment = Utf8Environment,
                StartFailureHint = "Is WSL installed?",
                StandardInputSource = input,
            }, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CommandTimedOutException(distro, timeout);
        }
    }

    public async Task<ProcessResult> ExtractTarAsync(string distro, string tarFile, CancellationToken cancellationToken = default) =>
        await runner.RunAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", .. await ExtractCommandAsync(distro, cancellationToken)])
        {
            Environment = Utf8Environment,
            StartFailureHint = "Is WSL installed?",
            StandardInputFile = tarFile,
        }, cancellationToken);

    public async Task<ProcessResult> ExtractTarAsync(string distro, Func<Stream> tar, CancellationToken cancellationToken = default) =>
        await runner.RunAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", .. await ExtractCommandAsync(distro, cancellationToken)])
        {
            Environment = Utf8Environment,
            StartFailureHint = "Is WSL installed?",
            StandardInputSource = tar,
        }, cancellationToken);

    /// <summary>
    /// What unpacks an archive into the distro as root, keeping owners and permissions: with GNU tar, extended attributes (file
    /// capabilities among them) and ACLs too, which it only restores when asked (v0.14.1; bsdtar's -p does already, BusyBox's tar can't).
    /// Run without a shell, as before: putting a missing /bin/sh back (rescue) is one of the things it does.
    /// </summary>
    internal async Task<string[]> ExtractCommandAsync(string distro, CancellationToken cancellationToken)
    {
        var version = await runner.RunAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", "tar", "--version"]) { Environment = Utf8Environment }, cancellationToken);
        return version.ExitCode == 0 && version.StandardOutput.Split('\n')[0].Contains("GNU tar", StringComparison.Ordinal)
            ? ["tar", "-xpf", "-", "--xattrs", "--xattrs-include=*", "--acls", "-C", "/"]
            : ["tar", "-xpf", "-", "-C", "/"];
    }

    public Task<ProcessResult> StreamFromDistroAsync(string distro, string script, Stream output, CancellationToken cancellationToken = default) =>
        runner.StreamAsync(InDistro(distro, script), output, cancellationToken);

    public Task<ProcessResult> ProbeStartAsync(string distro, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunLimitedAsync(new ProcessSpec(_wsl, ["-d", distro, "--", "true"]) { Environment = Utf8Environment, StartFailureHint = "Is WSL installed?" }, timeout, cancellationToken);

    public Task<ProcessResult> ExecAsRootAsync(string distro, IReadOnlyList<string> command, string? input, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunLimitedAsync(new ProcessSpec(_wsl, ["-d", distro, "-u", "root", "--exec", .. command])
        {
            Environment = Utf8Environment,
            StartFailureHint = "Is WSL installed?",
            StandardInput = input,
        }, timeout, cancellationToken);

    /// <summary>Exit code -2: it was still running after <paramref name="timeout"/>, and was stopped.</summary>
    private async Task<ProcessResult> RunLimitedAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await runner.RunAsync(spec, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProcessResult(TimedOut, "", $"Still running after {Format.Duration(timeout)}, so it was stopped.");
        }
    }

    /// <summary>The exit code <see cref="ProbeStartAsync"/> and <see cref="ExecAsRootAsync"/> give for a command that ran out of time.</summary>
    public const int TimedOut = -2;

    // The script goes in on standard input ('sh -s'), so no quoting of it can go wrong on the way through wsl.exe.
    private ProcessSpec InDistro(string distro, string script) =>
        new(_wsl, ["-d", distro, "-u", "root", "--exec", "sh", "-s"])
        {
            Environment = Utf8Environment,
            StartFailureHint = "Is WSL installed?",
            StandardInput = script,
        };

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        runner.RunAsync(new ProcessSpec(_wsl, args) { Environment = Utf8Environment, StartFailureHint = "Is WSL installed?" }, cancellationToken);

    private async Task<ProcessResult> RunCheckedAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var result = await RunAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            var error = new WslCommandException("wsl " + string.Join(' ', args), result.ExitCode, result.CombinedOutput);
            // AllowWSL = 0: "This program is blocked by group policy ... Error code: Wsl/ERROR_ACCESS_DISABLED_BY_POLICY".
            throw result.CombinedOutput.Contains("ERROR_ACCESS_DISABLED_BY_POLICY", StringComparison.Ordinal)
                ? new WslcPolicyException(WslcPolicyBlock.WslDisabled, error)
                : error;
        }
        return result;
    }
}
