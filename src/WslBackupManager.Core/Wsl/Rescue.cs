using System.Globalization;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Wsl;

/// <summary>Why a distro doesn't start (or starts badly), from WSL's own words and a look at its disk file. Measured on WSL 3.0.3.</summary>
public enum StartProblem
{
    None,

    /// <summary>Installing, converting or uninstalling.</summary>
    Busy,

    /// <summary>The disk file isn't where the registration says (moved by hand, or its drive is gone): <c>MountDisk/ERROR_FILE_NOT_FOUND</c>.</summary>
    DiskMissing,

    /// <summary>The disk file can't be opened for writing (read-only): <c>MountDisk/HCS/E_ACCESSDENIED</c>.</summary>
    DiskAccessDenied,

    /// <summary>Another program has the disk file open: <c>MountDisk/HCS/ERROR_SHARING_VIOLATION</c>.</summary>
    DiskInUse,

    /// <summary>Its file system is damaged: <c>WSL_E_DISK_CORRUPTED</c>.</summary>
    DiskDamaged,

    /// <summary>The default user's shell (or /bin/sh) isn't there: <c>execvpe(/bin/…) failed</c>. Root still gets in.</summary>
    ShellMissing,

    /// <summary>The default user doesn't exist (<c>getpwuid(1000) failed</c>, or <c>getpwnam(…)</c> for wsl.conf's). It starts, as root.</summary>
    UserMissing,

    /// <summary>wsl.conf asks for systemd, which the distro doesn't have: it starts about 20 s late.</summary>
    SystemdMissing,

    /// <summary>It didn't start (or answer) within the time allowed.</summary>
    TimedOut,

    /// <summary>It failed, for a reason not on the list: WSL's own words say what.</summary>
    Other,
}

public enum FindingLevel { Good, Note, Warning, Problem }

public sealed record RescueFinding(FindingLevel Level, string Title, string? Detail = null)
{
    /// <summary>About its backups, not about whether it works.</summary>
    public bool AboutBackups { get; init; }
}

public enum RescueFixKind
{
    /// <summary>Clears the disk file's read-only attribute.</summary>
    ClearReadOnly,

    /// <summary>Points the registration at the disk file where it is now.</summary>
    PointAtDisk,

    /// <summary>Has WSL check and repair the file system (<c>wsl --manage --resize</c> to the size it has, which runs <c>e2fsck -fy</c> first).</summary>
    RepairFileSystem,

    /// <summary>Makes root the default user (the registry's DefaultUid), so it opens again; the user can be set back after the repair.</summary>
    OpenAsRoot,

    /// <summary>Puts a missing file (a shell, /bin/sh) back from the newest backup that can be looked into.</summary>
    PutBackFile,

    /// <summary>Takes <c>[user] default</c> out of /etc/wsl.conf (the old file is kept beside it).</summary>
    WslConfUserOff,

    /// <summary>Takes <c>[boot] systemd</c> out of /etc/wsl.conf.</summary>
    WslConfSystemdOff,

    /// <summary>Takes <c>[boot] command</c> out of /etc/wsl.conf.</summary>
    WslConfBootCommandOff,

    /// <summary>Restore the newest backup (as a new distro, or in its place). Done by the restore itself, not here.</summary>
    RestoreBackup,

    /// <summary>A terminal as root, without the default user's shell or login. Opened by the app or by hand, not here.</summary>
    RootTerminal,
}

/// <param name="Path">For <see cref="RescueFixKind.PointAtDisk"/>, the disk file (when one was found); for <see cref="RescueFixKind.PutBackFile"/>, the path in the distro.</param>
public sealed record RescueFix(RescueFixKind Kind, string Title, string Detail, string? Path = null)
{
    /// <summary>The first fix to try: the one that answers the problem found.</summary>
    public bool Recommended { get; init; }

    /// <summary>It writes into the distro or its disk, so a copy of the disk is made first (offered, on by default).</summary>
    public bool ChangesTheDistro => Kind is RescueFixKind.RepairFileSystem or RescueFixKind.PutBackFile
        or RescueFixKind.WslConfUserOff or RescueFixKind.WslConfSystemdOff or RescueFixKind.WslConfBootCommandOff;

    /// <summary>Done by <see cref="RescueService.FixAsync"/>; the others are handed to a restore or a terminal.</summary>
    public bool IsAutomatic => Kind is not (RescueFixKind.RestoreBackup or RescueFixKind.RootTerminal);

    /// <summary>The name on the command line: <c>wbm distro fix &lt;distro&gt; &lt;id&gt;</c>.</summary>
    public string Id => IdOf(Kind);

    public static string IdOf(RescueFixKind kind) => kind switch
    {
        RescueFixKind.ClearReadOnly => "clear-read-only",
        RescueFixKind.PointAtDisk => "point-at-disk",
        RescueFixKind.RepairFileSystem => "repair-disk",
        RescueFixKind.OpenAsRoot => "open-as-root",
        RescueFixKind.PutBackFile => "put-back",
        RescueFixKind.WslConfUserOff => "conf-user-off",
        RescueFixKind.WslConfSystemdOff => "conf-systemd-off",
        RescueFixKind.WslConfBootCommandOff => "conf-boot-command-off",
        RescueFixKind.RestoreBackup => "restore",
        RescueFixKind.RootTerminal => "root-terminal",
        _ => kind.ToString(),
    };

    public static RescueFixKind? Parse(string id) =>
        Enum.GetValues<RescueFixKind>().Cast<RescueFixKind?>().FirstOrDefault(k => string.Equals(IdOf(k!.Value), id.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <param name="Starts">It started as it normally does (perhaps with a warning).</param>
/// <param name="RootGetsIn">Root got in past the default user and their shell: the disk is fine, something inside is broken. Null when not tried.</param>
/// <param name="WslMessage">What WSL said when it was started, in its own words (its error code included).</param>
/// <param name="RootShell">The shell root got in with (for a terminal): /bin/sh, or another when that is missing.</param>
public sealed record Diagnosis(
    string Distro,
    StartProblem Problem,
    bool Starts,
    bool? RootGetsIn,
    string? WslMessage,
    IReadOnlyList<RescueFinding> Findings,
    IReadOnlyList<RescueFix> Fixes,
    BackupEntry? NewestBackup,
    IReadOnlyList<string>? RootShell)
{
    public bool IsHealthy => Problem == StartProblem.None && Findings.All(f => f.AboutBackups || f.Level is FindingLevel.Good or FindingLevel.Note);

    /// <summary>One line: what is wrong, or that nothing is.</summary>
    public string Summary => Problem switch
    {
        StartProblem.None when IsHealthy => $"{Distro} starts, and nothing looks wrong.",
        StartProblem.None => $"{Distro} starts, with something to look at.",
        StartProblem.Busy => $"{Distro} is busy (installing, converting or uninstalling).",
        StartProblem.DiskMissing => $"{Distro} can't start: its disk file isn't there.",
        StartProblem.DiskAccessDenied => $"{Distro} can't start: WSL can't write to its disk file.",
        StartProblem.DiskInUse => $"{Distro} can't start: another program has its disk file open.",
        StartProblem.DiskDamaged => $"{Distro} can't start: the file system on its disk is damaged.",
        StartProblem.ShellMissing => $"{Distro} can't start as its default user: a shell is missing.",
        StartProblem.UserMissing => $"{Distro} starts as root, because its default user doesn't exist.",
        StartProblem.SystemdMissing => $"{Distro} starts slowly: wsl.conf asks for systemd, which it doesn't have.",
        StartProblem.TimedOut => $"{Distro} didn't start in time.",
        _ => $"{Distro} doesn't start.",
    };
}

public sealed record RescueRequest
{
    public required string Distro { get; init; }
    public required RescueFixKind Fix { get; init; }

    /// <summary><see cref="RescueFixKind.PointAtDisk"/>: the disk file. <see cref="RescueFixKind.PutBackFile"/>: the path in the distro.</summary>
    public string? Path { get; init; }

    /// <summary>Copy the disk first (default) when the fix writes into the distro: kept as a safety backup, the way back.</summary>
    public bool SafetyCopy { get; init; } = true;
}

/// <param name="StartsNow">Whether it started after the fix (null when that wasn't tried).</param>
public sealed record RescueResult(string Message, bool? StartsNow, BackupEntry? SafetyCopy = null, string? Warning = null);

/// <summary>
/// Rescue (v0.13): says why a distro doesn't start, and fixes what can be fixed. Diagnose changes nothing (it starts the distro, which is
/// what failed, and stops it again if it wasn't running). A fix that writes into the distro or its disk makes a copy of the disk first.
/// </summary>
public sealed class RescueService(
    IWslClient wsl,
    IDistroRegistry registry,
    DistroManageService manage,
    WslConfService wslConf,
    BackupBrowser browser,
    Func<AppSettings> settings,
    ActivityLog? activity = null,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>How long a start may take before it counts as hanging (systemd that isn't there costs about 20 s).</summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>A start slower than this is worth a word.</summary>
    public static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(15);

    /// <summary>Less free space than this on the disk file's drive is worth a word: the disk grows as files are written.</summary>
    public const long LowSpace = 1L << 30;

    /// <summary>The shells tried, in order, for root to get in with: the first that is there.</summary>
    internal static readonly IReadOnlyList<string[]> Shells =
    [
        ["/bin/sh"], ["/usr/bin/sh"], ["/bin/bash"], ["/usr/bin/bash"], ["/bin/busybox", "sh"], ["/usr/bin/busybox", "sh"], ["/bin/dash"],
    ];

    /// <summary>What is looked at inside, with nothing but the shell's own commands (and df, if it is there).</summary>
    internal const string InsideScript = """
        printf '%s\n' wbm-inside
        if [ -e /bin/sh ]; then printf '%s\n' binsh=1; elif [ -L /bin/sh ]; then printf '%s\n' binsh=dangling; else printf '%s\n' binsh=0; fi
        for f in /usr/lib/systemd/systemd /lib/systemd/systemd; do if [ -x "$f" ]; then printf '%s\n' systemd=1; break; fi; done
        while IFS=: read -r n x u g c h s; do [ -n "$s" ] || s=/bin/sh; if [ -x "$s" ]; then ok=1; elif [ -e "$s" ]; then ok=2; else ok=0; fi; printf '%s\n' "pw:$u:$ok:$n:$s"; done < /etc/passwd
        if [ -f /etc/wsl.conf ]; then while IFS= read -r l || [ -n "$l" ]; do printf '%s\n' "conf:$l"; done < /etc/wsl.conf; fi
        df -Pk / 2>/dev/null | while read -r fs size used avail rest; do case "$size" in [0-9]*) printf '%s\n' "df:$size:$avail";; esac; done
        true
        """;

    // ---- diagnose ----

    public async Task<Diagnosis> DiagnoseAsync(string distro, CancellationToken ct = default)
    {
        var target = registry.Get(distro);
        var findings = new List<RescueFinding>();
        var fixes = new List<RescueFix>();
        var newest = NewestBackup(target.Name);
        if (!target.IsReady)
            return new Diagnosis(target.Name, StartProblem.Busy, false, null, null,
                [new RescueFinding(FindingLevel.Problem, "It is busy", "WSL is installing, converting or uninstalling it. Try again when that is done.")], [], newest, null);

        // The disk file, from Windows' side: nothing is started for this.
        var known = StartProblem.None;
        if (target.VhdPath is { } vhd)
        {
            if (!File.Exists(vhd))
            {
                known = StartProblem.DiskMissing;
                var found = LookElsewhere(target, settings().BackupRoot);
                var gone = DriveGone(vhd);
                findings.Add(new RescueFinding(FindingLevel.Problem, "Its disk file isn't there",
                    $"WSL looks for it at {vhd}." + (gone is not null ? $" Drive {gone} isn't there: if it is a drive that can be unplugged, plug it back in, and it starts as before." : "")));
                // A file at the same place on another drive may be an old copy (a mirror, a backup drive): offered, never chosen for you.
                if (found is not null)
                    findings.Add(new RescueFinding(FindingLevel.Note, $"A disk file is at the same place on drive {found[..2]}",
                        $"{found}, last changed {File.GetLastWriteTime(found):d MMM yyyy HH:mm}. If it is this distro's disk (its drive letter changed), point it there; if it is an older copy, don't."));
                fixes.Add(new RescueFix(RescueFixKind.PointAtDisk, found is null ? "Point it at its disk file…" : $"Point it at {found}",
                    found is null ? "If the file was moved, choose where it is now: WSL is told where to find it. The file itself isn't changed."
                        : $"WSL is told to use {found} from now on. The file itself isn't changed.", found) { Recommended = found is null && gone is null });
                AddBackupFindings(findings, fixes, newest, target.Name);
                Log("diagnose", target.Name, true, findings[0].Title);
                return new Diagnosis(target.Name, known, false, false, null, findings, fixes, newest, null);
            }
            var attributes = File.GetAttributes(vhd);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                known = StartProblem.DiskAccessDenied;
                findings.Add(new RescueFinding(FindingLevel.Problem, "Its disk file is read-only", $"WSL has to write to {vhd}, and Windows has it marked read-only."));
                fixes.Add(new RescueFix(RescueFixKind.ClearReadOnly, "Make the disk file writable", "Clears the file's read-only mark. Nothing inside it changes.") { Recommended = true });
            }
            if ((attributes & FileAttributes.Encrypted) != 0)
                findings.Add(new RescueFinding(FindingLevel.Note, "Its disk file is encrypted with Windows' file encryption (EFS)",
                    "Only your account can open it. If WSL is refused access to it, decrypt it in the file's Properties (Advanced)."));
            if ((attributes & FileAttributes.Compressed) != 0)
                findings.Add(new RescueFinding(FindingLevel.Note, "Its disk file is compressed (NTFS)", "WSL 3 starts compressed disks; it can be slower."));
            if (DiskSpace.GetAvailableBytes(target.BasePath) is { } free && free < LowSpace)
                findings.Add(new RescueFinding(FindingLevel.Warning, $"Only {Format.Bytes(free)} free on its drive",
                    "The disk file grows as the distro writes files; when the drive is full, writes inside fail. Free some space on the drive."));
        }

        bool wasRunning;
        try
        {
            wasRunning = (await wsl.GetRunningAsync(ct)).Contains(target.Name);
        }
        catch (WslCommandException)
        {
            wasRunning = true; // WSL can't say (it is what is broken): the look goes on, and nothing is stopped afterwards
        }
        try
        {
            return await DiagnoseStartedAsync(target, known, findings, fixes, newest, ct);
        }
        finally
        {
            // As it was found: a distro that was stopped is stopped again (after a cancel or a failure too).
            await StopIfStartedAsync(target.Name, wasRunning);
        }
    }

    private async Task<Diagnosis> DiagnoseStartedAsync(DistroRegistration target, StartProblem known, List<RescueFinding> findings, List<RescueFix> fixes,
        BackupEntry? newest, CancellationToken ct)
    {
        if (target.SetupPending)
            findings.Add(new RescueFinding(FindingLevel.Note, "Its first-run setup hasn't run yet",
                "It is started as root here, so the setup is left for its first terminal, where it asks for a user name and password."));

        // Started as it normally starts: what fails, in WSL's words.
        var started = _time.GetTimestamp();
        var probe = await StartAsItOpensAsync(target, ct);
        var took = _time.GetElapsedTime(started);
        var message = Clean(probe.CombinedOutput);
        var problem = Classify(probe.ExitCode, message);
        var starts = probe.ExitCode == 0;
        if (problem == StartProblem.None && known != StartProblem.None)
            problem = known;
        // Its file is there (checked above), so what WSL couldn't find is something else: its words say what.
        if (problem == StartProblem.DiskMissing)
            problem = StartProblem.Other;
        // Only when WSL says so: its own virtual machine holds the disk for a while after the distro stops, which is no problem.
        if (problem == StartProblem.DiskInUse && target.VhdPath is { } held)
        {
            var holders = FileHolders.Find(held).Where(h => !IsWsl(h.Name)).ToList();
            findings.Add(new RescueFinding(FindingLevel.Problem, "Another program has its disk file open", holders.Count > 0
                ? $"{string.Join(", ", holders.Select(h => $"{h.Name} (process {h.ProcessId})"))} has {held} open, so WSL can't attach it. Close that program and try again."
                : $"Something has {held} open, so WSL can't attach it (Windows didn't say what: a backup or antivirus program, perhaps). Close it, or restart Windows."));
        }
        if (starts)
            findings.Insert(0, new RescueFinding(problem == StartProblem.None ? FindingLevel.Good : FindingLevel.Warning,
                took > SlowStart ? $"It starts, but slowly ({Format.Duration(took)})" : "It starts", message.Length > 0 ? message : null));
        else
            findings.Insert(0, new RescueFinding(FindingLevel.Problem, problem == StartProblem.TimedOut ? $"It didn't start within {Format.Duration(StartTimeout)}" : "It doesn't start",
                message.Length > 0 ? message : null));

        bool? rootGetsIn = null;
        IReadOnlyList<string>? rootShell = null;
        switch (problem)
        {
            case StartProblem.DiskMissing or StartProblem.DiskAccessDenied or StartProblem.DiskInUse:
                rootGetsIn = false;
                if (problem == StartProblem.DiskAccessDenied && !fixes.Any(f => f.Kind == RescueFixKind.ClearReadOnly))
                    findings.Add(new RescueFinding(FindingLevel.Problem, "WSL isn't allowed to open its disk file",
                        "The file isn't marked read-only, so its permissions are the likely cause: WSL's virtual machine must be able to read and write it. " +
                        "Check the file's Security tab, or restore a backup."));
                break;
            case StartProblem.DiskDamaged:
                rootGetsIn = false;
                findings.Add(new RescueFinding(FindingLevel.Problem, "The file system on its disk is damaged",
                    "This happens after a crash or a power cut while it was writing. Its files are usually still there."));
                if ((await wsl.GetCapabilitiesAsync(ct)).ManageResize)
                    fixes.Add(new RescueFix(RescueFixKind.RepairFileSystem, "Repair the file system",
                        "WSL checks the disk and repairs what it can (e2fsck), after a copy of the disk is made. No administrator is needed.") { Recommended = true });
                else
                    findings.Add(new RescueFinding(FindingLevel.Note, "This version of WSL can't repair a disk", "Update WSL to get the repair, or restore a backup."));
                break;
            default:
                (rootGetsIn, rootShell) = await LookInsideAsync(target, problem, message, findings, fixes, ct);
                break;
        }
        if (starts && problem == StartProblem.None && took > SlowStart && !fixes.Any(f => f.Kind == RescueFixKind.WslConfBootCommandOff))
            findings.Add(new RescueFinding(FindingLevel.Note, "Something slows its start", "A service it starts, or WSL itself starting its virtual machine."));

        AddBackupFindings(findings, fixes, newest, target.Name);
        if (rootGetsIn == true && rootShell is not null)
            fixes.Add(new RescueFix(RescueFixKind.RootTerminal, "Open a terminal as root",
                $"As root, with {string.Join(' ', rootShell)}: past the default user, their shell and the login. For repairs by hand."));

        var diagnosis = new Diagnosis(target.Name, problem, starts, rootGetsIn, message.Length > 0 ? message : null, findings, Order(fixes), newest, rootShell);
        Log("diagnose", target.Name, true, diagnosis.Summary);
        return diagnosis;
    }

    private async Task<(bool? RootGetsIn, IReadOnlyList<string>? Shell)> LookInsideAsync(DistroRegistration target, StartProblem problem, string message,
        List<RescueFinding> findings, List<RescueFix> fixes, CancellationToken ct)
    {
        string? output = null;
        string[]? shell = null;
        var missingShells = new List<string>();
        foreach (var candidate in Shells)
        {
            var result = await wsl.ExecAsRootAsync(target.Name, [.. candidate, "-s"], InsideScript, StartTimeout, ct);
            var said = Clean(result.CombinedOutput);
            if (Classify(result.ExitCode, said) is StartProblem.DiskMissing or StartProblem.DiskAccessDenied or StartProblem.DiskInUse or StartProblem.DiskDamaged or StartProblem.TimedOut)
            {
                findings.Add(new RescueFinding(FindingLevel.Problem, "Root can't get in either", said));
                return (false, null);
            }
            if (said.Contains("execvpe(", StringComparison.Ordinal))
            {
                missingShells.Add(candidate[0]);
                continue;
            }
            if (result.StandardOutput.Contains("wbm-inside", StringComparison.Ordinal))
            {
                output = result.StandardOutput;
                shell = candidate;
                break;
            }
            // WSL itself failed (its exit codes are negative; a shell that ran and failed gives its own): root doesn't get in, and
            // trying the other shells would only fail the same way.
            if (result.ExitCode < 0)
            {
                findings.Add(new RescueFinding(FindingLevel.Problem, "Root can't get in either", said.Length > 0 ? said : null));
                return (false, null);
            }
        }
        var browsable = NewestBrowsableBackup(target.Name);
        if (output is null)
        {
            findings.Add(new RescueFinding(FindingLevel.Problem, "Root gets in, but none of its shells runs",
                missingShells.Count > 0 ? $"These aren't there: {string.Join(", ", missingShells)}." : "They are there, but each one failed."));
            if (browsable is not null && missingShells.Contains("/bin/sh"))
                fixes.Add(PutBack("/bin/sh", browsable, recommended: true));
            return (true, null);
        }

        var inside = Inside.Parse(output);
        var conf = WslConf.Parse(inside.WslConf);
        var confUser = conf.Get("user", "default");
        string? userName;
        string? userShell;
        bool userShellOk;
        bool userShellThere;
        if (confUser is not null)
        {
            var entry = inside.Users.FirstOrDefault(u => u.Name == confUser);
            if (entry is null)
            {
                findings.Add(new RescueFinding(FindingLevel.Problem, $"wsl.conf makes '{confUser}' the default user, and there's no such user",
                    "/etc/wsl.conf's [user] default names a user that doesn't exist, so it opens as root."));
                fixes.Add(new RescueFix(RescueFixKind.WslConfUserOff, "Take the default user out of wsl.conf",
                    "Removes [user] default from /etc/wsl.conf (the old file is kept beside it), so the user set in WSL applies again.") { Recommended = problem == StartProblem.UserMissing });
            }
            (userName, userShell, userShellOk, userShellThere) = (confUser, entry?.Shell, entry?.ShellOk ?? true, entry?.ShellThere ?? true);
        }
        else
        {
            var entry = inside.Users.FirstOrDefault(u => u.Uid == target.DefaultUid);
            if (entry is null)
            {
                findings.Add(new RescueFinding(FindingLevel.Problem, $"Its default user (user id {target.DefaultUid}) doesn't exist",
                    "WSL is set to open it as a user that isn't in /etc/passwd, so it opens as root."));
                fixes.Add(new RescueFix(RescueFixKind.OpenAsRoot, "Make root the default user",
                    "It then opens as root without the warning. Make or fix the user, then set it back (Manage: default user).") { Recommended = problem == StartProblem.UserMissing });
            }
            (userName, userShell, userShellOk, userShellThere) = (entry?.Name, entry?.Shell, entry?.ShellOk ?? true, entry?.ShellThere ?? true);
        }
        if (userName is not null && userShell is not null && !userShellOk)
        {
            findings.Add(userShellThere
                ? new RescueFinding(FindingLevel.Problem, $"{userName}'s shell, {userShell}, can't be run",
                    "It is there, but it isn't executable, so the default user can't open. As root: chmod 755 " + userShell + ".")
                : new RescueFinding(FindingLevel.Problem, $"{userName}'s shell, {userShell}, isn't there",
                    "WSL opens the default user's shell, so it can't open. A package removed or broken by an upgrade does this."));
            // Root first, when root's own shell is there (quick, and nothing inside changes); on many distros root has the same shell (bash),
            // and then only putting the shell back helps. Whether the backup has it shows when it is opened.
            var rootCanOpen = userName != "root" && confUser is null && inside.Users.FirstOrDefault(u => u.Uid == 0) is { ShellOk: true };
            if (rootCanOpen)
                fixes.Add(new RescueFix(RescueFixKind.OpenAsRoot, "Make root the default user for now",
                    $"It then opens as root. Repair {userName}'s shell (or reinstall its package), then set {userName} back (Manage: default user).") { Recommended = true });
            if (browsable is not null && !userShellThere)
                fixes.Add(PutBack(userShell, browsable, recommended: !rootCanOpen && inside.BinSh));
        }
        if (!inside.BinSh)
        {
            findings.Add(new RescueFinding(FindingLevel.Problem, inside.BinShDangling ? "/bin/sh points at a file that isn't there" : "/bin/sh is missing",
                "Most programs and package scripts need it, and the app needs it to look inside."));
            if (browsable is not null)
                fixes.Add(PutBack("/bin/sh", browsable, recommended: true));
        }
        if (string.Equals(conf.Get("boot", "systemd"), "true", StringComparison.OrdinalIgnoreCase) && !inside.HasSystemd)
        {
            findings.Add(new RescueFinding(problem == StartProblem.SystemdMissing ? FindingLevel.Problem : FindingLevel.Warning, "wsl.conf asks for systemd, which it doesn't have",
                "WSL waits for systemd at every start (about 20 seconds) and then gives up."));
            fixes.Add(new RescueFix(RescueFixKind.WslConfSystemdOff, "Turn systemd off in wsl.conf",
                "Removes [boot] systemd from /etc/wsl.conf (the old file is kept beside it).") { Recommended = true });
        }
        if (conf.Get("boot", "command") is { Length: > 0 } command)
        {
            findings.Add(new RescueFinding(FindingLevel.Note, "wsl.conf runs a command at every start", command));
            fixes.Add(new RescueFix(RescueFixKind.WslConfBootCommandOff, "Turn the start command off in wsl.conf",
                "Removes [boot] command from /etc/wsl.conf (the old file is kept beside it), in case it is what goes wrong."));
        }
        if (inside.DiskKb is { } size && inside.FreeKb is { } freeKb && size > 0 && (freeKb < size / 100 || freeKb < 100 * 1024))
            findings.Add(new RescueFinding(FindingLevel.Warning, "Its disk is full",
                $"{Format.Bytes(freeKb * 1024)} free of {Format.Bytes(size * 1024)}. Programs fail when they can't write: delete what isn't needed, or make the disk bigger (Manage: resize)."));
        if (problem == StartProblem.ShellMissing && !findings.Any(f => f.Level == FindingLevel.Problem))
            findings.Add(new RescueFinding(FindingLevel.Problem, "A program it starts with isn't there", message));
        return (true, shell);
    }

    private static RescueFix PutBack(string path, BackupEntry backup, bool recommended) =>
        new(RescueFixKind.PutBackFile, $"Put {path} back from the backup",
            $"Takes {path} out of {backup.FileName} ({backup.CreatedUtc.ToLocalTime():d MMM yyyy}) and puts it back, with its owner and permissions.", path)
        { Recommended = recommended };

    private void AddBackupFindings(List<RescueFinding> findings, List<RescueFix> fixes, BackupEntry? newest, string distro)
    {
        if (newest is null)
        {
            findings.Add(new RescueFinding(FindingLevel.Warning, "It has no backup", "Back it up as soon as it works, before anything risky.") { AboutBackups = true });
            return;
        }
        var age = _time.GetUtcNow() - newest.CreatedUtc;
        findings.Add(new RescueFinding(FindingLevel.Note, $"Its newest backup is from {newest.CreatedUtc.ToLocalTime():d MMM yyyy HH:mm}",
            $"{newest.FileName}, {(age.TotalDays >= 1 ? $"{(int)age.TotalDays} days" : "less than a day")} old.") { AboutBackups = true });
        fixes.Add(new RescueFix(RescueFixKind.RestoreBackup, "Restore the newest backup",
            $"{distro} as it was on {newest.CreatedUtc.ToLocalTime():d MMM yyyy}, as a new distro beside this one, which stays as it is. " +
            "(Replace, on the Backups page, puts it in this one's place instead.)"));
    }

    private static List<RescueFix> Order(List<RescueFix> fixes) =>
        fixes.OrderByDescending(f => f.Recommended).DistinctBy(f => (f.Kind, f.Path)).OrderByDescending(f => f.Recommended).ThenBy(f => f.Kind switch
        {
            RescueFixKind.RestoreBackup => 2,
            RescueFixKind.RootTerminal => 3,
            _ => 1,
        }).ToList();

    /// <summary>What WSL's words mean.</summary>
    internal static StartProblem Classify(int exitCode, string output)
    {
        if (exitCode == WslClient.TimedOut)
            return StartProblem.TimedOut;
        bool Has(string text) => output.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("WSL_E_DISK_CORRUPTED"))
            return StartProblem.DiskDamaged;
        if (Has("MountDisk") || Has("Failed to attach disk"))
        {
            if (Has("ERROR_FILE_NOT_FOUND") || Has("ERROR_PATH_NOT_FOUND"))
                return StartProblem.DiskMissing;
            if (Has("ERROR_SHARING_VIOLATION"))
                return StartProblem.DiskInUse;
            if (Has("E_ACCESSDENIED") || Has("ERROR_ACCESS_DENIED"))
                return StartProblem.DiskAccessDenied;
            return StartProblem.Other;
        }
        if (Has("execvpe(") && Has("failed"))
            return StartProblem.ShellMissing;
        if (Has("getpwuid(") || Has("getpwnam("))
            return StartProblem.UserMissing;
        if (Has("Failed to start the systemd user session"))
            return StartProblem.SystemdMissing;
        return exitCode == 0 ? StartProblem.None : StartProblem.Other;
    }

    // ---- fix ----

    /// <summary>
    /// Applies one repair that Diagnose offered. Repairs done by hand (a root terminal, a restore) and distros that are busy or belong to
    /// another app are refused. A repair that changes the distro takes a safety copy first unless told not to. Afterwards the distro is
    /// started the way it opens, to say whether it starts now, and stopped again if it wasn't running before.
    /// </summary>
    public async Task<RescueResult> FixAsync(RescueRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var target = registry.Get(request.Distro);
        var fix = new RescueFix(request.Fix, "", "", request.Path);
        try
        {
            if (!fix.IsAutomatic)
                throw new WbmException(request.Fix == RescueFixKind.RestoreBackup
                    ? "Restoring a backup is done by Restore (wbm restore)."
                    : "A root terminal is opened by hand: wsl -d <distro> -u root.");
            if (!target.IsReady)
                throw new WbmException($"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.");
            if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool)
                throw new WbmException($"{target.Name} belongs to {tool}, which sets it up itself: reset it in {tool}'s own settings.");
            var reporter = new ProgressReporter(progress, _time);
            var wasRunning = (await wsl.GetRunningAsync(ct)).Contains(target.Name);
            BackupEntry? copy = null;
            string done;
            bool? startsNow = null;
            try
            {
                if (fix.ChangesTheDistro && request.SafetyCopy)
                    copy = await manage.SafetyBackupAsync(target, "pre-rescue", $"Automatic copy before repairing {target.Name} ({fix.Id})", true, progress, reporter, ct);

                done = await ApplyAsync(target, request, reporter, progress, ct);

                var after = registry.Find(target.Name) ?? target;
                // Pointed at a disk that still isn't there, starting it would only say so again: not tried.
                if (request.Fix != RescueFixKind.PointAtDisk || File.Exists(after.VhdPath ?? ""))
                {
                    reporter.Stage(OperationStage.Preparing, $"Starting {target.Name} to see");
                    var probe = await StartAsItOpensAsync(after, ct);
                    startsNow = probe.ExitCode == 0;
                    var problem = Classify(probe.ExitCode, Clean(probe.CombinedOutput));
                    done += startsNow == true
                        ? problem == StartProblem.None ? $" {target.Name} starts now." : $" {target.Name} starts now, with a warning: {Clean(probe.CombinedOutput)}"
                        : $" It still doesn't start: {Clean(probe.CombinedOutput)} Diagnose it again to see what is left.";
                }
            }
            finally
            {
                await StopIfStartedAsync(target.Name, wasRunning);
            }
            reporter.Report(new OperationProgress(OperationStage.Done, done), force: true);
            var result = new RescueResult(done, startsNow, copy,
                copy is null && fix.ChangesTheDistro ? "No copy of the disk was made first." : null);
            Log("rescue", target.Name, true, $"{fix.Id}: {done}");
            return result;
        }
        catch (Exception ex)
        {
            Log("rescue", target.Name, false, $"{fix.Id}: " + (ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    private async Task<string> ApplyAsync(DistroRegistration target, RescueRequest request, ProgressReporter reporter, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        switch (request.Fix)
        {
            case RescueFixKind.ClearReadOnly:
            {
                var vhd = RequireDiskFile(target);
                File.SetAttributes(vhd, File.GetAttributes(vhd) & ~FileAttributes.ReadOnly);
                return $"{vhd} isn't read-only any more.";
            }
            case RescueFixKind.PointAtDisk:
                return PointAtDisk(target, request.Path);
            case RescueFixKind.RepairFileSystem:
                return await RepairAsync(target, reporter, ct);
            case RescueFixKind.OpenAsRoot:
            {
                // WSL's own command applies at once, to a running distro too; the registry value only from the distro's next start
                // (measured on 3.0.3: changed while it ran, the old user's shell was still tried).
                if ((await wsl.GetCapabilitiesAsync(ct)).ManageSetDefaultUser)
                    await wsl.SetDefaultUserAsync(target.Name, "root", ct);
                else
                {
                    registry.SetDefaultUid(target.Id, 0);
                    if ((await wsl.GetRunningAsync(ct)).Contains(target.Name))
                        return $"{target.Name} opens as root from its next start (it was user id {target.DefaultUid}): stop it first. Once that user is repaired, set it back in Manage (default user).";
                }
                return target.DefaultUid == 0
                    ? $"{target.Name} already opens as root."
                    : $"{target.Name} opens as root now (it was user id {target.DefaultUid}). Once that user is repaired, set it back in Manage (default user).";
            }
            case RescueFixKind.PutBackFile:
                return await PutBackAsync(target, request.Path, progress, ct);
            case RescueFixKind.WslConfUserOff or RescueFixKind.WslConfSystemdOff or RescueFixKind.WslConfBootCommandOff:
            {
                var id = request.Fix switch
                {
                    RescueFixKind.WslConfUserOff => "user.default",
                    RescueFixKind.WslConfSystemdOff => "boot.systemd",
                    _ => "boot.command",
                };
                reporter.Stage(OperationStage.Configuring, $"Changing /etc/wsl.conf in {target.Name}");
                var changed = await wslConf.ChangeAsync(new WslConfChange(target.Name, new Dictionary<string, string?> { [id] = null }) { Restart = true }, ct);
                return changed.Message;
            }
            default:
                throw new WbmException($"'{RescueFix.IdOf(request.Fix)}' isn't something the app does by itself.");
        }
    }

    private string PointAtDisk(DistroRegistration target, string? path)
    {
        if (target.Version < 2)
            throw new WbmException($"{target.Name} is a WSL 1 distro: it has no disk file.");
        if (string.IsNullOrWhiteSpace(path))
            throw new WbmException("Choose the disk file (a .vhdx).");
        var file = Path.GetFullPath(path);
        if (!File.Exists(file))
            throw new WbmException($"'{file}' isn't there.");
        if (!string.Equals(Path.GetExtension(file), ".vhdx", StringComparison.OrdinalIgnoreCase) || !IsVhdx(file))
            throw new WbmException($"'{file}' isn't a WSL disk file (a .vhdx).");
        WslClient.EnsureShortEnough(file);
        if (target.VhdPath is { } current && File.Exists(current))
            throw new WbmException($"{target.Name}'s disk is where WSL looks for it ({current}), so there's nothing to point at. To move it, use Manage: move.");
        if (IsBackup(file, settings().BackupRoot))
            throw new WbmException($"'{file}' is a backup. Used as {target.Name}'s disk it would stop being one (WSL writes into it, and cleaning up old backups would delete it). " +
                                   "Restore it instead: the backup stays as it is.");
        var other = registry.GetAll().FirstOrDefault(d => d.Id != target.Id && d.VhdPath is { } v
            && string.Equals(Path.GetFullPath(v), file, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
            throw new WbmException($"'{file}' is {other.Name}'s disk: two distros can't share one.");
        var was = target.VhdPath;
        registry.SetDiskLocation(target.Id, Path.GetDirectoryName(file)!, Path.GetFileName(file));
        return $"{target.Name} uses {file} now (it was {was}). The file wasn't changed.";
    }

    private async Task<string> RepairAsync(DistroRegistration target, ProgressReporter reporter, CancellationToken ct)
    {
        var vhd = RequireDiskFile(target);
        if (!(await wsl.GetCapabilitiesAsync(ct)).ManageResize)
            throw new WbmException("This version of WSL can't repair a disk (it does it with --manage --resize). Update WSL, or restore a backup.");
        if (VhdxInfo.TryReadVirtualSize(vhd) is not { } size)
            throw new WbmException($"Couldn't read the size of {vhd}: the file itself may be damaged, not just its file system. Restore a backup.");
        // The size it has, so nothing but the check (WSL runs e2fsck -fy before it resizes) does anything. Whole megabytes, up, never smaller.
        var megabytes = (size + (1L << 20) - 1) >> 20;
        var sizeText = megabytes.ToString(CultureInfo.InvariantCulture) + "MB";
        string? fixedText = null;
        await manage.WhileStoppedAsync(target, true, "Repairing its disk", reporter, $"Checking and repairing {target.Name}'s file system", async () =>
        {
            try
            {
                await wsl.ResizeAsync(target.Name, sizeText, ct);
            }
            // Before WSL 3.0.4 e2fsck's "errors were found and fixed" counts as a failure; the file system is repaired by then, and the second check is clean.
            catch (WslCommandException e) when (DistroManageService.OnlyTheFilesystemCheckFailed(e.Output))
            {
                fixedText = e.Output;
                await wsl.ResizeAsync(target.Name, sizeText, ct);
            }
        }, ct);
        var repairs = fixedText is null ? 0 : fixedText.Split("Fix? yes").Length - 1;
        return repairs > 0
            ? $"WSL checked {target.Name}'s file system and repaired {Format.Plural(repairs, "problem")}."
            : $"WSL checked {target.Name}'s file system.";
    }

    private async Task<string> PutBackAsync(DistroRegistration target, string? path, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/'))
            throw new WbmException("Say which file to put back, as a path in the distro (/bin/sh).");
        var backup = NewestBrowsableBackup(target.Name)
            ?? throw new WbmException($"{target.Name} has no backup the app can look into (a tar or tar.gz one), so there's nothing to take {path} from. Restore a backup instead.");
        var index = await browser.OpenAsync(backup, progress, ct);
        // A distro with /usr merged keeps /bin/sh as /usr/bin/sh (its /bin is a link).
        var found = new[] { path, "/usr" + path }.FirstOrDefault(p => index.Find(p) is { IsDirectory: false })
            ?? throw new WbmException($"{backup.FileName} doesn't have {path} either. Restore the whole backup instead.");
        // Only what is missing: rescue doesn't replace a file that is there with an older one. (A link pointing at nothing counts as missing.)
        if (await ExistsInsideAsync(target.Name, path, ct))
            throw new WbmException($"{path} is there in {target.Name}, so it isn't put back over. To replace it with the backup's, use Browse and put it back with Overwrite.");
        var paths = new List<string> { found };
        var entry = index.Find(found)!;
        // A link whose target is gone too (/bin/sh -> busybox) comes back with its target, or it would still point at nothing.
        if (entry is { Kind: BrowseKind.Link, LinkTarget: { Length: > 0 } linkTarget } && !linkTarget.Contains("..", StringComparison.Ordinal))
        {
            var targetPath = linkTarget.StartsWith('/') ? linkTarget : found[..(found.LastIndexOf('/') + 1)] + linkTarget;
            if (index.Find(targetPath) is { IsDirectory: false } && !await ExistsInsideAsync(target.Name, targetPath, ct))
                paths.Add(targetPath);
        }
        var result = await browser.PutBackAsync(new PutBackRequest { Backup = backup, Paths = paths, Distro = target.Name, KnownMissing = true }, progress, ct);
        if (result.Restored == 0)
            throw new WbmException($"{found} wasn't put back: {string.Join("; ", result.Skipped.Concat(result.Existing))}");
        return $"Put {string.Join(" and ", paths)} back from {backup.FileName}.";
    }

    // ---- helpers ----

    /// <summary>Starts it as it opens; a distro whose first-run setup hasn't run is started as root, leaving the setup to its first terminal.</summary>
    private async Task<ProcessResult> StartAsItOpensAsync(DistroRegistration target, CancellationToken ct)
    {
        if (!target.SetupPending)
            return await wsl.ProbeStartAsync(target.Name, StartTimeout, ct);
        try
        {
            return await wsl.RunInDistroAsync(target.Name, "true", StartTimeout, ct);
        }
        catch (WbmException e) when (e is not WslCommandException && !ct.IsCancellationRequested)
        {
            return new ProcessResult(WslClient.TimedOut, "", e.Message);
        }
    }

    /// <summary>Stops it if it runs now and didn't before; never fails (it is the clean-up after a cancel or a failure too).</summary>
    private async Task StopIfStartedAsync(string distro, bool wasRunning)
    {
        if (wasRunning)
            return;
        try
        {
            if ((await wsl.GetRunningAsync(CancellationToken.None)).Contains(distro))
                await wsl.TerminateAsync(distro, CancellationToken.None);
        }
        catch (WbmException)
        {
        }
    }

    /// <summary>Whether <paramref name="path"/> is there inside (as root, with test, not a shell: /bin/sh may be what is missing).</summary>
    private async Task<bool> ExistsInsideAsync(string distro, string path, CancellationToken ct)
    {
        foreach (var test in new[] { new[] { "/usr/bin/test" }, ["/bin/test"], ["/bin/busybox", "test"], ["/usr/bin/busybox", "test"] })
        {
            var result = await wsl.ExecAsRootAsync(distro, [.. test, "-e", path], null, TimeSpan.FromMinutes(1), ct);
            if (Clean(result.CombinedOutput).Contains("execvpe(", StringComparison.Ordinal))
                continue;
            if (result.ExitCode is 0 or 1)
                return result.ExitCode == 0;
            break;
        }
        throw new WbmException($"Couldn't tell whether {path} is there in {distro}, so nothing was put back. Open a terminal as root to look.");
    }

    /// <summary>A file in the backup folder, or one with a backup's note beside it: never a distro's disk.</summary>
    internal static bool IsBackup(string file, string backupRoot)
    {
        var full = Path.GetFullPath(file);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupRoot)) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || File.Exists(BackupCatalog.MetadataPathFor(full));
    }

    private static string RequireDiskFile(DistroRegistration target)
    {
        if (target.VhdPath is not { } vhd)
            throw new WbmException($"{target.Name} is a WSL 1 distro: it has no disk file.");
        if (!File.Exists(vhd))
            throw new WbmException($"{target.Name}'s disk file isn't there ({vhd}).");
        return vhd;
    }

    private BackupEntry? NewestBackup(string distro) => Backups(distro).FirstOrDefault();

    private BackupEntry? NewestBrowsableBackup(string distro) => Backups(distro).FirstOrDefault(b => BackupBrowser.WhyNot(b) is null);

    private IEnumerable<BackupEntry> Backups(string distro)
    {
        IReadOnlyList<BackupEntry> all;
        try
        {
            all = new BackupCatalog(settings().BackupRoot).Scan();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        // Not the copies made before a repair or a change: they hold the distro as it was then, broken perhaps.
        return all.Where(b => b.Kind != BackupKind.Safety && string.Equals(b.DistroName, distro, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(b => b.CreatedUtc);
    }

    /// <summary>The same path on another drive (the drive's letter changed), when there is a file there.</summary>
    internal static string? LookElsewhere(DistroRegistration target, string backupRoot)
    {
        if (target.VhdPath is not { } vhd || Path.GetPathRoot(vhd) is not { Length: 3 } root || !char.IsAsciiLetter(root[0]))
            return null;
        var rest = vhd[3..];
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || string.Equals(drive.Name, root, StringComparison.OrdinalIgnoreCase))
                    continue;
                var candidate = Path.Combine(drive.Name, rest);
                if (File.Exists(candidate) && IsVhdx(candidate) && !IsBackup(candidate, backupRoot))
                    return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    private static string? DriveGone(string path) =>
        Path.GetPathRoot(path) is { Length: 3 } root && char.IsAsciiLetter(root[0]) && !Directory.Exists(root) ? root[..2] : null;

    internal static bool IsVhdx(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var signature = new byte[8];
            return file.Read(signature) == 8 && signature.AsSpan().SequenceEqual("vhdxfile"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>WSL's own processes hold a running distro's disk; those don't count as "another program".</summary>
    private static bool IsWsl(string name) =>
        name.Contains("vmwp", StringComparison.OrdinalIgnoreCase) || name.Contains("vmmem", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Virtual Machine", StringComparison.OrdinalIgnoreCase) || name.Contains("wslservice", StringComparison.OrdinalIgnoreCase)
        || name.Contains("vmcompute", StringComparison.OrdinalIgnoreCase);

    /// <summary>WSL's words on one line, without its "please consider filing an issue" or the WSL relay's prefix.</summary>
    internal static string Clean(string output)
    {
        var lines = output.Replace("\0", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("If this error was unexpected", StringComparison.OrdinalIgnoreCase))
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^<\d>WSL \([^)]*\) (ERROR|WARNING): (\w+:\d+: )?", ""));
        return string.Join(" ", lines).Trim();
    }

    private void Log(string operation, string distro, bool success, string message) =>
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, distro, success, message));

    /// <summary>What the look inside found.</summary>
    /// <param name="ShellOk">Its shell is there and can be run.</param>
    /// <param name="ShellThere">Its shell is there (perhaps not executable).</param>
    internal sealed record PasswdEntry(int Uid, bool ShellOk, string Name, string Shell, bool ShellThere = true);

    internal sealed record Inside(bool BinSh, bool BinShDangling, bool HasSystemd, IReadOnlyList<PasswdEntry> Users, string WslConf, long? DiskKb, long? FreeKb)
    {
        public static Inside Parse(string output)
        {
            var users = new List<PasswdEntry>();
            var conf = new System.Text.StringBuilder();
            bool binSh = false, dangling = false, systemd = false;
            long? disk = null, free = null;
            foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw;
                if (line.StartsWith("conf:", StringComparison.Ordinal))
                    conf.Append(line[5..]).Append('\n');
                else if (line == "binsh=1")
                    binSh = true;
                else if (line == "binsh=dangling")
                    dangling = true;
                else if (line == "systemd=1")
                    systemd = true;
                else if (line.StartsWith("pw:", StringComparison.Ordinal) && line[3..].Split(':', 4) is [var uid, var ok, var name, var shell]
                         && int.TryParse(uid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    users.Add(new PasswdEntry(id, ok == "1", name, shell, ok != "0"));
                else if (line.StartsWith("df:", StringComparison.Ordinal) && line[3..].Split(':') is [var size, var avail]
                         && long.TryParse(size, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && long.TryParse(avail, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a))
                    (disk, free) = (s, a);
            }
            return new Inside(binSh, dangling, systemd, users, conf.ToString(), disk, free);
        }
    }
}
