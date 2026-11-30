using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Infrastructure;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.Core.Wsl;

public sealed record RenameRequest
{
    public required string Distro { get; init; }
    public required string NewName { get; init; }

    /// <summary>Stop it if it runs (everything in it ends): it is only renamed while stopped.</summary>
    public bool StopIfRunning { get; init; }
}

/// <param name="Followed">What came along under the new name, in words ("its 12 backups", "the schedule nightly").</param>
public sealed record RenameResult(string Message, IReadOnlyList<string> Followed, string? Warning);

/// <summary>
/// Renames a distro (v0.12). WSL has no command for it, so its registration's name is changed while it is stopped (checked on WSL 3.0.3:
/// it starts by the new name, its files as they were, the old name gone). What WSL made for it starts it by its id and keeps working; the
/// names shown are brought along: its Start-menu shortcut, its Windows Terminal profile (and the profile Terminal makes from the name, which
/// would otherwise appear twice), the Start-menu folder of its Linux apps. So do the app's own: its backups (folder and notes), its options,
/// "leave out of back up all", the schedules that name it.
/// </summary>
public sealed class RenameService(IWslClient wsl, IDistroRegistry registry, SettingsStore settings, ActivityLog? activity = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The Start menu's Programs folder (WSLg's per-distro folders). Null (tests, demo) leaves the real one alone.</summary>
    public string? StartMenuProgramsFolder { get; set; }

    /// <summary>
    /// Whether the shortcut and Terminal profile files named in the registry are changed. False in tests and demo mode, whose registrations
    /// name no real files; the real system sets it.
    /// </summary>
    public bool TouchWindowsFiles { get; set; }

    /// <summary>Why the distro can't be renamed at all (whatever the name), or null.</summary>
    public string? CanRename(string distro)
    {
        var target = registry.Find(distro);
        if (target is null)
            return $"There's no WSL distro named '{distro}'.";
        if (!target.IsReady)
            return $"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.";
        if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool)
            return $"{target.Name} belongs to {tool}, which finds it by that name: renamed, {tool} would stop working (and make a new one).";
        if (target.IsStoreInstalled)
            return $"{target.Name} came from the Store, whose app starts it by this name: renamed, that app would install it again. Install it with 'wsl --install' (or import a backup of it) to have one you can rename.";
        return null;
    }

    /// <summary>Why the distro can't be renamed to that name, or null.</summary>
    public string? Check(string distro, string newName)
    {
        if (CanRename(distro) is { } cant)
            return cant;
        var target = registry.Get(distro);
        if (DistroNames.Validate(newName?.Trim()) is { } problem)
            return problem;
        var name = newName!.Trim();
        if (string.Equals(name, target.Name, StringComparison.Ordinal))
            return $"It is already called {name}.";
        if (registry.Find(name) is { } other && other.Id != target.Id)
            return $"There's already a distro named {other.Name}.";
        if (ToolOwnedDistros.OwnerOf(name) is { } claimed)
            return $"That name is {claimed}'s: it would take this distro for its own.";
        return null;
    }

    /// <summary>
    /// A backup of it being written (by a scheduled run, say: another process): its file would be moved from under it, and its note
    /// written with the old name after the others got the new one.
    /// </summary>
    private string? BackupInProgress(string oldName)
    {
        var folder = Path.Combine(settings.Current.BackupRoot, FileOps.SanitizeFileName(oldName));
        if (!Directory.Exists(folder))
            return null;
        var now = _time.GetUtcNow().UtcDateTime;
        var busy = Directory.EnumerateFiles(folder, "*" + BackupCatalog.PartialSuffix + "*").Where(BackupCatalog.IsWorkFile)
            .FirstOrDefault(f => now - File.GetLastWriteTimeUtc(f) < TimeSpan.FromHours(6));
        return busy is null ? null : $"A backup of {oldName} is being written ({Path.GetFileName(busy)}). Rename it once that is done.";
    }

    public async Task<RenameResult> RenameAsync(RenameRequest request, ScheduleService? schedules = null, CancellationToken ct = default)
    {
        var target = registry.Get(request.Distro);
        var oldName = target.Name;
        var newName = request.NewName.Trim();
        try
        {
            if (Check(request.Distro, newName) is { } problem)
                throw new WbmException(problem);
            if (BackupInProgress(oldName) is { } busy)
                throw new WbmException(busy);
            // Stopped, as the person agreed: WSL holds a running distro by its name.
            if ((await wsl.GetRunningAsync(ct)).Contains(oldName))
            {
                if (!request.StopIfRunning)
                    throw new DistroRunningException(oldName, "Renaming it");
                await wsl.TerminateAsync(oldName, ct);
            }

            registry.Rename(target.Id, newName);
            // WSL has to know it by the new name before anything follows it (v0.16.1): with a WSL that keeps names elsewhere, its backups,
            // settings and schedules would move to a name WSL doesn't have.
            if (await ListedByWslAsync() is { } listed && !listed.Contains(newName, StringComparer.OrdinalIgnoreCase))
            {
                registry.Rename(target.Id, oldName);
                throw new WbmException($"WSL doesn't list {newName} after the rename, so it was undone: {oldName} keeps its name. " +
                                       "This version of WSL may not take a rename this way: update the app.");
            }
            var followed = new List<string>();
            var warnings = new List<string>();

            // Past this point the distro has its new name: what follows can only add a warning, never undo it, and isn't cancelled
            // (half its backups under each name would be worse than waiting a moment).
            void Step(string what, Func<string?> step)
            {
                try
                {
                    if (step() is { } done)
                        followed.Add(done);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                {
                    warnings.Add($"{what} couldn't be brought along: {ex.Message}");
                }
            }

            Step("Its Start-menu shortcut", () => RenameShortcut(target, newName));
            Step("Its Windows Terminal profile", () => RenameTerminalProfile(target, oldName, newName));
            Step("The Start-menu folder of its Linux apps", () => RenameProgramsFolder(oldName, newName));
            Step("Its backups", () => FollowBackups(target, oldName, newName, warnings));
            Step("Its settings", () => FollowSettings(oldName, newName));
            if (schedules is not null)
            {
                try
                {
                    if (await FollowSchedulesAsync(schedules, oldName, newName, CancellationToken.None) is { } done)
                        followed.Add(done);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                {
                    warnings.Add($"The schedules that name it couldn't be changed: {ex.Message}. Change them on the Schedules page.");
                }
            }

            var message = $"Renamed {oldName} to {newName}." + (followed.Count > 0 ? $" Along with it: {string.Join(", ", followed)}." : "");
            if (settings.Current.Offsite.Enabled && followed.Any(f => f.Contains("backup", StringComparison.Ordinal)))
                message += $" Its off-site copies move to {newName} at the destination on the next off-site run (they aren't sent again).";
            var warning = warnings.Count == 0 ? null : string.Join(" ", warnings);
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "rename", newName, true, message + (warning is null ? "" : " " + warning)));
            return new RenameResult(message, followed, warning);
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "rename", oldName, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    /// <summary>What WSL lists, given half a minute to say: a WSL that doesn't answer mustn't hold a rename halfway (v0.16.2).</summary>
    private async Task<IReadOnlyList<string>?> ListedByWslAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            return await wsl.ListNamesAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    // ---- what WSL made for it ----

    private string? RenameShortcut(DistroRegistration target, string newName)
    {
        if (!TouchWindowsFiles || target.ShortcutPath is not { } path || !File.Exists(path))
            return null;
        var renamed = Path.Combine(Path.GetDirectoryName(path)!, FileOps.SanitizeFileName(newName) + Path.GetExtension(path));
        if (File.Exists(renamed) && !string.Equals(renamed, path, StringComparison.OrdinalIgnoreCase))
            throw new WbmException($"{Path.GetFileName(renamed)} is there already");
        MoveCaseAware(path, renamed, isFile: true);
        try
        {
            registry.SetShortcutPath(target.Id, renamed);
        }
        catch
        {
            // The registry still names the old file, which unregistering removes: it goes back there.
            MoveCaseAware(renamed, path, isFile: true);
            throw;
        }
        return "its Start-menu shortcut";
    }

    /// <summary>
    /// WSL's fragment names the profile and hides the one Terminal would make from the name itself (by that one's id, a version-5 UUID of the
    /// name): both follow the new name, or Terminal would list the distro twice.
    /// </summary>
    private string? RenameTerminalProfile(DistroRegistration target, string oldName, string newName)
    {
        if (!TouchWindowsFiles || target.TerminalProfilePath is not { } path || !File.Exists(path))
            return null;
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        var changed = RenameInTerminalFragment(json, target.Id, oldName, newName);
        if (!changed)
            return null;
        AtomicFile.WriteAllText(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return "its Windows Terminal profile";
    }

    internal static bool RenameInTerminalFragment(JsonNode fragment, Guid id, string oldName, string newName)
    {
        var changed = false;
        var oldGenerated = TerminalProfileId(oldName);
        foreach (var profile in fragment["profiles"]?.AsArray() ?? [])
        {
            if (profile is null)
                continue;
            if (profile["commandline"]?.GetValue<string>() is { } command && command.Contains(id.ToString("B"), StringComparison.OrdinalIgnoreCase)
                && profile["name"]?.GetValue<string>() is { } shown && string.Equals(shown, oldName, StringComparison.Ordinal))
            {
                profile["name"] = newName;
                changed = true;
            }
            if (profile["updates"]?.GetValue<string>() is { } updates && string.Equals(updates, oldGenerated, StringComparison.OrdinalIgnoreCase))
            {
                profile["updates"] = TerminalProfileId(newName);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>The id Windows Terminal gives the profile it makes for a WSL distro: a version-5 UUID of the name in its namespace.</summary>
    public static string TerminalProfileId(string distroName)
    {
        var ns = Guid.Parse("2bde4a90-d05f-401c-9492-e40884ead1d8").ToByteArray(bigEndian: true);
        var hash = SHA1.HashData([.. ns, .. Encoding.Unicode.GetBytes(distroName)])[..16];
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash, bigEndian: true).ToString("B");
    }

    private string? RenameProgramsFolder(string oldName, string newName)
    {
        if (StartMenuProgramsFolder is null)
            return null;
        var from = Path.Combine(StartMenuProgramsFolder, oldName);
        var to = Path.Combine(StartMenuProgramsFolder, newName);
        if (!Directory.Exists(from) || (Directory.Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase)))
            return null;
        MoveCaseAware(from, to, isFile: false);
        return "the Start-menu folder of its Linux apps";
    }

    // ---- the app's own ----

    /// <summary>
    /// Its backups: the folder named after it, and the note of each (whose distro it is). Every backup under its name follows, as the
    /// Backups page lists them: those made before a Replace too (WSL gives the replaced distro a new id), and those of an earlier distro of
    /// that name, which were its history as far as anyone could tell.
    /// </summary>
    private string? FollowBackups(DistroRegistration target, string oldName, string newName, List<string> warnings)
    {
        var root = settings.Current.BackupRoot;
        if (!Directory.Exists(root))
            return null;
        var catalog = new BackupCatalog(root);
        bool Ours(BackupEntry e) => string.Equals(e.DistroName, oldName, StringComparison.OrdinalIgnoreCase);
        var all = catalog.Scan();
        var ours = all.Where(Ours).ToList();

        // The folder goes too, when the new name's isn't there: chains carry on in it (their files refer to each other by name only).
        var oldFolder = Path.Combine(root, FileOps.SanitizeFileName(oldName));
        var newFolder = Path.Combine(root, FileOps.SanitizeFileName(newName));
        var moved = false;
        if (Directory.Exists(oldFolder) && (!Directory.Exists(newFolder) || string.Equals(oldFolder, newFolder, StringComparison.OrdinalIgnoreCase))
            && all.Where(e => string.Equals(Path.GetDirectoryName(e.FilePath), oldFolder, StringComparison.OrdinalIgnoreCase)).All(ours.Contains))
        {
            MoveCaseAware(oldFolder, newFolder, isFile: false);
            moved = true;
            ours = new BackupCatalog(root).Scan().Where(Ours).ToList();
        }
        // Each note on its own: one that can't be read (another tool's, hand-edited) doesn't stop the rest.
        var failed = new List<string>();
        foreach (var entry in ours)
        {
            try
            {
                BackupCatalog.UpdateMetadata(entry, m => m with { DistroName = newName, DistroId = target.Id });
            }
            catch (Exception ex) when (ex is WbmException or IOException or UnauthorizedAccessException)
            {
                failed.Add(entry.FileName);
            }
        }
        if (failed.Count > 0)
            warnings.Add($"The notes of {Format.Plural(failed.Count, "backup")} couldn't be changed, so they are still listed under {oldName}: {string.Join(", ", failed)}.");
        ours = ours.Where(e => !failed.Contains(e.FileName)).ToList();
        return ours.Count == 0 ? null : $"its {Format.Plural(ours.Count, "backup")}{(moved ? $" (now in {Path.GetFileName(newFolder)})" : "")}";
    }

    private string? FollowSettings(string oldName, string newName)
    {
        var changed = false;
        settings.Update(s =>
        {
            var distros = new Dictionary<string, Backups.DistroOptions>(s.Distros, StringComparer.OrdinalIgnoreCase);
            if (distros.Remove(oldName, out var options))
            {
                distros[newName] = options;
                changed = true;
            }
            var exclude = s.ExcludePatterns.Select(p => string.Equals(p, oldName, StringComparison.OrdinalIgnoreCase) ? newName : p).ToList();
            changed |= !exclude.SequenceEqual(s.ExcludePatterns);
            return s with { Distros = distros, ExcludePatterns = exclude };
        });
        return changed ? "its options" : null;
    }

    private static async Task<string?> FollowSchedulesAsync(ScheduleService schedules, string oldName, string newName, CancellationToken ct)
    {
        var changed = new List<string>();
        foreach (var task in await schedules.ListAsync(ct))
        {
            if (task.Schedule is not { Target: ScheduleTarget.Distros or ScheduleTarget.RestoreTest } schedule || !schedule.Sources.Contains(oldName, StringComparer.OrdinalIgnoreCase))
                continue;
            var sources = schedule.Sources.Select(s => string.Equals(s, oldName, StringComparison.OrdinalIgnoreCase) ? newName : s).ToList();
            await schedules.RewriteAsync(task, schedule with { Sources = sources }, ct);
            changed.Add(task.Name);
        }
        return changed.Count == 0 ? null : changed.Count == 1 ? $"the schedule {changed[0]}" : $"the schedules {string.Join(", ", changed)}";
    }

    /// <summary>A move that also works when only the case changes (Windows would call it the same path).</summary>
    private static void MoveCaseAware(string from, string to, bool isFile)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
            return;
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            var step = from + ".wbm-renaming";
            if (isFile) File.Move(from, step); else Directory.Move(from, step);
            from = step;
        }
        if (isFile) File.Move(from, to); else Directory.Move(from, to);
    }
}
