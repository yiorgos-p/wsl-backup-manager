namespace WslBackupManager.Core.Backups;

/// <summary>Which tar a distro has. BusyBox's can't keep extended attributes or stay on one file system.</summary>
public enum TarFlavor
{
    Gnu,
    Bsd,
    Other,
}

/// <summary>
/// The tar command a live backup runs inside the distro, as root. Measured on WSL 3.0.3 (docs/compat/live-backups.md):
/// streamed over standard output it's about as fast as <c>wsl --export</c> and ten times faster than writing through
/// /mnt/c; it keeps permissions, owners, xattrs, file capabilities, ACLs, hard links, special files and sparse files;
/// and <c>wsl --import</c> takes it back (though WSL's import drops ACLs, as it does from its own export).
/// </summary>
public static partial class LiveTar
{
    public const string ProbeScript = "tar --version 2>&1 | head -n 1";

    public static TarFlavor Detect(string versionLine) =>
        versionLine.Contains("GNU tar", StringComparison.OrdinalIgnoreCase) ? TarFlavor.Gnu
        : versionLine.Contains("bsdtar", StringComparison.OrdinalIgnoreCase) ? TarFlavor.Bsd
        : TarFlavor.Other;

    /// <summary>
    /// The whole distro to standard output: from /, staying on its own file system (so /proc, /sys, /dev, /mnt/c and
    /// other mounts are left out but their mount points kept, as in <c>wsl --export</c>), numeric owners, with
    /// <paramref name="exclude"/> left out.
    /// </summary>
    /// <summary>The end of the name of the private folder in the distro's /tmp that holds tar's snapshot file during a backup (v0.14.5).</summary>
    public const string SnapshotFolderSuffix = ".snar.d";

    public static string Script(TarFlavor flavor, IEnumerable<string> exclude, string? snapshotFile = null)
    {
        if (snapshotFile is not null && flavor != TarFlavor.Gnu)
            throw new ArgumentException("Only GNU tar can make an increment.", nameof(snapshotFile));
        var excludes = string.Concat(exclude.Select(p => " --exclude=" + Quote("." + DistroOptions.NormalizeExclusion(p))));
        var tar = flavor switch
        {
            TarFlavor.Gnu => $"tar --create --file=- --numeric-owner --xattrs --xattrs-include='*' --acls --one-file-system --sparse"
                + (snapshotFile is null ? "" : $" --listed-incremental={Quote(snapshotFile)} --no-check-device --exclude='./tmp/wbm-*.snar' --exclude='./tmp/wbm-*{SnapshotFolderSuffix}'") + $"{excludes} -C / .",
            TarFlavor.Bsd => $"tar --create --file - --numeric-owner --xattrs --acls --one-file-system{excludes} -C / .",
            _ => throw new ArgumentOutOfRangeException(nameof(flavor), "BusyBox's tar can't make a live backup."),
        };
        // tar's exit code goes to standard error as well: wsl.exe's own can't tell tar's "a file changed" (1) from
        // wsl.exe failing (also 1).
        // tar's exit code goes in the line; the script itself ends with 0 (v0.16.4), so that anything else from wsl.exe is wsl.exe's
        // own. When it ended with tar's code, tar's 1 ("a file changed") and wsl.exe's 1 (the stream broke off) couldn't be told apart.
        return $"{tar}\nrc=$?\necho \"{ExitLinePrefix}$rc\" >&2\nexit 0";
    }

    /// <summary>
    /// Unpacks one increment (read from standard input) onto the distro's root folder: deletions and renames it records are applied.
    /// Every mount point (/proc, /mnt/c, a Windows folder /etc/fstab mounts...) is left out: an increment lists what each folder holds,
    /// and tar removes what isn't listed, so a mount point it went into would be emptied (v0.14.1: a folder mounted at a path with a
    /// space was, because /proc/mounts writes the space as \040). The names are turned back from /proc/mounts' escapes and matched
    /// literally from the top; a mount point with a line break in it stops the restore instead. Verified on Ubuntu 24.04, AlmaLinux 9
    /// and Alpine 3.24.
    /// </summary>
    public static readonly string ApplyIncrementScript = """
        tar --version 2>&1 | head -n 1 | grep -q 'GNU tar' || { echo 'GNU tar is missing in this distro, so the increment cannot be applied.'; exit 90; }
        set --
        while read -r dev mp rest; do
          [ "$mp" = / ] && continue
          case "$mp" in *'\012'*) echo "A mount point has a line break in its name ($mp), so the increment was not applied: tar could empty it."; exit 91;; esac
          mp=$(printf '%s\n' "$mp" | sed -e 's/\\040/ /g' -e 's/\\011/<TAB>/g' -e 's/\\134/\\/g')
          set -- "$@" "--exclude=.$mp"
        done < /proc/mounts
        tar --extract --file=- --listed-incremental=/dev/null --numeric-owner --xattrs --xattrs-include='*' --acls --sparse --no-check-device -p -C / --anchored --no-wildcards "$@"
        """.Replace("<TAB>", "\t", StringComparison.Ordinal);

    private const string ExitLinePrefix = "wbm-tar-exit=";

    /// <summary>tar's exit code as the script reported it; null when the script didn't get that far.</summary>
    public static int? TarExitCode(string stderr) =>
        stderr.Split('\n', StringSplitOptions.TrimEntries).LastOrDefault(l => l.StartsWith(ExitLinePrefix, StringComparison.Ordinal)) is { } line
        && int.TryParse(line.AsSpan(ExitLinePrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var code)
            ? code
            : null;

    /// <summary>tar's messages, without the script's exit line.</summary>
    public static string WithoutExitLine(string stderr) =>
        string.Join('\n', stderr.Split('\n').Where(l => !l.Trim().StartsWith(ExitLinePrefix, StringComparison.Ordinal)));

    /// <summary>GNU tar exits 1 when a file changed while it was read: expected in a running distro, so it's a warning.</summary>
    public static bool Succeeded(TarFlavor flavor, int exitCode) => exitCode == 0 || (flavor == TarFlavor.Gnu && exitCode == 1);

    public static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>
    /// The files GNU tar says changed while it read them ("tar: ./var/log/x: file changed as we read it"), leaving out
    /// mount points such as ./sys, which it says that about on every run (measured on WSL 3.0.3).
    /// </summary>
    public static IReadOnlyList<string> ChangedFiles(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("tar: ", StringComparison.Ordinal) && l.EndsWith(": file changed as we read it", StringComparison.Ordinal))
            .Select(l => l["tar: ".Length..l.LastIndexOf(": file changed", StringComparison.Ordinal)])
            .Where(p => !MountPoint().IsMatch(p))
            .ToList();

    /// <summary>
    /// What else GNU tar's exit code 1 can mean, and is worth saying: a file that shrank while read (the rest is zeros in the backup), one
    /// that was gone before it was read, a read error. Only those: tar says other things on every run that mean nothing.
    /// </summary>
    public static IReadOnlyList<string> OtherWarnings(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("tar: ", StringComparison.Ordinal)
                        && (l.Contains("File shrank by", StringComparison.Ordinal) || l.Contains("File removed before we read it", StringComparison.Ordinal)
                            || l.Contains("Read error", StringComparison.Ordinal) || l.Contains("Cannot open", StringComparison.Ordinal)))
            .Select(l => l["tar: ".Length..].TrimStart('.'))
            .ToList();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\./(sys|proc|dev|run|mnt(/[^/]+)?)/?$")]
    private static partial System.Text.RegularExpressions.Regex MountPoint();
}
