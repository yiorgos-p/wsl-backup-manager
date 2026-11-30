using System.Globalization;
using System.Text.Json;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.Core;

/// <summary>A schedule as exported: the wbm arguments its task runs, plus what the task itself holds.</summary>
public sealed record ScheduleExport
{
    public required string Name { get; init; }
    public required string Arguments { get; init; }
    public required string Frequency { get; init; }
    public required string At { get; init; }
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];
    public bool Enabled { get; init; } = true;
    public bool RunWhenLoggedOff { get; init; }
    public bool Elevated { get; init; }
}

/// <summary>Settings and schedule definitions in one file, to keep somewhere safe or take to another PC. History isn't included.</summary>
public sealed record ConfigExport
{
    public int SchemaVersion { get; init; } = 1;
    public string Tool { get; init; } = "WslBackupManager";
    public string? ToolVersion { get; init; }
    public DateTimeOffset ExportedUtc { get; init; }
    public required AppSettings Settings { get; init; }
    public IReadOnlyList<ScheduleExport> Schedules { get; init; } = [];
}

/// <summary>
/// The settings and schedules as one file: the copy kept in the backup folder (so a new PC can be set up from it), its reading and writing,
/// and putting its schedules back. Alert tokens never go into it.
/// </summary>
public static class ConfigBackup
{
    /// <summary>The copy kept in the backup folder, next to the backups it describes; one per PC, as PCs can share a backup folder.</summary>
    public static string CopyFileName => $"WslBackupManager-config-{Environment.MachineName}.json";

    public static string CopyPathFor(AppSettings settings) => Path.Combine(settings.BackupRoot, CopyFileName);

    public static ConfigExport Create(AppSettings settings, IEnumerable<ScheduledBackup> schedules, DateTimeOffset now) => new()
    {
        ToolVersion = WbmInfo.Version,
        ExportedUtc = now.ToUniversalTime(),
        Settings = settings,
        Schedules = schedules.Where(t => t.Schedule is not null).Select(t => ToExport(t.Schedule!)).ToList(),
    };

    public static ScheduleExport ToExport(BackupSchedule s) => new()
    {
        Name = s.Name,
        Arguments = ScheduleCommandLine.Join(ScheduleCommandLine.BuildArguments(s)),
        Frequency = s.Trigger.Frequency.ToString().ToLowerInvariant(),
        At = s.Trigger.At.ToString("HH:mm", CultureInfo.InvariantCulture),
        Days = s.Trigger.Days,
        Enabled = s.Enabled,
        RunWhenLoggedOff = s.RunWhenLoggedOff,
        Elevated = s.Elevated,
    };

    /// <summary>The schedule an export describes. Throws <see cref="WbmException"/> if it can't be read.</summary>
    public static BackupSchedule FromExport(ScheduleExport e)
    {
        try
        {
            var at = TimeOnly.ParseExact(e.At, "HH:mm", CultureInfo.InvariantCulture);
            var trigger = string.Equals(e.Frequency, "weekly", StringComparison.OrdinalIgnoreCase)
                ? ScheduleTrigger.Weekly(at, e.Days)
                : ScheduleTrigger.Daily(at);
            var schedule = ScheduleCommandLine.Parse(e.Arguments, e.Name, trigger, e.Enabled) with
            {
                RunWhenLoggedOff = e.RunWhenLoggedOff,
                Elevated = e.Elevated,
            };
            return schedule.Validate() is { } error ? throw new FormatException(error) : schedule;
        }
        catch (FormatException ex)
        {
            throw new WbmException($"The schedule '{e.Name}' in the file can't be used: {ex.Message}", ex);
        }
    }

    public static void Write(string file, ConfigExport export) =>
        AtomicFile.WriteAllText(file, JsonSerializer.Serialize(export, WbmJson.Options));

    public static ConfigExport Read(string file)
    {
        try
        {
            var export = JsonSerializer.Deserialize<ConfigExport>(File.ReadAllText(file), WbmJson.Options);
            if (export is null || export.Tool != "WslBackupManager" || export.Settings is null)
                throw new JsonException("it isn't a WSL Backup Manager settings file");
            if (export.SchemaVersion > 1)
                throw new JsonException($"it's from a newer version ({export.ToolVersion}); update this app first");
            return export;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new WbmException($"{Path.GetFileName(file)} can't be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Refreshes the copy in the backup folder, if the setting asks for one. Never throws: returns a problem to show,
    /// or null. A backup folder that doesn't exist yet isn't created for it.
    /// </summary>
    public static async Task<string?> RefreshCopyAsync(AppSettings settings, ScheduleService? schedules, DateTimeOffset now, CancellationToken cancellationToken = default, bool settingsWereUnreadable = false)
    {
        if (!settings.KeepConfigCopy || !Directory.Exists(settings.BackupRoot))
            return null;
        if (settingsWereUnreadable)
            return "The copy of your settings in the backup folder was left as it is: this run could not read the settings file and used defaults, which must not replace it.";
        try
        {
            var tasks = schedules is null ? [] : await schedules.ListAsync(cancellationToken);
            Write(CopyPathFor(settings), Create(WithoutAlerts(settings), tasks, now));
            return null;
        }
        catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
        {
            return $"The copy of your settings in {settings.BackupRoot} couldn't be updated: {ex.Message}";
        }
    }

    /// <summary>
    /// The settings without the alert tokens (the bundle, which seals the alert addresses itself).
    /// A bundle keeps them, sealed.
    /// </summary>
    public static AppSettings WithoutTokens(AppSettings settings) => settings with
    {
        ScheduleAlerts = new(settings.ScheduleAlerts.Select(a => KeyValuePair.Create(a.Key, a.Value.Select(t => t with { Token = null }).ToList())),
            StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>
    /// The settings as kept in the backup folder: without the alerts at all, as that folder may be shared or copied about. Not only the
    /// tokens: an ntfy topic, a webhook or a Healthchecks ping URL is a secret of its own (whoever has it can send to the alerts or
    /// silence them), as the bundle treats them.
    /// </summary>
    public static AppSettings WithoutAlerts(AppSettings settings) => settings with { ScheduleAlerts = new(StringComparer.OrdinalIgnoreCase) };

    /// <summary>
    /// Creates the schedules of an export that don't exist yet; existing ones of the same name are left alone unless
    /// <paramref name="replace"/>. They use <paramref name="dataDirectory"/> (this copy's --data-dir, or null for its
    /// usual data folder), not whatever the exporting copy used. Returns what was created, skipped and failed (with why).
    /// </summary>
    public static async Task<(IReadOnlyList<string> Created, IReadOnlyList<string> Skipped, IReadOnlyList<string> Failed)> RestoreSchedulesAsync(
        ConfigExport export, ScheduleService schedules, bool replace, string? dataDirectory, CancellationToken cancellationToken = default)
    {
        var existing = (await schedules.ListAsync(cancellationToken)).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> created = [], skipped = [], failed = [];
        foreach (var entry in export.Schedules)
        {
            if (existing.Contains(entry.Name) && !replace)
            {
                skipped.Add(entry.Name);
                continue;
            }
            try
            {
                await schedules.CreateAsync(FromExport(entry) with { DataDirectory = dataDirectory }, replace, cancellationToken);
                created.Add(entry.Name);
            }
            catch (WbmException ex)
            {
                failed.Add($"{entry.Name}: {ex.Message}");
            }
        }
        return (created, skipped, failed);
    }
}
