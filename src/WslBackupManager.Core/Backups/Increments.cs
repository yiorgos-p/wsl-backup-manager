using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WslBackupManager.Core.Backups;

/// <summary>When the user wants a new full backup to start a new chain.</summary>
public enum NewFullRule
{
    /// <summary>When the chain has this many backups (the full one counts).</summary>
    EveryBackups,

    /// <summary>When the chain's full backup is this many calendar days old.</summary>
    EveryDays,

    /// <summary>At the first backup in a new month.</summary>
    Monthly,

    /// <summary>Never by itself; only when asked, or when the chain can't be continued.</summary>
    Never,
}

/// <summary>Whether live backups are incremental, and when a new full backup starts. In the settings for all distros, and per distro.</summary>
public sealed record IncrementOptions
{
    public const int DefaultEveryBackups = 7;
    public const int DefaultEveryDays = 14;

    public bool Enabled { get; init; }
    public NewFullRule NewFull { get; init; } = NewFullRule.EveryBackups;
    public int EveryBackups { get; init; } = DefaultEveryBackups;
    public int EveryDays { get; init; } = DefaultEveryDays;

    /// <summary>Returns a user-facing error, or null when these can be saved.</summary>
    public string? Validate()
    {
        if (EveryBackups is < 2 or > 1000)
            return "A new full backup every N backups needs N between 2 and 1000.";
        if (EveryDays is < 1 or > 3650)
            return "A new full backup every N days needs N between 1 and 3650.";
        return null;
    }

    public IncrementOptions Normalized() => this with
    {
        EveryBackups = Math.Clamp(EveryBackups, 2, 1000),
        EveryDays = Math.Clamp(EveryDays, 1, 3650),
        NewFull = Enum.IsDefined(NewFull) ? NewFull : NewFullRule.EveryBackups,
    };

    /// <summary>"incremental, a new full backup every 7 backups", or "off".</summary>
    public string Describe() => !Enabled ? "off" : "incremental, " + NewFull switch
    {
        NewFullRule.EveryBackups => $"a new full backup every {EveryBackups} backups",
        NewFullRule.EveryDays => $"a new full backup every {EveryDays} days",
        NewFullRule.Monthly => "a new full backup each month",
        _ => "a new full backup only when you ask for one",
    };

    /// <summary>The rule as the command line writes it: <c>backups:7</c>, <c>days:14</c>, <c>monthly</c>, <c>never</c>.</summary>
    public string RuleText => NewFull switch
    {
        NewFullRule.EveryBackups => $"backups:{EveryBackups}",
        NewFullRule.EveryDays => $"days:{EveryDays}",
        NewFullRule.Monthly => "monthly",
        _ => "never",
    };

    /// <summary>Reads <see cref="RuleText"/>; null with an error when it isn't one.</summary>
    public static IncrementOptions? ParseRule(IncrementOptions basis, string text, out string? error)
    {
        error = null;
        var t = text.Trim().ToLowerInvariant();
        IncrementOptions? result = null;
        if (t == "monthly")
            result = basis with { NewFull = NewFullRule.Monthly };
        else if (t == "never")
            result = basis with { NewFull = NewFullRule.Never };
        else if (t.Split(':', 2) is [var kind, var number] && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            if (kind is "backups" or "count")
                result = basis with { NewFull = NewFullRule.EveryBackups, EveryBackups = n };
            else if (kind is "days")
                result = basis with { NewFull = NewFullRule.EveryDays, EveryDays = n };
        }
        if (result is null || result.Validate() is { } invalid)
        {
            error = result?.Validate() ?? $"'{text}' isn't a rule. Write backups:N, days:N, monthly or never.";
            return null;
        }
        return result;
    }
}

public enum IncrementMode
{
    /// <summary>A live backup as before: no snapshot file, not part of a chain.</summary>
    Plain,

    /// <summary>A full backup that begins a new chain.</summary>
    StartChain,

    /// <summary>An increment: what changed since the newest backup of the chain.</summary>
    Increment,
}

/// <param name="Reason">Why a full backup was made although increments are on (null for the very first one); or why increments aren't possible (Plain).</param>
/// <param name="ChainId">The id of the chain this backup belongs to (new for <see cref="IncrementMode.StartChain"/>).</param>
/// <param name="Parent">The backup an increment follows.</param>
/// <param name="SnarPath">The snapshot file on this PC an increment continues from.</param>
public sealed record IncrementPlan(IncrementMode Mode, string? Reason, string? ChainId, BackupEntry? Parent, string? SnarPath);

/// <summary>
/// Decides whether the next live backup is a full one or an increment on the newest chain, by the distro's increment settings and what the
/// chain's snapshot file still matches.
/// </summary>
public static class IncrementPlanner
{
    /// <summary>
    /// Decides whether a live backup of a distro is an increment or the full backup that starts a chain.
    /// </summary>
    /// <param name="inFolder">The distro's backups in the folder this one will be written to.</param>
    /// <param name="snarSha">The checksum of the snapshot file at a path, or null when it isn't there.</param>
    public static IncrementPlan Decide(IncrementOptions options, bool forceFull, TarFlavor flavor, IReadOnlyList<BackupEntry> inFolder,
        Guid distroId, string exclusionsHash, DateTimeOffset now, TimeZoneInfo zone, Func<string, string?> snarSha)
    {
        if (!options.Enabled)
            return new IncrementPlan(IncrementMode.Plain, null, null, null, null);
        if (flavor != TarFlavor.Gnu)
            return new IncrementPlan(IncrementMode.Plain,
                "Incremental backups need GNU tar inside the distro" + (flavor == TarFlavor.Bsd ? " (this one has bsdtar)" : ""), null, null, null);

        IncrementPlan Start(string? reason) => new(IncrementMode.StartChain, reason, BackupChains.NewId(), null, null);

        var chains = BackupChains.Group(inFolder.Where(e => e.Chain is not null && e.Kind != BackupKind.Safety)).Where(c => c.IsChain).ToList();
        if (chains.Count == 0)
            return Start(forceFull ? "you asked for a new full backup" : null);
        var chain = chains.OrderByDescending(c => c.Tip.CreatedUtc).First();
        var tip = chain.Tip;
        var info = tip.Chain!;

        if (forceFull)
            return Start("you asked for a new full backup");
        if (chain.Problem is { } problem)
            return Start($"the last chain is broken ({problem})");
        if (chain.FailedCheck)
            return Start("a backup in the last chain failed its check");
        if (chain.Full?.Chain?.DistroId is { } made && made != distroId)
            return Start("the distro was restored, replaced or imported again since the last backup");
        if (!string.Equals(chain.Full?.Chain?.ExclusionsHash, exclusionsHash, StringComparison.Ordinal))
            return Start("the distro's exclusions changed");
        var snar = BackupCatalog.SnarPathFor(tip.FilePath, info.Id);
        if (snarSha(snar) is not { } sha || info.SnarSha256 is not { Length: > 0 } recorded || !string.Equals(sha, recorded, StringComparison.OrdinalIgnoreCase))
            return Start("the snapshot file the next increment is made from is missing or has changed");

        var fullTime = TimeZoneInfo.ConvertTime(chain.CreatedUtc, zone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        switch (options.NewFull)
        {
            case NewFullRule.EveryBackups when chain.Members.Count >= options.EveryBackups:
                return Start($"the chain has {chain.Members.Count} backups (a new full backup starts every {options.EveryBackups})");
            case NewFullRule.EveryDays when (local.Date - fullTime.Date).Days >= options.EveryDays:
                return Start($"the chain's full backup is {(local.Date - fullTime.Date).Days} days old (a new one starts every {options.EveryDays} days)");
            case NewFullRule.Monthly when (local.Year, local.Month) != (fullTime.Year, fullTime.Month):
                return Start("a new month began");
        }
        return new IncrementPlan(IncrementMode.Increment, null, info.Id, tip, snar);
    }

    /// <summary>A short fingerprint of the exclusions a backup used; changed exclusions start a new chain.</summary>
    public static string ExclusionsHash(IEnumerable<string> exclude)
    {
        var text = string.Join('\n', exclude.Select(DistroOptions.NormalizeExclusion).Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }
}
