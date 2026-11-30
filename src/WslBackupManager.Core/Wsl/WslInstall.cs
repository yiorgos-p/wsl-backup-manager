using System.Text.RegularExpressions;

namespace WslBackupManager.Core.Wsl;

/// <summary>A distro WSL can install from its online list: the name to install it by, and how it is shown.</summary>
public sealed record OnlineDistro(string Name, string FriendlyName);

/// <summary>What <c>wsl --install</c> is asked to do. Exactly one of <see cref="Distro"/> and <see cref="FromFile"/>.</summary>
public sealed record InstallSpec
{
    /// <summary>A name from <c>wsl --list --online</c>.</summary>
    public string? Distro { get; init; }

    /// <summary>A <c>.wsl</c> package or a root file system archive on this PC (<c>--from-file</c>).</summary>
    public string? FromFile { get; init; }

    /// <summary>The new distro's name (<c>--name</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The folder its disk goes in (<c>--location</c>).</summary>
    public required string Location { get; init; }

    /// <summary>1 or 2; null leaves it to WSL's version for new distros.</summary>
    public int? Version { get; init; }

    /// <summary>The most its disk may grow to, as wsl.exe takes it (e.g. <c>40960MB</c>); null for WSL's own default.</summary>
    public string? DiskSize { get; init; }

    /// <summary>Make the disk that size now instead of letting it grow (<c>--fixed-vhd</c>).</summary>
    public bool FixedDisk { get; init; }

    /// <summary>Download it straight from the internet rather than through the Microsoft Store (<c>--web-download</c>).</summary>
    public bool WebDownload { get; init; }

    /// <summary>The arguments for wsl.exe. The distro is never opened (<c>--no-launch</c>): its first start is the person's, in a terminal.</summary>
    public IReadOnlyList<string> Arguments()
    {
        List<string> args = ["--install"];
        if (FromFile is { } file)
            args.AddRange(["--from-file", file]);
        else
            args.Add(Distro ?? throw new InvalidOperationException("A distro or a file is needed."));
        args.AddRange(["--name", Name, "--location", Location, "--no-launch"]);
        if (WebDownload && FromFile is null)
            args.Add("--web-download");
        if (Version is { } version)
            args.AddRange(["--version", version.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (DiskSize is { } size)
        {
            args.AddRange(["--vhd-size", size]);
            if (FixedDisk)
                args.Add("--fixed-vhd");
        }
        return args;
    }
}

public static partial class OnlineDistroList
{
    /// <summary>
    /// Reads <c>wsl --list --online</c>: a few lines of text, then a header row and one row per distro, each a name and, after two or more
    /// spaces, its friendly name. The text and the column titles are translated, so the rows are found by their shape: the first row of that
    /// shape is the header, unless the line just before it is a header in another script (two columns that aren't a row: v0.16.1), which
    /// would otherwise cost the first distro. Names never contain spaces (WSL refuses them), friendly names may.
    /// </summary>
    public static IReadOnlyList<OnlineDistro> Parse(string text)
    {
        var rows = new List<OnlineDistro>();
        var headerSeen = false;
        var before = "";
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            // Older versions mark the default with an asterisk.
            if (line.StartsWith('*'))
                line = line[1..].TrimStart();
            var match = Row().Match(line);
            if (!match.Success)
            {
                if (line.Length > 0)
                    before = line;
                continue;
            }
            if (!headerSeen && TwoColumns().IsMatch(before))
                headerSeen = true;
            if (!headerSeen)
            {
                headerSeen = true;
                continue;
            }
            var name = match.Groups[1].Value;
            if (rows.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                continue;
            rows.Add(new OnlineDistro(name, match.Groups[2].Value.Trim()));
        }
        return rows;
    }

    [GeneratedRegex(@"^([A-Za-z0-9._-]+)\s{2,}(\S.*)$")]
    private static partial Regex Row();

    [GeneratedRegex(@"^\S+(\s\S+)*\s{2,}\S+(\s\S+)*$")]
    private static partial Regex TwoColumns();
}
