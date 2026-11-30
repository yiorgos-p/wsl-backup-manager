using System.Globalization;
using System.Text.Json;

namespace WslBackupManager.Core.Containers;

/// <summary>
/// What <c>wslc create</c> needs to recreate a container, read from its <c>wslc inspect</c> output. A
/// container's filesystem export loses all of this, and an image imported from it has no command at all,
/// so the backup keeps the inspect output and restore rebuilds the container from it.
/// </summary>
public sealed record ContainerSpec
{
    public required string Image { get; init; }
    public string? Name { get; init; }
    public string? Entrypoint { get; init; }
    public IReadOnlyList<string> Command { get; init; } = [];
    public IReadOnlyList<string> Env { get; init; } = [];

    /// <summary>key=value</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>[host-ip:]host-port:container-port/protocol</summary>
    public IReadOnlyList<string> Ports { get; init; } = [];

    /// <summary>source:destination[:ro]. Only the attachment is restored; volume contents aren't part of a container backup.</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];

    public string? WorkingDir { get; init; }
    public string? User { get; init; }

    /// <summary>Paths mounted as tmpfs (empty on every start, so there's nothing else to keep).</summary>
    public IReadOnlyList<string> Tmpfs { get; init; } = [];

    public int? StopTimeoutSeconds { get; init; }
    public long? MemoryBytes { get; init; }
    public decimal? Cpus { get; init; }

    /// <summary>name=soft:hard</summary>
    public IReadOnlyList<string> Ulimits { get; init; } = [];

    /// <summary>The health check's shell command; null when the container has none of its own.</summary>
    public string? HealthCommand { get; init; }
    public TimeSpan? HealthInterval { get; init; }
    public TimeSpan? HealthTimeout { get; init; }
    public TimeSpan? HealthStartPeriod { get; init; }
    public int? HealthRetries { get; init; }

    /// <summary>The image's health check was switched off for this container.</summary>
    public bool NoHealthcheck { get; init; }

    /// <summary>"host" or "none"; the default bridge needs no option.</summary>
    public string? Network { get; init; }

    /// <summary>A user-created network the container was on. It may not exist where the backup is restored, so it isn't passed to create.</summary>
    public string? CustomNetwork { get; init; }

    /// <summary>The options wslc has had since containers first shipped; the rest are only passed when <c>wslc create --help</c> lists them.</summary>
    private static readonly HashSet<string> BaseOptions = ["--name", "--entrypoint", "--env", "--label", "--publish", "--volume", "--workdir", "--user"];

    public IReadOnlyList<string> ToCreateArguments() => BuildCreate(null).Arguments;

    /// <summary>
    /// The <c>wslc create</c> arguments. With <paramref name="supportedOptions"/> (from <c>wslc create --help</c>),
    /// settings this wslc doesn't know are left out and described in <c>Skipped</c>, rather than failing the restore.
    /// </summary>
    public (IReadOnlyList<string> Arguments, IReadOnlyList<string> Skipped) BuildCreate(IReadOnlySet<string>? supportedOptions)
    {
        List<string> args = ["create"];
        var skipped = new List<string>();

        void Add(string option, string? value, string what)
        {
            if (supportedOptions is not null && !BaseOptions.Contains(option) && !supportedOptions.Contains(option))
            {
                if (!skipped.Contains(what))
                    skipped.Add(what);
                return;
            }
            args.Add(option);
            if (value is not null)
                args.Add(value);
        }

        if (!string.IsNullOrEmpty(Name))
            Add("--name", Name, "name");
        if (!string.IsNullOrEmpty(Entrypoint))
            Add("--entrypoint", Entrypoint, "entrypoint");
        foreach (var env in Env)
            Add("--env", env, "environment");
        foreach (var label in Labels)
            Add("--label", label, "labels");
        foreach (var port in Ports)
            Add("--publish", port, "published ports");
        foreach (var volume in Volumes)
            Add("--volume", volume, "mounts");
        foreach (var path in Tmpfs)
            Add("--tmpfs", path, "tmpfs mounts (--tmpfs)");
        if (!string.IsNullOrEmpty(WorkingDir))
            Add("--workdir", WorkingDir, "working directory");
        if (!string.IsNullOrEmpty(User))
            Add("--user", User, "user");
        if (StopTimeoutSeconds is { } stop)
            Add("--stop-timeout", stop.ToString(CultureInfo.InvariantCulture), "stop timeout (--stop-timeout)");
        if (MemoryBytes is { } memory)
            Add("--memory", MemorySize(memory), "memory limit (--memory)");
        if (Cpus is { } cpus)
            Add("--cpus", cpus.ToString("0.###", CultureInfo.InvariantCulture), "CPU limit (--cpus)");
        foreach (var ulimit in Ulimits)
            Add("--ulimit", ulimit, "ulimits (--ulimit)");
        if (NoHealthcheck)
        {
            Add("--no-healthcheck", null, "disabled health check (--no-healthcheck)");
        }
        else if (HealthCommand is not null)
        {
            Add("--health-cmd", HealthCommand, "health check (--health-cmd)");
            if (HealthInterval is { } interval)
                Add("--health-interval", Duration(interval), "health check interval (--health-interval)");
            if (HealthTimeout is { } timeout)
                Add("--health-timeout", Duration(timeout), "health check timeout (--health-timeout)");
            if (HealthStartPeriod is { } start)
                Add("--health-start-period", Duration(start), "health check start period (--health-start-period)");
            if (HealthRetries is { } retries)
                Add("--health-retries", retries.ToString(CultureInfo.InvariantCulture), "health check retries (--health-retries)");
        }
        if (Network is not null)
            Add("--network", Network, $"network mode {Network} (--network)");
        args.Add(Image);
        args.AddRange(Command);
        return (args, skipped);
    }

    /// <summary>Builds a spec for running <paramref name="image"/> the way the inspected container ran.</summary>
    public static ContainerSpec FromInspect(string inspectJson, string image, string? name)
    {
        var parsed = WslcJson.TryParse(inspectJson) ?? throw new WbmException("The saved container settings couldn't be read.");
        // `inspect` prints an array with one entry per object asked for.
        var root = parsed.ValueKind == JsonValueKind.Array ? parsed.EnumerateArray().FirstOrDefault() : parsed;
        if (root.ValueKind != JsonValueKind.Object)
            throw new WbmException("The saved container settings couldn't be read.");
        var config = root.Property("Config");
        var host = root.Property("HostConfig");

        // --entrypoint takes a single executable; the rest of an exec-form entrypoint goes before the command.
        var entrypoint = config?.Property("Entrypoint").Strings() ?? [];
        var command = entrypoint.Skip(1).Concat(config?.Property("Cmd").Strings() ?? []).ToList();
        var mounts = root.Property("Mounts");
        var health = config?.Property("Healthcheck") is { ValueKind: JsonValueKind.Object } check ? check : (JsonElement?)null;
        var healthTest = (health?.Property("Test").Strings() ?? []).ToArray();
        var networkMode = host?.Text("NetworkMode") ?? "";

        return new ContainerSpec
        {
            Image = image,
            Name = name,
            Entrypoint = entrypoint.FirstOrDefault(),
            Command = command,
            Env = config?.Property("Env").Strings() ?? [],
            Labels = ReadLabels(config?.Property("Labels")),
            // A null or empty PortBindings is a JSON value, not a missing one: it mustn't hide the top-level Ports.
            Ports = ReadPorts(host?.Property("PortBindings")) is { Count: > 0 } bound ? bound : ReadPorts(root.Property("Ports")),
            Volumes = ReadMounts(mounts),
            Tmpfs = ReadTmpfs(mounts),
            WorkingDir = config?.Text("WorkingDir") is { Length: > 0 } dir && dir != "/" ? dir : null,
            User = config?.Text("User") is { Length: > 0 } user ? user : null,
            StopTimeoutSeconds = Number(config?.Property("StopTimeout")) is { } stop and >= -1 and <= int.MaxValue ? (int)stop : null,
            MemoryBytes = Number(host?.Property("Memory")) is { } memory and > 0 ? memory : null,
            Cpus = Number(host?.Property("NanoCpus")) is { } nano and > 0 ? nano / 1_000_000_000m : null,
            Ulimits = ReadUlimits(host?.Property("Ulimits")),
            NoHealthcheck = healthTest is ["NONE", ..],
            HealthCommand = healthTest switch
            {
                ["CMD-SHELL", var shell, ..] => shell,
                // --health-cmd always runs through a shell, so exec form becomes its words, each quoted for sh.
                ["CMD", .. var words] when words.Length > 0 => string.Join(' ', words.Select(ShellQuote)),
                _ => null,
            },
            HealthInterval = Nanoseconds(health?.Property("Interval")),
            HealthTimeout = Nanoseconds(health?.Property("Timeout")),
            HealthStartPeriod = Nanoseconds(health?.Property("StartPeriod")),
            HealthRetries = Number(health?.Property("Retries")) is { } retries and > 0 and <= int.MaxValue ? (int)retries : null,
            Network = networkMode is "host" or "none" ? networkMode : null,
            CustomNetwork = networkMode is "" or "default" or "bridge" or "host" or "none" || networkMode.StartsWith("container:", StringComparison.Ordinal)
                ? null
                : networkMode,
        };
    }

    private static IReadOnlyList<string> ReadLabels(JsonElement? labels) =>
        labels is { ValueKind: JsonValueKind.Object } map
            ? map.EnumerateObject()
                // WSL adds its own bookkeeping labels; they're recreated by wslc itself.
                .Where(p => !p.Name.StartsWith("com.microsoft.wsl.", StringComparison.Ordinal))
                .Select(p => $"{p.Name}={(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString())}")
                .ToList()
            : [];

    // { "80/tcp": [ { "HostIp": "", "HostPort": "8080" } ] }
    private static IReadOnlyList<string> ReadPorts(JsonElement? ports)
    {
        if (ports is not { ValueKind: JsonValueKind.Object } map)
            return [];
        var result = new List<string>();
        foreach (var port in map.EnumerateObject())
        {
            if (port.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var binding in port.Value.EnumerateArray())
            {
                var hostPort = binding.Text("HostPort");
                if (hostPort.Length == 0)
                    continue;
                var hostIp = binding.Text("HostIp");
                var prefix = hostIp is "" or "0.0.0.0" or "::" ? "" : hostIp.Contains(':') ? $"[{hostIp}]:" : hostIp + ":";
                result.Add($"{prefix}{hostPort}:{port.Name}");
            }
        }
        // Docker lists a port published on all interfaces once per address family (0.0.0.0 and ::).
        return result.Distinct().ToList();
    }

    // wslc: [ { "Type": "volume", "Name": "data", "Source": "data", "Destination": "/data", "ReadWrite": false } ]
    // Docker: the same with "RW" instead of "ReadWrite".
    private static IReadOnlyList<string> ReadMounts(JsonElement? mounts)
    {
        if (mounts is not { ValueKind: JsonValueKind.Array } list)
            return [];
        var result = new List<string>();
        foreach (var mount in list.EnumerateArray())
        {
            var type = mount.Text("Type");
            if (type.Equals("tmpfs", StringComparison.OrdinalIgnoreCase))
                continue;
            var source = type.Equals("volume", StringComparison.OrdinalIgnoreCase) && mount.Text("Name") is { Length: > 0 } volumeName
                ? volumeName
                : mount.Text("Source");
            var destination = mount.Text("Destination");
            if (source.Length == 0 || destination.Length == 0)
                continue;
            var readOnly = (mount.Property("ReadWrite") ?? mount.Property("RW")) is { ValueKind: JsonValueKind.False };
            result.Add($"{source}:{destination}{(readOnly ? ":ro" : "")}");
        }
        return result;
    }

    private static IReadOnlyList<string> ReadTmpfs(JsonElement? mounts) =>
        mounts is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray()
                .Where(m => m.Text("Type").Equals("tmpfs", StringComparison.OrdinalIgnoreCase) && m.Text("Destination").Length > 0)
                .Select(m => m.Text("Destination"))
                .ToList()
            : [];

    // [ { "Name": "nofile", "Soft": 1024, "Hard": 2048 } ]
    private static IReadOnlyList<string> ReadUlimits(JsonElement? ulimits) =>
        ulimits is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray()
                .Where(u => u.Text("Name").Length > 0 && Number(u.Property("Soft")) is not null)
                .Select(u => Number(u.Property("Hard")) is { } hard && hard != Number(u.Property("Soft"))
                    ? $"{u.Text("Name")}={Number(u.Property("Soft"))}:{hard}"
                    : $"{u.Text("Name")}={Number(u.Property("Soft"))}")
                .ToList()
            : [];

    private static long? Number(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var n) => n,
        { ValueKind: JsonValueKind.String } text when long.TryParse(text.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    /// <summary>A word for sh: as it is when it's plainly safe, otherwise in single quotes.</summary>
    internal static string ShellQuote(string word) =>
        word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,+@%".Contains(c))
            ? word
            : "'" + word.Replace("'", "'\\''") + "'";

    /// <summary>Docker stores health-check durations in nanoseconds; 0 means "the default".</summary>
    private static TimeSpan? Nanoseconds(JsonElement? value) =>
        Number(value) is { } ns and > 0 ? TimeSpan.FromTicks(ns / 100) : null;

    /// <summary>"30s", "1500ms": Go-style durations, which is what the --health-* options take.</summary>
    internal static string Duration(TimeSpan span) =>
        span.Ticks % TimeSpan.TicksPerSecond == 0
            ? $"{(long)span.TotalSeconds}s"
            : $"{Math.Max(1, (long)Math.Round(span.TotalMilliseconds))}ms";

    /// <summary>--memory takes "512M" or "1G" (whole units only); an odd byte count goes in as kilobytes.</summary>
    internal static string MemorySize(long bytes) =>
        bytes % (1L << 30) == 0 ? $"{bytes >> 30}G"
        : bytes % (1L << 20) == 0 ? $"{bytes >> 20}M"
        : $"{Math.Max(1, (bytes + 1023) / 1024)}K";
}
