namespace WslBackupManager.Core.Wsl;

/// <summary>When a release stops getting security updates; <see cref="Extended"/> is paid or long-term support after that (Ubuntu Pro, Debian LTS).</summary>
public sealed record SupportEnd(string Product, string Release, DateOnly Ends, DateOnly? Extended);

/// <summary>
/// When distro releases go out of support: a list shipped with each release of the app (no lookup online), from endoflife.date's data as of
/// <see cref="AsOf"/>. A release that isn't in it (rolling releases such as Arch, Kali and Tumbleweed; anything newer than the list) is
/// never reported.
/// </summary>
public static class SupportCalendar
{
    public static readonly DateOnly AsOf = new(2026, 11, 8);
    public const string Source = "endoflife.date";

    /// <summary>The os-release ID (or WSL's Flavor) each product goes by.</summary>
    private static readonly Dictionary<string, string> Products = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ubuntu"] = "Ubuntu", ["debian"] = "Debian", ["fedora"] = "Fedora", ["almalinux"] = "AlmaLinux", ["rocky"] = "Rocky Linux",
        ["opensuse-leap"] = "openSUSE Leap", ["alpine"] = "Alpine Linux", ["ol"] = "Oracle Linux", ["oraclelinux"] = "Oracle Linux",
        ["sles"] = "SUSE Linux Enterprise Server", ["amzn"] = "Amazon Linux", ["centos"] = "CentOS Stream",
    };

    private static readonly SupportEnd[] Releases =
    [
        U("ubuntu", "26.10", "2027-07-01"), U("ubuntu", "26.04", "2031-05-29", "2036-04-23"), U("ubuntu", "25.10", "2026-07-01"),
        U("ubuntu", "25.04", "2026-01-17"), U("ubuntu", "24.10", "2025-07-10"), U("ubuntu", "24.04", "2029-05-31", "2034-04-25"),
        U("ubuntu", "23.10", "2024-07-12"), U("ubuntu", "23.04", "2024-01-20"), U("ubuntu", "22.10", "2023-07-20"),
        U("ubuntu", "22.04", "2027-06-01", "2032-04-21"), U("ubuntu", "21.10", "2022-07-14"), U("ubuntu", "21.04", "2022-01-20"),
        U("ubuntu", "20.04", "2025-05-31", "2030-04-23"), U("ubuntu", "18.04", "2023-05-31", "2028-04-26"),
        U("debian", "13", "2030-06-30", "2035-06-30"), U("debian", "12", "2028-06-30", "2033-06-30"), U("debian", "11", "2026-08-31", "2031-06-30"),
        U("debian", "10", "2024-06-30", "2029-06-30"), U("debian", "9", "2022-07-01", "2027-06-30"),
        U("fedora", "45", "2027-12-08"), U("fedora", "44", "2027-06-02"), U("fedora", "43", "2026-12-01"), U("fedora", "42", "2026-05-27"),
        U("fedora", "41", "2025-12-15"), U("fedora", "40", "2025-05-13"), U("fedora", "39", "2024-11-26"), U("fedora", "38", "2024-05-21"),
        U("fedora", "37", "2023-12-05"), U("fedora", "36", "2023-05-16"), U("fedora", "35", "2022-12-13"), U("fedora", "34", "2022-06-07"),
        U("almalinux", "10", "2035-05-31"), U("almalinux", "9", "2032-05-31"), U("almalinux", "8", "2029-05-31"),
        U("rocky", "10", "2035-05-31"), U("rocky", "9", "2032-05-31"), U("rocky", "8", "2029-05-31"),
        U("opensuse-leap", "16.0", "2027-10-31"), U("opensuse-leap", "15.6", "2026-04-30"), U("opensuse-leap", "15.5", "2024-12-31"),
        U("opensuse-leap", "15.4", "2023-12-07"), U("opensuse-leap", "15.3", "2022-12-31"), U("opensuse-leap", "15.2", "2022-01-04"),
        U("alpine", "3.24", "2028-06-01"), U("alpine", "3.23", "2027-11-01"), U("alpine", "3.22", "2027-05-01"), U("alpine", "3.21", "2026-11-01"),
        U("alpine", "3.20", "2026-04-01"), U("alpine", "3.19", "2025-11-01"), U("alpine", "3.18", "2025-05-09"), U("alpine", "3.17", "2024-11-22"),
        U("alpine", "3.16", "2024-05-23"), U("alpine", "3.15", "2023-11-01"), U("alpine", "3.14", "2023-05-01"), U("alpine", "3.13", "2022-11-01"),
        U("alpine", "3.12", "2022-05-01"),
        U("ol", "10", "2035-06-30", "2038-06-30"), U("ol", "9", "2032-06-30", "2035-06-30"), U("ol", "8", "2029-07-31", "2032-07-31"),
        U("ol", "7", "2024-12-31", "2029-07-31"),
        U("sles", "16.0", "2027-11-30", "2030-11-30"), U("sles", "15.7", "2031-07-31", "2034-07-31"), U("sles", "15.6", "2025-12-31", "2028-12-31"),
        U("sles", "15.5", "2024-12-31", "2027-12-31"), U("sles", "15.4", "2023-12-31", "2026-12-31"), U("sles", "15.3", "2022-12-31", "2025-12-31"),
        U("sles", "12.5", "2024-10-31", "2027-10-31"),
        U("amzn", "2023", "2029-06-30"), U("amzn", "2", "2026-06-30"),
        U("centos", "10", "2030-05-31"), U("centos", "9", "2027-05-31"), U("centos", "8", "2024-05-31"),
    ];

    private static SupportEnd U(string product, string release, string ends, string? extended = null) =>
        new(product, release, DateOnly.Parse(ends, System.Globalization.CultureInfo.InvariantCulture),
            extended is null ? null : DateOnly.Parse(extended, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The release for an os-release ID and VERSION_ID (or WSL's Flavor and OsVersion), or null when it isn't in the list. Minor versions
    /// are matched to their major release where the list goes by major (AlmaLinux 9.6 is 9); Alpine and the others listed by minor go by
    /// the first two parts (Alpine 3.24.4 is 3.24).
    /// </summary>
    public static SupportEnd? Find(string? id, string? versionId)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(versionId))
            return null;
        var product = Normalize(id.Trim());
        if (product is null)
            return null;
        var version = versionId.Trim().Trim('"');
        var parts = version.Split('.');
        string[] tries = [version, parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version, parts[0]];
        foreach (var candidate in tries)
        {
            if (Releases.FirstOrDefault(r => r.Product == product && r.Release == candidate) is { } found)
                return found;
        }
        return null;
    }

    public static string ProductName(string product) => Products.GetValueOrDefault(product, product);

    private static string? Normalize(string id) => id.ToLowerInvariant() switch
    {
        "ubuntu" => "ubuntu",
        "debian" => "debian",
        "fedora" => "fedora",
        "almalinux" => "almalinux",
        "rocky" or "rockylinux" => "rocky",
        "opensuse-leap" or "opensuse" => "opensuse-leap",
        "alpine" => "alpine",
        "ol" or "oraclelinux" => "ol",
        "sles" or "sle" => "sles",
        "amzn" or "amazonlinux" => "amzn",
        "centos" => "centos",
        _ => null,
    };
}
