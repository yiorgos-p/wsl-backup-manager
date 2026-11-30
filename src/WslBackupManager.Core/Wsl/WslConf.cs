using System.Text;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Wsl;

public enum WslConfKind { Bool, Text }

/// <summary>A setting of /etc/wsl.conf the app offers to change (others in the file are kept as they are).</summary>
public sealed record WslConfField(string Section, string Key, WslConfKind Kind, string Description, string? WslDefault = null)
{
    public string Id => $"{Section}.{Key}";
}

/// <summary>
/// A distro's /etc/wsl.conf (v0.12), changed line by line: settings set or removed, everything else (comments, settings the app doesn't
/// know, the order) left as it was.
/// </summary>
public sealed class WslConf
{
    /// <summary>The settings offered, as documented by Microsoft ("Advanced settings configuration in WSL").</summary>
    public static readonly IReadOnlyList<WslConfField> Fields =
    [
        new("boot", "systemd", WslConfKind.Bool, "Start systemd when the distro starts (WSL 2).", "false"),
        new("boot", "command", WslConfKind.Text, "A command run as root when the distro starts."),
        new("user", "default", WslConfKind.Text, "The user it starts as."),
        new("automount", "enabled", WslConfKind.Bool, "Mount Windows' drives (C: as /mnt/c...).", "true"),
        new("automount", "root", WslConfKind.Text, "Where Windows' drives are mounted.", "/mnt/"),
        new("automount", "options", WslConfKind.Text, "Mount options for Windows' drives (metadata, uid=, umask=...)."),
        new("automount", "mountFsTab", WslConfKind.Bool, "Mount what /etc/fstab lists when it starts.", "true"),
        new("network", "hostname", WslConfKind.Text, "Its host name (the PC's name by default)."),
        new("network", "generateHosts", WslConfKind.Bool, "Let WSL write /etc/hosts.", "true"),
        new("network", "generateResolvConf", WslConfKind.Bool, "Let WSL write /etc/resolv.conf.", "true"),
        new("interop", "enabled", WslConfKind.Bool, "Run Windows programs from inside it.", "true"),
        new("interop", "appendWindowsPath", WslConfKind.Bool, "Add Windows' PATH to its PATH.", "true"),
        new("time", "useWindowsTimezone", WslConfKind.Bool, "Use Windows' time zone.", "true"),
    ];

    public static WslConfField? FindField(string id) =>
        Fields.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    private readonly List<string> _lines;

    private WslConf(List<string> lines) => _lines = lines;

    public static WslConf Parse(string? text) =>
        new(string.IsNullOrEmpty(text) ? [] : text.TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList());

    public string Text => _lines.Count == 0 ? "" : string.Join("\n", _lines) + "\n";

    /// <summary>The value set in the file (the last one, as WSL reads it), or null.</summary>
    public string? Get(string section, string key) => Find(section, key).ToList() is { Count: > 0 } found ? ValueOf(_lines[found[^1]]) : null;

    public string? Get(WslConfField field) => Get(field.Section, field.Key);

    /// <summary>Sets a value (null removes it). Changes its line where it is; a new one goes at the end of its section, or a new section.</summary>
    public void Set(string section, string key, string? value)
    {
        if (value is not null && (value.Contains('\n') || value.Contains('\r')))
            throw new WbmException($"{section}.{key} must be on one line.");
        var found = Find(section, key).ToList();
        if (value is null)
        {
            foreach (var i in found.AsEnumerable().Reverse())
                _lines.RemoveAt(i);
            return;
        }
        var line = $"{key} = {Quoted(value)}";
        if (found.Count > 0)
        {
            if (found.Count == 1 && ValueOf(_lines[found[0]]) == value)
                return; // as it is, written its way
            _lines[found[^1]] = line;
            foreach (var i in found.Take(found.Count - 1).Reverse())
                _lines.RemoveAt(i);
            return;
        }
        var (start, end) = SectionRange(section);
        if (start < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0)
                _lines.Add("");
            _lines.Add($"[{section}]");
            _lines.Add(line);
            return;
        }
        // after the section's last setting, before the blank lines and comments that end it
        var at = end;
        while (at > start + 1 && (_lines[at - 1].Trim().Length == 0 || IsComment(_lines[at - 1])))
            at--;
        _lines.Insert(at, line);
    }

    public void Set(WslConfField field, string? value) => Set(field.Section, field.Key, value);

    private IEnumerable<int> Find(string section, string key)
    {
        string? current = null;
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i].Trim();
            if (SectionName(line) is { } name)
                current = name;
            else if (current is not null && string.Equals(current, section, StringComparison.OrdinalIgnoreCase) && KeyOf(line) is { } k
                && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                yield return i;
        }
    }

    /// <summary>The last section of that name: its header's line and the line after its end.</summary>
    private (int Start, int End) SectionRange(string section)
    {
        var start = -1;
        var end = _lines.Count;
        for (var i = 0; i < _lines.Count; i++)
        {
            if (SectionName(_lines[i].Trim()) is not { } name)
                continue;
            if (string.Equals(name, section, StringComparison.OrdinalIgnoreCase))
                (start, end) = (i, _lines.Count);
            else if (start >= 0 && end == _lines.Count)
                end = i;
        }
        return (start, end);
    }

    private static bool IsComment(string line) => line.TrimStart() is var t && (t.StartsWith('#') || t.StartsWith(';'));

    private static string? SectionName(string line) =>
        line.StartsWith('[') && line.IndexOf(']') is > 1 and var close ? line[1..close].Trim() : null;

    private static string? KeyOf(string line) =>
        IsComment(line) || line.IndexOf('=') is var eq && eq <= 0 ? null : line[..eq].Trim();

    /// <summary>A value as WSL reads it: a quoted one up to its closing quote (with \" and \\ inside), anything after it ignored; a bare one up to a comment.</summary>
    private static string ValueOf(string line)
    {
        var value = line[(line.IndexOf('=') + 1)..].Trim();
        if (value.StartsWith('"'))
        {
            var text = new StringBuilder();
            for (var i = 1; i < value.Length; i++)
            {
                if (value[i] == '\\' && i + 1 < value.Length && value[i + 1] is '"' or '\\')
                    text.Append(value[++i]);
                else if (value[i] == '"')
                    return text.ToString();
                else
                    text.Append(value[i]);
            }
            return value; // no closing quote: as it is
        }
        var comment = value.IndexOf('#');
        return comment >= 0 ? value[..comment].TrimEnd() : value;
    }

    /// <summary>
    /// Values with spaces, '#', ';' or quotes (a boot command, mount options) are quoted, as WSL's own examples do; a quote or backslash
    /// inside is escaped, which is how <see cref="ValueOf"/> reads it back.
    /// </summary>
    private static string Quoted(string value) =>
        value.Length > 0 && value.IndexOfAny([' ', '#', ';', '\t', '"', '\\']) < 0 ? value : $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
}

public sealed record WslConfChange(string Distro, IReadOnlyDictionary<string, string?> Values)
{
    /// <summary>Stop the distro after writing, so the next start uses the file (everything in it ends).</summary>
    public bool Restart { get; init; }
}

public sealed record WslConfResult(string Message, string? BackupPath);

/// <summary>Reads and changes a distro's /etc/wsl.conf (as root, in the distro). The old file is kept beside it.</summary>
public sealed class WslConfService(IWslClient wsl, IDistroRegistry registry, ActivityLog? activity = null, TimeProvider? time = null)
{
    public const string FilePath = "/etc/wsl.conf";
    public const string NewFilePath = "/etc/wsl.conf.wbm-new";
    /// <summary>
    /// Puts the new file in place: moved over the old (never half a file), with the old one's permissions (644 for a new one); a link
    /// (to a file kept elsewhere) is written through, so it stays a link.
    /// </summary>
    public const string InstallScript =
        "f=/etc/wsl.conf; n=/etc/wsl.conf.wbm-new; if [ -L $f ]; then cat $n > \"$(readlink -f $f)\" && rm -f $n; " +
        "else if [ -e $f ]; then chmod \"$(stat -c %a $f)\" $n; else chmod 644 $n; fi; mv -f $n $f; fi";

    public const string ReadScript = "if [ -f /etc/wsl.conf ]; then echo wbm-present; cat /etc/wsl.conf; else echo wbm-absent; fi";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The distro's file (empty when it has none). Starts the distro if it is stopped.</summary>
    public async Task<WslConf> ReadAsync(string distro, CancellationToken ct = default)
    {
        var target = Require(distro);
        var result = await wsl.RunInDistroAsync(target.Name, ReadScript, Timeout, ct);
        var output = result.StandardOutput.Replace("\r\n", "\n");
        if (result.ExitCode != 0 || !(output.StartsWith("wbm-present\n", StringComparison.Ordinal) || output.StartsWith("wbm-absent", StringComparison.Ordinal)))
            throw new WbmException($"Couldn't read {FilePath} in {target.Name}: {result.CombinedOutput.Trim()}");
        return WslConf.Parse(output.StartsWith("wbm-absent", StringComparison.Ordinal) ? "" : output["wbm-present\n".Length..]);
    }

    public async Task<WslConfResult> ChangeAsync(WslConfChange change, CancellationToken ct = default)
    {
        var target = Require(change.Distro);
        try
        {
            var conf = await ReadAsync(target.Name, ct);
            var before = conf.Text;
            foreach (var (id, value) in change.Values)
            {
                var field = WslConf.FindField(id) ?? throw new WbmException($"'{id}' isn't a wsl.conf setting the app changes. Known: {string.Join(", ", WslConf.Fields.Select(f => f.Id))}.");
                conf.Set(field, Normalize(field, value));
            }
            if (conf.Text == before)
                return new WslConfResult($"{FilePath} in {target.Name} already says that: nothing changed.", null);

            // The old file stays beside it (dated), the new one is written next to it and moved over it: never half a file.
            string? backup = null;
            if (before.Length > 0)
            {
                // Never over an earlier one (two saves in the same second): -n, and a counter.
                backup = $"{FilePath}.wbm-{_time.GetLocalNow():yyyyMMdd-HHmmss}";
                var copy = await wsl.RunInDistroAsync(target.Name,
                    $"b={LiveTar.Quote(backup)}; n=$b; i=1; while [ -e \"$n\" ]; do n=\"$b-$i\"; i=$((i+1)); done; cp -pL {FilePath} \"$n\" && echo \"$n\"", Timeout, ct);
                if (copy.ExitCode != 0)
                    throw new WbmException($"Couldn't keep the old {FilePath} in {target.Name}: {copy.CombinedOutput.Trim()}");
                backup = copy.StandardOutput.Trim() is { Length: > 0 } made ? made : backup;
            }
            var bytes = Encoding.UTF8.GetBytes(conf.Text);
            var written = await wsl.RunInDistroWithInputAsync(target.Name, $"cat > '{NewFilePath}'", () => new MemoryStream(bytes), Timeout, ct);
            if (written.ExitCode != 0)
                throw new WbmException($"Couldn't write {FilePath} in {target.Name}: {written.CombinedOutput.Trim()}");
            await RunAsync(target.Name, InstallScript, ct);

            if (change.Restart)
                await wsl.TerminateAsync(target.Name, ct);
            var message = $"Changed {FilePath} in {target.Name}" + (backup is null ? "." : $" (the old one is {backup}).")
                + (change.Restart ? " It was stopped: it uses the new settings from its next start." : " It uses them from its next start (after it stops).");
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "wsl-conf", target.Name, true, message));
            return new WslConfResult(message, backup);
        }
        catch (Exception ex)
        {
            activity?.Append(new ActivityRecord(_time.GetUtcNow(), "wsl-conf", target.Name, false, ex is OperationCanceledException ? "Cancelled." : ex.Message));
            throw;
        }
    }

    /// <summary>Checks and tidies a value: yes/no/on/off for switches, one line, a host name WSL accepts. Empty means "remove it".</summary>
    public static string? Normalize(WslConfField field, string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;
        if (field.Kind == WslConfKind.Bool)
        {
            return value.ToLowerInvariant() switch
            {
                "true" or "yes" or "on" or "1" => "true",
                "false" or "no" or "off" or "0" => "false",
                _ => throw new WbmException($"{field.Id} is true or false, not '{value}'."),
            };
        }
        if (value.Contains('\n') || value.Contains('\r'))
            throw new WbmException($"{field.Id} must be on one line.");
        if (field.Id == "network.hostname" && !System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z0-9]([A-Za-z0-9-]{0,62})$"))
            throw new WbmException("A host name is letters, digits and '-' (up to 63, not starting with '-').");
        if (field.Id == "user.default" && !System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-z_][a-z0-9_.-]*\\$?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new WbmException($"'{value}' isn't a Linux user name.");
        return value;
    }

    private DistroRegistration Require(string distro)
    {
        var target = registry.Get(distro);
        if (!target.IsReady)
            throw new WbmException($"'{target.Name}' is busy (installing, converting or uninstalling). Try again later.");
        if (ToolOwnedDistros.OwnerOf(target.Name) is { } tool)
            throw new WbmException($"{target.Name} belongs to {tool}, which sets it up itself: change it in {tool}.");
        return target;
    }

    private async Task RunAsync(string distro, string script, CancellationToken ct)
    {
        var result = await wsl.RunInDistroAsync(distro, script, Timeout, ct);
        if (result.ExitCode != 0)
            throw new WbmException($"Couldn't change {FilePath} in {distro}: {result.CombinedOutput.Trim()}");
    }
}
