using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Wsl;

/// <summary>A new distro: from WSL's online list (<see cref="Distro"/>) or from a file (<see cref="FromFile"/>), never both.</summary>
public sealed record InstallRequest
{
    /// <summary>A name from WSL's online list, e.g. <c>Debian</c>.</summary>
    public string? Distro { get; init; }

    /// <summary>How the list shows it, e.g. "Debian GNU/Linux"; only for messages.</summary>
    public string? FriendlyName { get; init; }

    /// <summary>A <c>.wsl</c> package or a root file system archive on this PC.</summary>
    public string? FromFile { get; init; }

    /// <summary>The new distro's name.</summary>
    public required string Name { get; init; }

    /// <summary>The folder for its disk; null for <c>InstallRoot\Name</c>.</summary>
    public string? Location { get; init; }

    /// <summary>1 or 2; null for WSL's version for new distros.</summary>
    public int? Version { get; init; }

    /// <summary>The most its disk may grow to, e.g. <c>40GB</c>; null for WSL's default.</summary>
    public string? DiskSize { get; init; }

    /// <summary>Make the disk that size from the start (it then never needs to grow).</summary>
    public bool FixedSizeDisk { get; init; }
}

public sealed record InstallResult(DistroRegistration Distro, string Message);

/// <summary>
/// Installs distros with <c>wsl --install</c> (WSL 2.4+). Everything WSL would refuse with a cryptic code, or not refuse at all (a folder
/// that already holds files), is checked first and said plainly; the new distro is never opened, so its first-run setup (most distros ask
/// for a user there) happens in a terminal, with the person.
/// </summary>
public sealed class InstallService(IWslClient wsl, IDistroRegistry registry, Func<AppSettings> settings, ActivityLog? activity = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>What <c>--from-file</c> installs: WSL's own <c>.wsl</c> packages and root file system archives (a <c>.tar.gz</c> was checked for real).</summary>
    public static IReadOnlyList<string> FileExtensions { get; } = [".wsl", ".tar", ".tar.gz", ".tgz", ".tar.xz"];

    /// <summary>Free space an install from the online list needs at least: downloads run from 54 MB to 1.4 GB (2026-11), and the disk grows past that.</summary>
    public const long MinimumFreeBytes = 2L << 30;

    public async Task<IReadOnlyList<OnlineDistro>> ListOnlineAsync(CancellationToken ct = default)
    {
        if (!(await wsl.GetCapabilitiesAsync(ct)).Install)
            throw new WbmException("This version of WSL can't install a distro under a name and in a folder of your choice. Update WSL (wsl --update, or WSL in the Microsoft Store).");
        try
        {
            return await wsl.ListOnlineAsync(ct);
        }
        catch (WslCommandException e)
        {
            throw new WbmException($"Couldn't get the list of distros to install. Is this PC online? WSL said: {FirstLines(e.Output)}", e);
        }
    }

    public string DefaultLocation(string name) => Path.Combine(settings().InstallRoot, name);

    /// <summary>What is wrong with the request, as far as can be seen without WSL (null when nothing is). The dialog shows it as you type.</summary>
    public string? Check(InstallRequest request)
    {
        var name = request.Name?.Trim() ?? "";
        if (DistroNames.Validate(name) is { } badName)
            return badName;
        if (registry.Find(name) is { } taken)
            return $"There's already a distro named {taken.Name}.";

        var fromList = !string.IsNullOrWhiteSpace(request.Distro);
        var fromFile = !string.IsNullOrWhiteSpace(request.FromFile);
        if (fromList == fromFile)
            return "Choose a distro from the list, or a file to install from.";
        if (fromFile)
        {
            var file = request.FromFile!.Trim();
            if (file.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase))
                return "A disk image (.vhdx) isn't installed this way. If it's one of this app's backups, use Restore as new on the Backups page.";
            if (!FileExtensions.Any(ext => file.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                return $"Choose a .wsl package or a root file system archive ({string.Join(", ", FileExtensions)}).";
            if (!File.Exists(file))
                return $"There's no file {file}.";
        }

        if (LocationProblem(request.Location, name) is { } badFolder)
            return badFolder;

        if (request.Version is { } version && version is not (1 or 2))
            return "A distro can be WSL 1 or WSL 2.";
        if (!string.IsNullOrWhiteSpace(request.DiskSize))
        {
            if (request.Version == 1)
                return "A WSL 1 distro has no disk image, so it takes no disk size.";
            if (DistroManageService.TryParseSize(request.DiskSize, out _, out _) is { } badSize)
                return badSize;
        }
        else if (request.FixedSizeDisk)
        {
            return "A disk made at a fixed size needs that size.";
        }
        return null;
    }

    private string? LocationProblem(string? location, string name)
    {
        var chosen = string.IsNullOrWhiteSpace(location) ? DefaultLocation(name) : location.Trim();
        if (!Path.IsPathFullyQualified(chosen))
            return $"Enter a whole folder path, such as D:\\WSL\\{name}.";
        string full;
        try
        {
            // Not TrimEnd('\\'): "D:\\" would become "D:", which means "the current folder on D:".
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"'{chosen}' isn't a usable folder.";
        }
        if (File.Exists(full))
            return $"'{full}' is a file, not a folder.";
        if (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any())
            return $"'{full}' isn't empty. WSL would install into it anyway, among what is there: choose an empty or new folder.";
        if (Path.Combine(full, "ext4.vhdx").Length > 259)
            return "That folder's path is too long for WSL (it can't use paths of 260 characters or more).";
        foreach (var other in registry.GetAll())
        {
            if (string.IsNullOrWhiteSpace(other.BasePath))
                continue;
            var theirs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other.BasePath));
            if (string.Equals(full, theirs, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(theirs.EndsWith('\\') ? theirs : theirs + "\\", StringComparison.OrdinalIgnoreCase))
                return $"That folder belongs to {other.Name}. Choose one of its own.";
        }
        return null;
    }

    public async Task<InstallResult> InstallAsync(InstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var name = request.Name?.Trim() ?? "";
        try
        {
            var result = await InstallCoreAsync(request with { Name = name }, new ProgressReporter(progress, _time), ct);
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "install", name, true, result.Message));
            return result;
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "install", name, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    private async Task<InstallResult> InstallCoreAsync(InstallRequest request, ProgressReporter reporter, CancellationToken ct)
    {
        if (Check(request) is { } problem)
            throw new WbmException(problem);
        var capabilities = await wsl.GetCapabilitiesAsync(ct);
        var fromFile = !string.IsNullOrWhiteSpace(request.FromFile);
        if (!capabilities.Install || (fromFile && !capabilities.InstallFromFile))
            throw new WbmException($"This version of WSL can't install a distro {(fromFile ? "from a file" : "under a name and in a folder of your choice")}. Update WSL (wsl --update, or WSL in the Microsoft Store).");
        if (request.Version is not null && !capabilities.InstallVersion)
            throw new WbmException("This version of WSL can't choose the WSL version while installing. Leave it at WSL's default, and convert the distro afterwards.");
        string? diskSize = null;
        if (!string.IsNullOrWhiteSpace(request.DiskSize))
        {
            if (!capabilities.InstallDiskSize)
                throw new WbmException("This version of WSL can't choose the disk size while installing. Leave it empty, and resize the distro afterwards.");
            DistroManageService.TryParseSize(request.DiskSize, out _, out diskSize);
        }

        var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(request.Location) ? DefaultLocation(request.Name) : request.Location.Trim()));
        var file = fromFile ? Path.GetFullPath(request.FromFile!.Trim()) : null;
        var needed = file is null ? MinimumFreeBytes : Math.Max(MinimumFreeBytes, 3 * new FileInfo(file).Length);
        if (DiskSpace.GetAvailableBytes(location) is { } available && available < needed)
            throw new InsufficientSpaceException(location, needed, available);

        var label = file is not null ? Path.GetFileName(file) : request.FriendlyName ?? request.Distro!;
        // Kept to you, SYSTEM and Administrators from the start, as restore and clone keep theirs (v0.14.5); WSL installs into an empty folder.
        var createdHere = Backups.DistroInstaller.PrepareDirectory(location, allowNonEmpty: false);
        var spec = new InstallSpec
        {
            Distro = file is null ? request.Distro!.Trim() : null,
            FromFile = file,
            Name = request.Name,
            Location = location,
            Version = request.Version,
            DiskSize = diskSize,
            FixedDisk = request.FixedSizeDisk,
            WebDownload = capabilities.InstallWebDownload,
        };
        reporter.Stage(OperationStage.Preparing, $"Installing {request.Name}");
        try
        {
            // WSL says nothing while it works (with its output redirected it prints three lines at the end), so the progress is its disk growing.
            await FileProgress.RunAsync(() => wsl.InstallAsync(spec, ct), Path.Combine(location, "ext4.vhdx"),
                file is null ? OperationStage.Downloading : OperationStage.Importing,
                file is null ? $"Downloading and installing {label} as {request.Name}" : $"Installing {request.Name} from {label}", null, reporter);
        }
        catch (WslCommandException e)
        {
            await CleanUpAsync(request.Name, location, createdHere);
            throw Explain(e, request, label);
        }
        catch (WbmException)
        {
            // Anything else that stops it (a path too long for WSL, WSL turned off by policy): the folder made for it goes too (v0.16.1).
            await CleanUpAsync(request.Name, location, createdHere);
            throw;
        }
        catch (OperationCanceledException)
        {
            await CleanUpAsync(request.Name, location, createdHere);
            throw;
        }

        var installed = registry.Find(request.Name)
            ?? throw new WbmException($"WSL said it installed {request.Name}, but it isn't registered. Look at `wsl --list --verbose`.");
        reporter.Report(new OperationProgress(OperationStage.Done, $"Installed {request.Name}"), force: true);
        var what = installed.OsDescription is { } os ? $" ({os}, WSL {installed.Version})" : $" (WSL {installed.Version})";
        var setup = installed.SetupPending
            ? " Open it in a terminal once to finish its setup: most distros ask you to create your user there."
            : "";
        return new InstallResult(installed, $"Installed {installed.Name}{what} in {installed.BasePath}.{setup}");
    }

    /// <summary>
    /// After a failed or cancelled install (v0.15, as restore does since v0.11): WSL may have registered the name anyway, with a half-written
    /// disk. The name was free when this began, so a distro of that name in this install's folder is this install's, and is taken out; one
    /// elsewhere is another app's that took the name meanwhile, and is left alone. A folder made for the install goes with it, unless WSL
    /// still holds a distro there (its files stay, so unregistering it by hand still works).
    /// </summary>
    private async Task CleanUpAsync(string name, string location, bool createdHere)
    {
        var keepFiles = false;
        if (registry.Find(name) is { } left)
        {
            var ours = !string.IsNullOrWhiteSpace(left.BasePath)
                && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.BasePath)), location, StringComparison.OrdinalIgnoreCase);
            if (ours)
            {
                try
                {
                    await wsl.UnregisterAsync(left.Name, CancellationToken.None);
                }
                catch (Exception ex) when (ex is WbmException or WslCommandException)
                {
                    keepFiles = true;
                }
            }
            else
            {
                // No folder recorded (yet): where its files are can't be told, so nothing is deleted.
                keepFiles = string.IsNullOrWhiteSpace(left.BasePath)
                    || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.BasePath)), location, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (createdHere && !keepFiles)
            FileOps.TryDeleteDirectory(location);
    }

    /// <summary>
    /// What went wrong, in words, from WSL's error codes (they aren't translated, its messages are). Only what a code says for certain is put
    /// differently; everything else is WSL's own message: "Downloading:" is in the output of every install from the list, so it says nothing.
    /// </summary>
    private static WbmException Explain(WslCommandException e, InstallRequest request, string label)
    {
        var output = e.Output;
        if (output.Contains("ERROR_ALREADY_EXISTS", StringComparison.Ordinal))
            return new WbmException($"There's already a distro named {request.Name}.", e);
        if (output.Contains("WSL_E_DISTRO_NOT_FOUND", StringComparison.Ordinal) && request.FromFile is null)
            return new WbmException($"WSL doesn't offer a distro called '{request.Distro}'. Choose one from its list.", e);
        if (NetworkCodes.Any(code => output.Contains(code, StringComparison.OrdinalIgnoreCase)))
            return new WbmException($"Couldn't download {label}. Is this PC online? WSL said: {FirstLines(output)}", e);
        return new WbmException($"WSL couldn't install {label}: {FirstLines(output)}", e);
    }

    /// <summary>The WinINet and HTTP error codes WSL reports when a download fails (0x80072EE2 timed out, 0x80072EE7 name not resolved, …).</summary>
    private static readonly string[] NetworkCodes = ["WININET_E_", "HTTP_E_", "0x80072e", "0x80190", "INET_E_"];

    /// <summary>WSL's message without its progress lines and its "if this error was unexpected, file an issue" footer.</summary>
    internal static string FirstLines(string output) =>
        string.Join(" ", output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("If this error was unexpected", StringComparison.OrdinalIgnoreCase)
                        && !l.StartsWith("Downloading:", StringComparison.Ordinal) && !l.StartsWith("Installing:", StringComparison.Ordinal))
            .Take(3));
}
