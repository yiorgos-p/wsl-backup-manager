using System.CommandLine;
using System.Globalization;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

internal static class SettingsCommand
{
    private sealed record Setting(string Key, string Help, Func<AppSettings, string> Get, Func<AppSettings, string, AppSettings> Set);

    /// <summary>A folder setting: empty means the default; a file, or a drive this PC doesn't have, is refused; a relative path is made full now.</summary>
    private static string Folder(string value, string setting)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        string full;
        try
        {
            full = Path.GetFullPath(value.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UsageException($"'{value}' isn't a usable folder name for {setting}: {ex.Message}");
        }
        if (File.Exists(full))
            throw new UsageException($"'{full}' is a file, not a folder.");
        var root = Path.GetPathRoot(full);
        if (root is { Length: > 0 } && !full.StartsWith(@"\\", StringComparison.Ordinal) && !Directory.Exists(root))
            throw new UsageException($"'{full}' is on a drive this PC doesn't have ({root}).");
        return full;
    }

    private static readonly Setting[] All =
    [
        new("backupRoot", "Folder backups go to, one subfolder per distro. Empty = default.",
            s => s.BackupRoot, (s, v) => s with { BackupRoot = Folder(v, "backupRoot") }),
        new("installRoot", "Default parent folder for restored and cloned distros. Empty = default.",
            s => s.InstallRoot, (s, v) => s with { InstallRoot = Folder(v, "installRoot") }),
        new("defaultFormat", "tar | tar.gz | tar.xz | vhd",
            s => s.DefaultFormat.WslFormatName(), (s, v) => s with { DefaultFormat = ParseFormat(v) }),
        new("defaultMethod", "export | live: how distros are backed up unless their own options ('wbm distro-options') say otherwise.",
            s => s.DefaultMethod == BackupMethod.Live ? "live" : "export", (s, v) => s with { DefaultMethod = ParseMethod(v) }),
        new("increments", "on | off: make live backups incremental. " + IncrementHelp.Incremental,
            s => s.Increments.Enabled ? "on" : "off", (s, v) => s with { Increments = s.Increments with { Enabled = ParseBool(v) } }),
        new("increments.newFull", "When a new full backup starts: backups:N (every N backups), days:N, monthly, or never. " + IncrementHelp.NewFull,
            s => s.Increments.RuleText, (s, v) => s with { Increments = ParseRule(s.Increments, v) }),
        new("excludePatterns", "Comma-separated wildcards that 'backup --all' skips, e.g. docker-desktop*.",
            s => string.Join(", ", s.ExcludePatterns),
            (s, v) => s with { ExcludePatterns = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) }),
        new("verifyBeforeRestore", "true | false: check the checksum before restoring.",
            s => s.VerifyBeforeRestore ? "true" : "false", (s, v) => s with { VerifyBeforeRestore = ParseBool(v) }),
        new("updateFeed", "Web address or folder that updates come from. Empty = the one this build was made with.",
            s => s.UpdateFeed ?? "", (s, v) => s with { UpdateFeed = v }),
        new("checkForUpdates", "true | false: look for an update when the app starts.",
            s => s.CheckForUpdates ? "true" : "false", (s, v) => s with { CheckForUpdates = ParseBool(v) }),
        new("volumeHelperImage", "Image whose throwaway container reads and fills volumes for volume backups (needs tar). Empty = the Alpine image the app pins by digest.",
            s => s.VolumeHelperImage, (s, v) => s with { VolumeHelperImage = string.IsNullOrWhiteSpace(v) ? AppSettings.DefaultVolumeHelperImage : v.Trim() }),
        new("keepConfigCopy", "true | false: keep WslBackupManager-config-<PC>.json (settings and schedules) in the backup folder.",
            s => s.KeepConfigCopy ? "true" : "false", (s, v) => s with { KeepConfigCopy = ParseBool(v) }),
        new("showContainers", "true | false: show the Containers page in the app (wbm containers works either way).",
            s => s.ShowContainers ? "true" : "false", (s, v) => s with { ShowContainers = ParseBool(v) }),
        new("advanced", "true | false: show the advanced options in the app (incremental backups, tar and tar.xz, commands before/after, and more).",
            s => s.Advanced ? "true" : "false", (s, v) => s with { Advanced = ParseBool(v) }),
        new("retention.keepLast", "Prune keeps the newest n backups of each distro.",
            s => Number(s.Retention.KeepLast), (s, v) => s with { Retention = s.Retention with { KeepLast = ParseCount(v) } }),
        new("retention.keepDaily", "...and the newest of each of the last n days.",
            s => Number(s.Retention.KeepDaily), (s, v) => s with { Retention = s.Retention with { KeepDaily = ParseCount(v) } }),
        new("retention.keepWeekly", "...and the newest of each of the last n weeks.",
            s => Number(s.Retention.KeepWeekly), (s, v) => s with { Retention = s.Retention with { KeepWeekly = ParseCount(v) } }),
        new("retention.keepMonthly", "...and the newest of each of the last n months.",
            s => Number(s.Retention.KeepMonthly), (s, v) => s with { Retention = s.Retention with { KeepMonthly = ParseCount(v) } }),
    ];

    public static Command Create()
    {
        var showJson = CliOptions.Json();
        var show = new Command("show", "Show the current settings (the default).") { showJson };
        show.Handle(ctx => Show(ctx, ctx.Get(showJson)));

        var key = new Argument<string>("key") { Description = "Setting name, as 'wbm settings show' lists it." };
        var value = new Argument<string>("value") { Description = "New value; quote it if it contains spaces." };
        var set = new Command("set", "Change a setting.\n\nSettings:\n" + string.Join("\n", All.Select(s => $"  {s.Key,-22}{s.Help}"))) { key, value };
        set.Handle(ctx => Set(ctx, ctx.Get(key), ctx.Get(value)));

        var json = CliOptions.Json();
        var command = new Command("settings", "Show or change settings (shared with the app).") { json, show, set, DataFolderCommand() };
        return command.Handle(ctx => Show(ctx, ctx.Get(json)));
    }

    private static Command DataFolderCommand()
    {
        var useDefault = new Option<bool>("--default") { Description = "Forget a folder chosen with an earlier version (its files stay where they are) and use the default folders." };
        var command = new Command("data-folder", "Show where settings and history are kept (--data-dir or WBM_DATA_DIR choose another for one run).") { useDefault };
        return command.Handle(ctx =>
        {
            var data = ctx.DataFolder;
            if (ctx.Get(useDefault))
            {
                data.ForgetChoice();
                ctx.WriteLine("The default folders are used from now on" + (data.IsOverridden ? " (not for this run: --data-dir or WBM_DATA_DIR is set)." : "."));
                return ExitCodes.Success;
            }
            ctx.WriteLine(data.Describe());
            ctx.WriteLine(data.IsOverridden ? "  set by --data-dir or WBM_DATA_DIR" : data.Chosen is not null ? "  chosen with an earlier version" : "  the default folders");
            return ExitCodes.Success;
        });
    }

    private static int Show(CliContext ctx, bool json)
    {
        var settings = ctx.LoadSettings();
        if (json)
        {
            ctx.WriteJson(settings);
            return ExitCodes.Success;
        }
        var table = new TextTable("SETTING", "VALUE");
        foreach (var setting in All)
            table.Add(setting.Key, setting.Get(settings));
        table.Write(ctx.Out);
        ctx.WriteLine();
        ctx.WriteLine($"Stored in {ctx.Services.Settings.FilePath}{(File.Exists(ctx.Services.Settings.FilePath) ? "" : " (not created yet; these are the defaults)")}");
        return ExitCodes.Success;
    }

    private static async Task<int> Set(CliContext ctx, string key, string value)
    {
        var setting = Find(key) ?? throw new UsageException(
            $"Unknown setting '{key}'. Settings: {string.Join(", ", All.Select(s => s.Key))}.");
        var current = ctx.LoadSettings();
        ctx.Services.Settings.Save(setting.Set(current, value));
        ctx.WriteLine($"{setting.Key} = {setting.Get(ctx.Services.Settings.Current)}");
        await ctx.RefreshConfigCopyAsync();
        return ExitCodes.Success;
    }

    /// <summary>Case-insensitive, and tolerant of separators and a missing "retention." prefix (keep-last, KeepLast).</summary>
    private static Setting? Find(string key)
    {
        static string Simplify(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var wanted = Simplify(key);
        return All.FirstOrDefault(s => Simplify(s.Key) == wanted || Simplify(s.Key.Replace("retention.", "")) == wanted);
    }

    private static BackupFormat ParseFormat(string value) =>
        BackupFormatExtensions.TryParse(value, out var format) ? format : throw new UsageException($"Unknown format '{value}'. Use tar, tar.gz, tar.xz or vhd.");

    private static BackupMethod ParseMethod(string value) => value.Trim().ToLowerInvariant() switch
    {
        "export" => BackupMethod.Export,
        "live" => BackupMethod.Live,
        _ => throw new UsageException($"Use export or live, not '{value}'."),
    };

    private static IncrementOptions ParseRule(IncrementOptions current, string value) =>
        IncrementOptions.ParseRule(current, value, out var error) ?? throw new UsageException(error!);

    private static bool ParseBool(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "yes" or "on" or "1" => true,
        "false" or "no" or "off" or "0" => false,
        _ => throw new UsageException($"Use true or false, not '{value}'."),
    };

    private static int ParseCount(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new UsageException($"Use a whole number of 0 or more, not '{value}'.");

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
}
