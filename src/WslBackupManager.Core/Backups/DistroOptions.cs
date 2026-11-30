using System.Globalization;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Backups;

/// <summary>How a distro is backed up.</summary>
public enum BackupMethod
{
    /// <summary><c>wsl --export</c>: any format, VHDX included, but it stops a running distro.</summary>
    Export,

    /// <summary>tar run inside the distro, streamed out: the distro keeps running, and exclusions apply. tar or tar.gz.</summary>
    Live,
}

/// <summary>Per-distro backup settings, kept in settings.json under the distro's name.</summary>
public sealed record DistroOptions
{
    /// <summary>Null follows the defaultMethod setting.</summary>
    public BackupMethod? Method { get; init; }

    /// <summary>
    /// Paths or wildcards left out of live backups, written as inside the distro: <c>/home/*/.cache</c>,
    /// <c>/var/cache/apt/archives/*.deb</c>. <c>wsl --export</c> can't leave anything out.
    /// </summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>A shell command run inside the distro, as root, before the backup. If it fails, the backup doesn't happen.</summary>
    public string? PreCommand { get; init; }

    /// <summary>Run inside the distro, as root, after the backup, whether it worked or not (to restart a service, say).</summary>
    public string? PostCommand { get; init; }

    /// <summary>Incremental backups for this distro; null follows the general setting.</summary>
    public IncrementOptions? Increments { get; init; }

    /// <summary>How long each command may run before it's stopped.</summary>
    public int CommandTimeoutSeconds { get; init; } = 600;

    public bool IsEmpty => Method is null && Exclude.Count == 0 && string.IsNullOrWhiteSpace(PreCommand) && string.IsNullOrWhiteSpace(PostCommand)
                           && CommandTimeoutSeconds == 600 && Increments is null;

    /// <summary>Returns a user-facing error, or null when these can be saved.</summary>
    public string? Validate()
    {
        if (CommandTimeoutSeconds is < 5 or > 86_400)
            return "The command time limit must be between 5 seconds and 24 hours.";
        if (Increments?.Validate() is { } incrementError)
            return incrementError;
        foreach (var pattern in Exclude)
        {
            var path = NormalizeExclusion(pattern);
            if (!path.StartsWith('/'))
                return $"Write exclusions as paths inside the distro, starting with '/': '{pattern}' doesn't.";
            if (path.Split('/').Any(part => part is "." or ".."))
                return $"Write exclusions without '.' or '..' in them: '{pattern}'.";
            if (path.TrimStart('/').All(c => c == '*'))
                return "Leaving out everything would leave nothing to back up.";
        }
        return null;
    }

    /// <summary>"/home//me/.cache/" as "/home/me/.cache": trimmed, with no doubled or trailing slashes.</summary>
    public static string NormalizeExclusion(string pattern)
    {
        var path = pattern.Trim();
        while (path.Contains("//", StringComparison.Ordinal))
            path = path.Replace("//", "/", StringComparison.Ordinal);
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    /// <summary>The time ran out: GNU coreutils' timeout exits 124, BusyBox's 143 (killed by SIGTERM; measured on 1.37).</summary>
    public static bool TimedOut(int exitCode) => exitCode is 124 or 143;

    /// <summary>
    /// The script that runs a before/after command: with nothing on its standard input (so a command that reads it,
    /// like psql, can't swallow the rest of the script), and stopped inside the distro when its time is up, where
    /// timeout exists (killing wsl.exe on Windows wouldn't stop it).
    /// </summary>
    public static string CommandScript(string command, int timeoutSeconds)
    {
        var quoted = LiveTar.Quote(command);
        var seconds = timeoutSeconds.ToString(CultureInfo.InvariantCulture);
        return $"""
            if command -v timeout >/dev/null 2>&1; then exec timeout {seconds} sh -c {quoted} </dev/null; fi
            exec sh -c {quoted} </dev/null
            """;
    }
}

/// <summary>Places that are often big and not worth backing up, offered as exclusions when they exist in a distro.</summary>
public static class ExclusionSuggestions
{
    public static IReadOnlyList<(string Pattern, string Why)> All { get; } =
    [
        ("/home/*/.cache", "per-user caches"),
        ("/root/.cache", "root's cache"),
        ("/var/cache/apt/archives/*.deb", "downloaded Debian/Ubuntu packages"),
        ("/var/cache/dnf", "downloaded Fedora/RHEL packages"),
        ("/var/cache/pacman/pkg", "downloaded Arch packages"),
        ("/var/cache/zypp/packages", "downloaded openSUSE packages"),
        ("/tmp/*", "temporary files"),
        ("/var/tmp/*", "temporary files kept across restarts"),
        ("/home/*/.local/share/Trash", "the desktop trash"),
        ("/home/*/.npm/_cacache", "npm's download cache"),
        ("/home/*/.cache/pip", "pip's download cache"),
        ("/home/*/.gradle/caches", "Gradle's caches"),
        ("/home/*/.m2/repository", "Maven's download cache"),
        ("/var/lib/docker", "Docker's images and containers (back them up with Docker instead)"),
        ("/swapfile", "a swap file"),
    ];

    /// <summary>The suggestions that exist in <paramref name="distro"/>, with their size, biggest first. Starts the distro.</summary>
    public static async Task<IReadOnlyList<ExclusionSuggestion>> MeasureAsync(IWslClient wsl, string distro, CancellationToken cancellationToken = default)
    {
        var wasRunning = (await wsl.GetRunningAsync(cancellationToken)).Contains(distro);
        try
        {
            var result = await wsl.RunInDistroAsync(distro, MeasureScript(), TimeSpan.FromMinutes(5), cancellationToken);
            return Parse(result.StandardOutput);
        }
        finally
        {
            // Measuring started it: back the way it was.
            if (!wasRunning)
            {
                try
                {
                    await wsl.TerminateAsync(distro, CancellationToken.None);
                }
                catch (WbmException)
                {
                    // It stops on its own once idle.
                }
            }
        }
    }

    /// <summary>Reads what <see cref="MeasureScript"/> prints. Lines that aren't one of the suggestions are ignored.</summary>
    public static IReadOnlyList<ExclusionSuggestion> Parse(string output)
    {
        var why = All.ToDictionary(s => s.Pattern, s => s.Why, StringComparer.Ordinal);
        var found = new List<ExclusionSuggestion>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kb) && why.TryGetValue(parts[1], out var reason))
                found.Add(new ExclusionSuggestion(parts[1], reason, kb * 1024));
        }
        return found.OrderByDescending(f => f.Bytes).ToList();
    }

    /// <summary>
    /// The shell script that measures them inside a distro: one "kilobytes&lt;TAB&gt;pattern" line for each that exists.
    /// </summary>
    public static string MeasureScript() =>
        string.Join('\n', All.Select(s => $"for p in {s.Pattern}; do [ -e \"$p\" ] && du -sk \"$p\" 2>/dev/null; done | awk -v p='{s.Pattern}' '{{t+=$1}} END {{ if (NR) print t \"\\t\" p }}'"));
}

/// <summary>A place in a distro worth leaving out of its backups, and how big it is there.</summary>
public sealed record ExclusionSuggestion(string Pattern, string Why, long Bytes);
