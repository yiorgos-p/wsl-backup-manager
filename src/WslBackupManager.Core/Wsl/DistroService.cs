using System.Text.RegularExpressions;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Wsl;

public sealed record DistroInfo(DistroRegistration Registration, bool IsRunning, bool IsDefault, long? DiskBytes)
{
    public string Name => Registration.Name;
    public int Version => Registration.Version;

    public string StateText => Registration.State switch
    {
        DistroRegistration.StateInstalled => IsRunning ? "Running" : "Stopped",
        // WSL's own numbers (v0.14.1; they were one off): an import cut short leaves 3, measured on WSL 3.0.3 (docs/compat/trust.md).
        3 => "Installing",
        4 => "Uninstalling",
        5 => "Converting",
        _ => "Unknown",
    };
}

/// <summary>
/// The distros on this PC as the app lists them: from the registry, with whether each is running and the default, and which ones a batch
/// (backup all, a schedule) takes.
/// </summary>
public sealed class DistroService(IWslClient wsl, IDistroRegistry registry)
{
    public async Task<IReadOnlyList<DistroInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var registrations = registry.GetAll();
        // The list is shown whatever state WSL is in (v0.16.2): what acts on a distro asks WSL itself, and stops on its error.
        IReadOnlySet<string> running;
        try
        {
            running = await wsl.GetRunningAsync(cancellationToken);
        }
        catch (WslCommandException)
        {
            running = new HashSet<string>();
        }
        var defaultId = registry.GetDefaultId();
        return registrations
            .Select(r => new DistroInfo(r, running.Contains(r.Name), r.Id == defaultId,
                r.VhdPath is { } vhd ? FileOps.TryGetLength(vhd) : null))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public DistroRegistration? Find(string name) => registry.Find(name);

    /// <summary>
    /// The guard against a WSL that changed where it keeps its distros (v0.16.1): the app reads them from the registry, and WSL is asked
    /// too. Distros WSL lists and the app doesn't see mean the app would back up nothing, or not all, and say all is well. Null when they
    /// agree, or when WSL can't be asked.
    /// </summary>
    public async Task<string?> UnseenByTheAppAsync(CancellationToken cancellationToken = default)
    {
        var unseen = await UnseenAsync();
        // Asked twice (v0.16.2): a distro removed between the two looks (a restore test's, another app's) is in one and not the other.
        if (unseen is { Count: > 0 })
        {
            var again = await UnseenAsync();
            unseen = again is null ? null : unseen.Intersect(again, StringComparer.OrdinalIgnoreCase).ToList();
        }
        if (unseen is null)
            return null;

        async Task<List<string>?> UnseenAsync()
        {
            if (await wsl.ListNamesAsync(cancellationToken) is not { } listed)
                return null;
            var known = registry.GetAll().Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return listed.Where(name => !known.Contains(name)).ToList();
        }
        return unseen.Count == 0 ? null
            : $"WSL lists {(unseen.Count == 1 ? "a distro" : "distros")} the app doesn't see ({string.Join(", ", unseen)}). " +
              "This version of WSL may keep its list where this version of the app doesn't look: update the app.";
    }

    /// <summary>Distros a "back up everything" run should include (skips tool-managed VMs like docker-desktop).</summary>
    public static IEnumerable<DistroInfo> SelectForBatch(IEnumerable<DistroInfo> distros, IEnumerable<string> excludePatterns)
    {
        var patterns = excludePatterns.ToList();
        return distros.Where(d => d.Registration.IsReady && !Wildcard.MatchesAny(d.Name, patterns));
    }
}

/// <summary>Distros that other apps make and manage for themselves; changing or deleting them here would break those apps.</summary>
public static class ToolOwnedDistros
{
    private static readonly (string Pattern, string Tool)[] Known =
    [
        ("docker-desktop*", "Docker Desktop"),
        ("podman-*", "Podman"), // podman-machine-default, or podman-<name> for a named machine
        ("rancher-desktop*", "Rancher Desktop"),
    ];

    /// <summary>The app that manages this distro, or null for an ordinary one.</summary>
    public static string? OwnerOf(string name) =>
        Known.FirstOrDefault(k => Wildcard.IsMatch(name, k.Pattern)).Tool;
}

public static partial class DistroNames
{
    /// <summary>Returns a user-facing error, or null when <paramref name="name"/> is a valid new distro name.</summary>
    public static string? Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Enter a name.";
        // Windows drops trailing dots from folder names, so "Copy." would install into "Copy".
        if (name.EndsWith('.') || !ValidName().IsMatch(name))
            return "Use 1-64 letters, digits, '.', '_' or '-' (no spaces, not ending in '.').";
        if (name.StartsWith('-'))
            return "A name can't start with '-' (wsl.exe would read it as an option).";
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex ValidName();
}
