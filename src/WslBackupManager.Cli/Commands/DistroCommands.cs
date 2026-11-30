using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Cli.Commands;

internal static class DistroCommands
{
    public static Command List()
    {
        var json = CliOptions.Json();
        var command = new Command("list", "List installed WSL distros: state, WSL version, default, disk size and last backup.") { json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var distros = await ctx.Services.Distros.ListAsync(ctx.Cancellation);
            // AllowWSL = 0 still lists the distros (they come from the registry), but none of them can be used.
            if (ctx.Demo is null && WslPolicyState.Read().WslDisabled)
                ctx.Warn(WslcPolicyException.MessageFor(WslcPolicyBlock.WslDisabled));
            var latest = ctx.Services.Catalog.Scan()
                .GroupBy(e => e.DistroName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            if (ctx.Get(json))
            {
                ctx.WriteJson(distros.Select(d => new DistroJson(
                    d.Name, d.StateText, d.Version, d.IsDefault, d.DiskBytes, d.Registration.BasePath, d.Registration.IsStoreInstalled,
                    latest.TryGetValue(d.Name, out var last) ? new LastBackupJson(last.FilePath, last.CreatedUtc, last.Format, last.SizeBytes) : null,
                    d.Registration.OsDescription, d.Registration.SetupPending)));
                return ExitCodes.Success;
            }

            if (distros.Count == 0)
            {
                ctx.WriteLine("No WSL distros are installed.");
                return ExitCodes.Success;
            }
            var table = new TextTable("NAME", "STATE", "OS", "WSL", "DEFAULT", "DISK", "LAST BACKUP").AlignRight(5);
            foreach (var d in distros)
            {
                table.Add(d.Name, d.StateText + (d.Registration.SetupPending ? " (setup not finished)" : ""), d.Registration.OsDescription ?? "-",
                    d.Version.ToString(), d.IsDefault ? "yes" : "",
                    d.DiskBytes is { } bytes ? Format.Bytes(bytes) : "-",
                    latest.TryGetValue(d.Name, out var last)
                        ? $"{Text.LocalTime(last.CreatedUtc)} ({CliOptions.FormatName(last.Format)}, {Format.Bytes(last.SizeBytes)})"
                        : "never");
            }
            table.Write(ctx.Out);
            return ExitCodes.Success;
        });
    }

    private sealed record DistroJson(
        string Name, string State, int Version, bool IsDefault, long? DiskBytes, string BasePath, bool StoreInstalled, LastBackupJson? LastBackup,
        string? Os, bool SetupPending);

    private sealed record LastBackupJson(string File, DateTimeOffset CreatedUtc, BackupFormat? Format, long SizeBytes);
}

internal static class Text
{
    public static string LocalTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public static string Plural(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";

    public static string Truncate(string? text, int max) =>
        text is null ? "" : text.Length <= max ? text : text[..(max - 3)] + "...";

    /// <summary>Notes and messages on one line, so tables stay tables.</summary>
    public static string OneLine(string? text) =>
        string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
