namespace WslBackupManager.Core.Wsl;

/// <summary>What WSL itself says about itself.</summary>
/// <param name="StatusText">What <c>wsl --status</c> printed, as it printed it (its labels are translated).</param>
/// <param name="DefaultVersion">The version new distros get (1 or 2), read from the status; null if it can't be read.</param>
public sealed record WslHostStatus(WslVersionInfo? Version, string StatusText, int? DefaultVersion, string? DefaultDistro, IReadOnlyList<string> Running);

/// <summary>
/// WSL as a whole, as against one distro: its version and status, and the version new distros get. Updating WSL and shutting it down are
/// left to WSL itself (v0.14).
/// </summary>
public sealed class WslHostService(IWslClient wsl, IDistroRegistry registry, ActivityLog? activity = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<WslHostStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var version = await wsl.GetVersionAsync(ct);
        string text;
        try
        {
            text = await wsl.GetStatusTextAsync(ct);
        }
        catch (Exception ex) when (ex is WslCommandException or NotSupportedException)
        {
            text = "";
        }
        List<string> running;
        try
        {
            running = (await wsl.GetRunningAsync(ct)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (WslCommandException)
        {
            running = []; // the status is shown whatever state WSL is in
        }
        var defaultName = registry.GetDefaultId() is { } id ? registry.GetAll().FirstOrDefault(d => d.Id == id)?.Name : null;
        return new WslHostStatus(version, text, ReadDefaultVersion(text), defaultName, running);
    }

    /// <summary>The number on the "Default Version" line of <c>wsl --status</c>: the label is translated, so it's the last single digit 1 or 2 on a line that isn't the distro's name.</summary>
    internal static int? ReadDefaultVersion(string status)
    {
        int? found = null;
        foreach (var raw in status.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.LastIndexOfAny([':', '：']);
            if (colon > 0 && line[(colon + 1)..].Trim() is ("1" or "2") and var value)
                found = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); // the last one: the distro's name comes before it
        }
        return found;
    }

    public async Task<string> SetDefaultVersionAsync(int version, CancellationToken ct = default)
    {
        if (version is not (1 or 2))
            throw new WbmException("The version for new distros is 1 or 2.");
        return await LoggedAsync("default-version", "WSL", async () =>
        {
            await wsl.SetDefaultVersionAsync(version, ct);
            return $"New distros now get WSL {version}.";
        });
    }

    private async Task<string> LoggedAsync(string operation, string target, Func<Task<string>> work)
    {
        try
        {
            var message = await work();
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, true, message));
            return message;
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), operation, target, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }
}
