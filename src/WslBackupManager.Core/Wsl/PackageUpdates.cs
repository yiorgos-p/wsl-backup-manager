using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Wsl;

/// <summary>A Linux package manager the app can run unattended, and how.</summary>
/// <param name="Name">The program, as the distro has it (<c>apt-get</c>, <c>dnf</c>, …).</param>
/// <param name="Script">The update, as root, without questions (it runs with no terminal).</param>
public sealed record PackageManager(string Name, string Script)
{
    /// <summary>
    /// What each one runs. Nothing is installed or removed beyond what the update itself needs; changed configuration files keep the
    /// distro's own version (apt's <c>--force-confold</c>), as a person answering "keep" would. The app adds no signing keys; a package
    /// manager may still trust keys its own repository files name (dnf does), as it would for a person running it.
    /// </summary>
    public static PackageManager Apt { get; } = new("apt-get",
        "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade");

    public static PackageManager Dnf { get; } = new("dnf", "dnf -y upgrade --refresh");

    /// <summary>
    /// zypper ends with 102 when a restart is suggested and 103 when it updated itself (then it is run once more): both after a good update.
    /// Licences are agreed to, as a person would have to: without that, non-interactive zypper answers no and stops.
    /// </summary>
    public static PackageManager Zypper { get; } = new("zypper", ZypperScript("update"));

    /// <summary>openSUSE Tumbleweed is a rolling release: it is brought up to date with <c>dup</c>, as its own documentation says.</summary>
    public static PackageManager ZypperRolling { get; } = new("zypper", ZypperScript("dup"));

    private static string ZypperScript(string verb) =>
        $"zypper --non-interactive refresh && {{ zypper --non-interactive {verb} --auto-agree-with-licenses; rc=$?; " +
        $"if [ $rc -eq 103 ]; then zypper --non-interactive {verb} --auto-agree-with-licenses; rc=$?; fi; " +
        "case $rc in 102|103) rc=0;; esac; exit $rc; }";

    /// <summary>Arch images are often months old: their keyring is brought up to date first, or newer packages' signatures are refused.</summary>
    public static PackageManager Pacman { get; } = new("pacman", "pacman -Sy --needed --noconfirm archlinux-keyring && pacman -Su --noconfirm");

    public static PackageManager Apk { get; } = new("apk", "apk update && apk upgrade");

    /// <summary>What <see cref="PackageUpdateService"/> runs in the distro to find out: its os-release ID, and which of the programs it has.</summary>
    public const string DetectScript =
        ". /etc/os-release 2>/dev/null; echo \"ID=$ID\"; for m in apt-get dnf zypper pacman apk; do command -v \"$m\" >/dev/null 2>&1 && echo \"PM=$m\"; done; true";

    /// <summary>The package manager <see cref="DetectScript"/>'s output names, the first of apt, dnf, zypper, pacman, apk the distro has; null for none.</summary>
    public static PackageManager? FromDetectOutput(string output)
    {
        var lines = output.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var id = lines.FirstOrDefault(l => l.StartsWith("ID=", StringComparison.Ordinal))?[3..].Trim('"', '\'') ?? "";
        var have = lines.Where(l => l.StartsWith("PM=", StringComparison.Ordinal)).Select(l => l[3..]).ToHashSet(StringComparer.Ordinal);
        if (have.Contains("apt-get"))
            return Apt;
        if (have.Contains("dnf"))
            return Dnf;
        if (have.Contains("zypper"))
            return id.Contains("tumbleweed", StringComparison.OrdinalIgnoreCase) || id.Contains("slowroll", StringComparison.OrdinalIgnoreCase) ? ZypperRolling : Zypper;
        if (have.Contains("pacman"))
            return Pacman;
        return have.Contains("apk") ? Apk : null;
    }
}

public sealed record UpdateRequest
{
    public required string Distro { get; init; }

    /// <summary>Take a safety backup first (default): the way back if the update leaves the distro broken.</summary>
    public bool SafetyBackup { get; init; } = true;

    /// <summary>The safety backup is an export, which stops a running distro: only with its owner's yes.</summary>
    public bool StopIfRunning { get; init; }
}

/// <param name="Starts">False when the distro didn't start (or didn't answer) afterwards: put it back from <see cref="SafetyBackup"/>.</param>
/// <param name="Output">The last lines the package manager printed, for when it failed or the distro doesn't start.</param>
/// <param name="Interrupted">The update was stopped partway (it ran too long, or was cancelled): its packages may be half-updated.</param>
/// <param name="Cancelled">It was stopped by Cancel (a batch stops there too).</param>
public sealed record UpdateResult(string Distro, string Manager, bool Updated, bool Starts, string Message, BackupEntry? SafetyBackup, string Output,
    bool Interrupted = false, bool Cancelled = false)
{
    /// <summary>The update went through and the distro starts.</summary>
    public bool Succeeded => Updated && Starts;

    /// <summary>There is a safety backup, and the distro doesn't start afterwards, or may be half-updated.</summary>
    public bool CanPutBack => (!Starts || Interrupted) && SafetyBackup is not null;
}

/// <summary>
/// Updates a distro's packages with its own package manager (v0.16), after a safety backup: the way back if the update leaves it broken.
/// Afterwards the distro has to start and answer as its default user; one that doesn't is reported, with its safety backup to put back
/// (<see cref="RestoreService.ReplaceAsync"/>). So is one whose update was stopped partway (too long, or Cancel): that one is reported
/// rather than thrown, so its safety backup is still named. Nothing is put back on its own: the person decides.
/// </summary>
public sealed partial class PackageUpdateService(IWslClient wsl, IDistroRegistry registry, DistroManageService manage, ActivityLog? activity = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>How long an update may take: a large one on a slow line can take a while, but one hanging on a question never ends.</summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(60);

    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Which package manager the distro has (it is started to look, if it isn't running); null for none the app knows.</summary>
    public async Task<PackageManager?> DetectAsync(string distro, CancellationToken ct = default)
    {
        var result = await wsl.RunInDistroAsync(distro, PackageManager.DetectScript, TimeSpan.FromMinutes(2), ct);
        if (result.ExitCode != 0)
            throw new WbmException($"Couldn't look inside {distro}: {FirstLines(result.CombinedOutput)}");
        return PackageManager.FromDetectOutput(result.StandardOutput);
    }

    /// <summary>Why the distro can't be updated here (null when it can). Doesn't start it.</summary>
    public string? Check(string distro)
    {
        var target = registry.Find(distro);
        if (target is null)
            return $"There's no distro named {distro}.";
        if (!target.IsReady)
            return $"{target.Name} is busy (installing, converting or uninstalling). Try again later.";
        if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool)
            return $"{target.Name} belongs to {tool}, which updates it itself.";
        if (target.SetupPending)
            return $"{target.Name}'s setup isn't finished: open it once in a terminal first.";
        return null;
    }

    public async Task<UpdateResult> UpdateAsync(UpdateRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var name = registry.Find(request.Distro)?.Name ?? request.Distro;
        try
        {
            var result = await UpdateCoreAsync(request, reporter, progress, ct);
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "update", name, result.Succeeded, result.Message));
            return result;
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "update", name, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    private async Task<UpdateResult> UpdateCoreAsync(UpdateRequest request, ProgressReporter reporter, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (Check(request.Distro) is { } problem)
            throw new WbmException(problem);
        var target = registry.Get(request.Distro);
        var wasRunning = (await wsl.GetRunningAsync(ct)).Contains(target.Name);
        if (wasRunning && request.SafetyBackup && !request.StopIfRunning)
            throw new DistroRunningException(target.Name, "Its safety backup");

        // A stopped distro is backed up before it is looked at (v0.16.1): looking starts it, and WSL then keeps its disk for a while
        // after it stops, which made every safety backup wait about a minute or fall back to a slower tar.gz. A running one is looked
        // at first, which costs nothing.
        Task<BackupEntry?> BackUpAsync() =>
            manage.SafetyBackupAsync(target, "pre-update", $"Automatic safety backup before updating {target.Name}'s packages", request.StopIfRunning, progress, reporter, ct);
        var safety = request.SafetyBackup && !wasRunning ? await BackUpAsync() : null;

        reporter.Stage(OperationStage.Preparing, $"Looking at {target.Name}");
        PackageManager? found = null;
        try
        {
            found = await DetectAsync(target.Name, ct);
        }
        finally
        {
            // A distro the app can't update isn't left running (looking started it), and isn't backed up for nothing.
            if (found is null)
            {
                if (!wasRunning)
                    await wsl.TerminateAsync(target.Name, CancellationToken.None);
                if (safety is not null)
                    BackupCatalog.Delete(safety);
            }
        }
        var manager = found
            ?? throw new WbmException($"{target.Name} has none of the package managers the app knows (apt, dnf, zypper, pacman, apk). Update it from inside.");

        if (request.SafetyBackup && wasRunning)
            safety = await BackUpAsync();
        var stoppedOnTheWay = !wasRunning || safety is not null;

        reporter.Stage(OperationStage.Configuring, $"Updating {target.Name}'s packages ({manager.Name}); this can take several minutes");
        ProcessResult run;
        string? stoppedPartway = null;
        var cancelled = false;
        try
        {
            run = await wsl.RunInDistroAsync(target.Name, manager.Script, Timeout, ct);
        }
        catch (Exception ex) when (ex is CommandTimedOutException or OperationCanceledException)
        {
            // Stopped partway: its packages may be half-updated. What follows still runs (it is quick), so the way back is named.
            cancelled = ex is OperationCanceledException;
            stoppedPartway = cancelled ? "it was cancelled partway" : $"it was stopped after {Format.Duration(Timeout)}";
            run = new ProcessResult(-1, "", cancelled ? "Cancelled." : ex.Message);
        }
        // What it printed, its errors last (v0.16.1): CombinedOutput has them first, so its end was the ordinary output.
        var output = LastLines(run.StandardOutput + "\n" + run.StandardError, 12);
        var error = LastLines(run.StandardError, 3) is { Length: > 0 } said ? said : LastLines(run.StandardOutput, 3);
        var updated = run.ExitCode == 0;

        // Then it has to start, as its default user, as a person opening it would: from a fresh start when it was stopped on the way
        // (that is how a broken boot shows), as it is when it ran all along (stopping it would end the person's work).
        reporter.Stage(OperationStage.Verifying, $"Checking that {target.Name} starts");
        if (stoppedOnTheWay)
            await wsl.TerminateAsync(target.Name, CancellationToken.None);
        var probe = await wsl.ProbeStartAsync(target.Name, StartTimeout, CancellationToken.None);
        var starts = probe.ExitCode == 0;
        // Not stopped again afterwards: a terminal opened in it meanwhile would end without a yes. WSL stops it when nothing runs in it.

        reporter.Report(new OperationProgress(OperationStage.Done, $"Updated {target.Name}"), force: true);
        var wayBack = safety is not null ? " Its safety backup can put it back as it was." : "";
        var message = stoppedPartway is not null
            ? $"Updating {target.Name} didn't finish: {stoppedPartway}, so its packages may be half-updated."
              + (starts ? $" It still starts.{wayBack}" : $" It doesn't start: {FirstLines(probe.CombinedOutput)}{(safety is null ? " There was no safety backup: try Diagnose." : wayBack)}")
            : (updated, starts) switch
        {
            (true, true) => $"{target.Name} is up to date ({manager.Name}{(Summary(run.StandardOutput) is { } s ? $": {s}" : "")}).",
            (false, true) => $"{manager.Name} couldn't update {target.Name}: {FirstLines(error)} {target.Name} still starts; what was updated before that stays.",
            (_, false) => $"{target.Name} doesn't start after the update: {FirstLines(probe.CombinedOutput)}"
                + (safety is not null ? " Its safety backup can put it back as it was." : " There was no safety backup: try Diagnose."),
        };
        return new UpdateResult(target.Name, manager.Name, updated, starts, message, safety, output, stoppedPartway is not null, cancelled);
    }

    /// <summary>apt's "N upgraded, N newly installed, N to remove" line, the one summary worth repeating; null for the others.</summary>
    internal static string? Summary(string output) =>
        AptSummary().Match(output) is { Success: true } m ? m.Value.TrimEnd('.') : null;

    [GeneratedRegex(@"\d+ upgraded, \d+ newly installed, \d+ to remove[^\r\n]*")]
    private static partial Regex AptSummary();

    private static string LastLines(string text, int count) =>
        string.Join('\n', text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));

    private static string FirstLines(string text) =>
        string.Join(" ", text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3));
}
