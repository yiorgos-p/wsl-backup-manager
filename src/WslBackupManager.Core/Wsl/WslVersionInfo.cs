using System.Text.RegularExpressions;

namespace WslBackupManager.Core.Wsl;

/// <summary>
/// What <c>wsl --version</c> reports: "WSL version: 3.0.3.0", "Kernel version: 6.18.54.1-1", ... The labels are
/// translated on non-English Windows, so values are found by position, with English labels only as a hint.
/// Only the Store WSL app has <c>--version</c>; the inbox wsl.exe of older Windows prints its usage instead.
/// </summary>
public sealed partial record WslVersionInfo
{
    /// <summary>The WSL app's version, e.g. "3.0.3.0".</summary>
    public required string WslVersion { get; init; }

    public string? KernelVersion { get; init; }
    public string? WindowsVersion { get; init; }

    /// <summary>Every "label: value" line, in the order and language wsl.exe printed them.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Lines { get; init; } = [];

    /// <summary>The WSL version as a number, or null if it isn't one (never seen, but it mustn't crash anything).</summary>
    public Version? Version => System.Version.TryParse(WslVersion, out var version) ? version : null;

    /// <summary>The first number of the WSL version (2 or 3 today), or 0 when it can't be read.</summary>
    public int Major => Version?.Major ?? 0;

    /// <summary>The newest WSL (its first number) this version of the app was tested with.</summary>
    public const int TestedMajor = 3;

    /// <summary>A WSL the app has never been run on: what it reads from WSL may have changed.</summary>
    public bool IsNewerThanTested => Major > TestedMajor;

    /// <summary>True for WSL <paramref name="major"/>.<paramref name="minor"/>.<paramref name="build"/> or later.</summary>
    public bool IsAtLeast(int major, int minor = 0, int build = 0) =>
        Version is { } version && version >= new Version(major, minor, build);

    /// <summary>Reads <c>wsl --version</c> output; null when it doesn't contain a WSL version (inbox WSL, garbage).</summary>
    public static WslVersionInfo? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var lines = new List<KeyValuePair<string, string>>();
        foreach (var raw in output.Replace("\0", "").Replace("\r", "").Split('\n'))
        {
            // "Kernel version: 6.18.54.1-1"; French puts a space before the colon, some languages use a full-width one.
            var match = LabelValue().Match(raw.Trim());
            if (match.Success)
                lines.Add(new(match.Groups["label"].Value.Trim(), match.Groups["value"].Value.Trim()));
        }
        // The first line is always the WSL version, and its label says "WSL" in all 22 languages WSL 3.0.3 ships;
        // anything else means this isn't --version output at all.
        if (lines.Count == 0 || !lines[0].Key.Contains("WSL", StringComparison.Ordinal)
            || VersionNumber().Match(lines[0].Value) is not { Success: true } wsl)
            return null;

        return new WslVersionInfo
        {
            WslVersion = wsl.Value,
            KernelVersion = Find(lines, "kernel", position: 1),
            WindowsVersion = Find(lines, "windows", position: lines.Count - 1),
            Lines = lines,
        };
    }

    /// <summary>The line whose label mentions <paramref name="english"/>, else the one at <paramref name="position"/> (the order never changed).</summary>
    private static string? Find(List<KeyValuePair<string, string>> lines, string english, int position)
    {
        foreach (var line in lines.Skip(1))
        {
            if (line.Key.Contains(english, StringComparison.OrdinalIgnoreCase))
                return line.Value;
        }
        return position > 0 && position < lines.Count && VersionNumber().IsMatch(lines[position].Value) ? lines[position].Value : null;
    }

    [GeneratedRegex(@"^(?<label>[^:：]{1,60}?)\s*[:：]\s*(?<value>\S.*)$")]
    private static partial Regex LabelValue();

    [GeneratedRegex(@"\d+\.\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionNumber();
}
