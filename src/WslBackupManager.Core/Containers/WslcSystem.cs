using System.Text.Json;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Containers;

/// <summary>
/// What the installed wslc supports, read from its own help rather than assumed from its version: option and
/// command names aren't translated, so this works on any Windows language.
/// </summary>
public sealed partial record WslcCapabilities
{
    /// <summary>"3.0.3.0", from <c>wslc --version</c>.</summary>
    public string? Version { get; init; }

    /// <summary>Options <c>wslc create</c> accepts; null when its help couldn't be read (then everything is passed, as before).</summary>
    public IReadOnlySet<string>? CreateOptions { get; init; }

    /// <summary>Subcommands of <c>wslc container</c>, e.g. "export", "cp".</summary>
    public IReadOnlySet<string> ContainerCommands { get; init; } = new HashSet<string>();

    /// <summary><c>wslc container cp</c>: copy files out of a container (a candidate for volume data, later).</summary>
    public bool CanCopyFiles => ContainerCommands.Contains("cp");

    public static WslcCapabilities Unknown { get; } = new();

    public static WslcCapabilities Parse(string? versionOutput, string? createHelp, string? containerHelp) => new()
    {
        Version = versionOutput is null ? null : VersionNumber().Match(versionOutput) is { Success: true } version ? version.Value : null,
        CreateOptions = createHelp is not null && Options(createHelp) is { Count: > 0 } options ? options : null,
        ContainerCommands = containerHelp is null ? new HashSet<string>() : Commands(containerHelp),
    };

    /// <summary>Every long option named in a help text, e.g. "--env".</summary>
    internal static IReadOnlySet<string> Options(string help) =>
        LongOption().Matches(help).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>"  cp       Copy files between..." lines: a lowercase word, two or more spaces, then its description.</summary>
    internal static IReadOnlySet<string> Commands(string help) =>
        help.Replace("\r", "").Split('\n')
            .Select(line => CommandLine().Match(line))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\d+\.\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"(?<![\w-])--[a-z][a-z0-9-]*")]
    private static partial Regex LongOption();

    [GeneratedRegex(@"^ {2,4}([a-z][a-z-]*) {2,}\S")]
    private static partial Regex CommandLine();
}

/// <summary>What <c>wslc info --format json</c> reports.</summary>
public sealed record WslcSystemInfo(string? SettingsFile, string? SessionManagerVersion, IReadOnlyList<string> Sessions)
{
    public static WslcSystemInfo? Parse(string json)
    {
        if (WslcJson.TryParse(json.Trim()) is not { ValueKind: JsonValueKind.Object } root)
            return null;
        var client = root.Property("Client");
        var server = root.Property("Server");
        var sessions = server?.Property("Sessions") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(s => s.Text("Name")).Where(n => n.Length > 0).ToList()
            : [];
        return new WslcSystemInfo(
            client?.Text("SettingsFile") is { Length: > 0 } file ? file : null,
            server?.Text("SessionManagerVersion") is { Length: > 0 } version ? version : null,
            sessions);
    }
}

/// <summary>One wslc session's disk: images, containers and volumes all live in it.</summary>
public sealed record WslcSessionDisk(string Session, string VhdPath, long Bytes);

/// <summary>Where wslc keeps its data and how much space that takes.</summary>
public sealed record WslcStorageInfo(string SettingsFile, string StorageRoot, bool IsCustomLocation, IReadOnlyList<WslcSessionDisk> Disks)
{
    public long TotalBytes => Disks.Sum(d => d.Bytes);

    /// <summary>The folder sessions are created in: &lt;storagePath&gt;\wslc\sessions.</summary>
    public string SessionsFolder => WslcStorage.SessionsFolder(StorageRoot);
}

/// <summary>
/// wslc's storage, from its settings file (%LOCALAPPDATA%\wslc\settings.yaml unless <c>wslc info</c> says
/// otherwise). Each session's VHD is &lt;session.storagePath&gt;\wslc\sessions\&lt;session&gt;\storage.vhdx, with
/// storagePath defaulting to %LOCALAPPDATA%. Changing storagePath leaves the old sessions where they were, so
/// both places are counted.
/// </summary>
public static partial class WslcStorage
{
    public static string DefaultRoot =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DefaultSettingsFile => Path.Combine(DefaultRoot, "wslc", "settings.yaml");

    public static string SessionsFolder(string root) => Path.Combine(root, "wslc", "sessions");

    public static WslcStorageInfo Find(string? settingsFile = null, string? defaultRoot = null)
    {
        settingsFile ??= DefaultSettingsFile;
        defaultRoot ??= DefaultRoot;
        string? configured = null;
        try
        {
            if (File.Exists(settingsFile))
                configured = ReadStoragePath(File.ReadAllText(settingsFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable settings: wslc itself would fall back to its defaults too.
        }
        var root = configured ?? defaultRoot;
        var disks = new List<WslcSessionDisk>();
        // "C:\Users\x\AppData\Local\" or "C:/Users/x/AppData/Local" is the default folder too: count it once.
        foreach (var folder in new[] { root, defaultRoot }.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
            disks.AddRange(FindDisks(SessionsFolder(folder)));
        return new WslcStorageInfo(settingsFile, root, configured is not null, disks);
    }

    private static string Normalize(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            return full.Length > Path.GetPathRoot(full)!.Length ? Path.TrimEndingDirectorySeparator(full) : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return folder;
        }
    }

    private static IEnumerable<WslcSessionDisk> FindDisks(string sessionsFolder)
    {
        if (!Directory.Exists(sessionsFolder))
            yield break;
        IEnumerable<string> sessions;
        try
        {
            sessions = Directory.EnumerateDirectories(sessionsFolder).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var session in sessions)
        {
            var vhd = Path.Combine(session, "storage.vhdx");
            if (FileOps.TryGetLength(vhd) is { } bytes)
                yield return new WslcSessionDisk(Path.GetFileName(session), vhd, bytes);
        }
    }

    /// <summary>
    /// session.storagePath from wslc's settings.yaml, or null for the default. Only this one key is needed,
    /// so this reads the simple block form wslc writes rather than pulling in a YAML library:
    /// <code>
    /// session:
    ///   storagePath: D:\wslc
    /// </code>
    /// </summary>
    public static string? ReadStoragePath(string yaml)
    {
        var inSession = false;
        foreach (var raw in yaml.Replace("\r", "").Split('\n'))
        {
            var line = StripComment(raw);
            if (line.Trim().Length == 0)
                continue;
            var indented = char.IsWhiteSpace(line[0]);
            if (!indented)
            {
                inSession = TopLevelSession().IsMatch(line);
                continue;
            }
            if (inSession && StoragePathLine().Match(line) is { Success: true } match)
            {
                var value = Unquote(match.Groups[1].Value.Trim());
                if (value.Length == 0 || value.Equals("default", StringComparison.OrdinalIgnoreCase))
                    return null;
                return Environment.ExpandEnvironmentVariables(value);
            }
        }
        return null;
    }

    /// <summary>Drops a "# comment" (outside quotes): a '#' at the start or after whitespace.</summary>
    private static string StripComment(string line)
    {
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote is not null)
            {
                if (c == quote)
                    quote = null;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                return line[..i].TrimEnd();
            }
        }
        return line.TrimEnd();
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\\", "\\").Replace("\\\"", "\"");
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");
        return value;
    }

    [GeneratedRegex(@"^session\s*:\s*$")]
    private static partial Regex TopLevelSession();

    [GeneratedRegex(@"^\s+storagePath\s*:\s*(.*)$")]
    private static partial Regex StoragePathLine();
}
