using System.Text;
using System.Text.RegularExpressions;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Core.Wsl;

public enum VhdExportSyntax
{
    None,
    /// <summary>WSL 2.4+: <c>--export d f --format vhd</c>.</summary>
    FormatOption,
    /// <summary>Older WSL 2: <c>--export d f --vhd</c>.</summary>
    VhdFlag,
}

/// <summary>
/// What the installed wsl.exe supports, detected from <c>wsl --help</c>. Option names are not
/// localized, so matching on them works on non-English Windows too; version numbers are
/// avoided because Store and inbox WSL number differently.
/// </summary>
public sealed partial record WslCapabilities
{
    public required IReadOnlySet<BackupFormat> ExportFormats { get; init; }
    public VhdExportSyntax VhdExport { get; init; }
    public bool ImportVhd { get; init; }
    public bool ImportInPlace { get; init; }
    public bool ImportVersionOption { get; init; }
    public bool ManageSetDefaultUser { get; init; }

    /// <summary><c>wsl --manage &lt;distro&gt; --move &lt;folder&gt;</c>.</summary>
    public bool ManageMove { get; init; }

    /// <summary><c>wsl --manage &lt;distro&gt; --resize &lt;size&gt;</c>.</summary>
    public bool ManageResize { get; init; }

    /// <summary><c>wsl --manage &lt;distro&gt; --set-sparse &lt;true|false&gt;</c>.</summary>
    public bool ManageSetSparse { get; init; }

    /// <summary><c>wsl --manage &lt;distro&gt; --compact</c> (new in WSL 3).</summary>
    public bool ManageCompact { get; init; }

    /// <summary>
    /// <c>wsl --install &lt;distro&gt; --name --location --no-launch</c> (WSL 2.4+): a distro from the online list, installed under a name and
    /// in a folder of our choosing, without opening it.
    /// </summary>
    public bool Install { get; init; }

    /// <summary><c>wsl --install --from-file &lt;file&gt;</c>: a <c>.wsl</c> package or a root file system archive.</summary>
    public bool InstallFromFile { get; init; }

    /// <summary><c>--web-download</c>: straight from the internet rather than through the Microsoft Store.</summary>
    public bool InstallWebDownload { get; init; }

    /// <summary><c>--version</c> on install: WSL 1 or 2 for the new distro.</summary>
    public bool InstallVersion { get; init; }

    /// <summary><c>--vhd-size</c> and <c>--fixed-vhd</c> on install: the most its disk may grow to, or a disk made at that size.</summary>
    public bool InstallDiskSize { get; init; }

    /// <summary>Everything found, in words, for About pages and <c>wbm version</c>.</summary>
    public IReadOnlyList<(string Feature, bool Available)> Describe() =>
    [
        ("Export as tar", true),
        ("Export as tar.gz", Supports(BackupFormat.TarGz)),
        ("Export as tar.xz", Supports(BackupFormat.TarXz)),
        ("Export as VHDX", Supports(BackupFormat.Vhd)),
        ("Import a VHDX", ImportVhd),
        ("Register a VHDX in place (fast clone)", ImportInPlace),
        ("Choose the WSL version on import", ImportVersionOption),
        ("Set the default user (--manage)", ManageSetDefaultUser),
        ("Move a distro (--manage)", ManageMove),
        ("Resize a disk (--manage)", ManageResize),
        ("Sparse disks (--manage)", ManageSetSparse),
        ("Compact a disk (--manage)", ManageCompact),
    ];

    /// <summary>wsl.exe can export this format itself.</summary>
    public bool Supports(BackupFormat format) => ExportFormats.Contains(format);

    /// <summary>A backup in this format can be made: natively, or for tar.gz by compressing a plain export in-process.</summary>
    public bool CanCreate(BackupFormat format) => Supports(format) || format == BackupFormat.TarGz;

    public static WslCapabilities Minimal { get; } = new() { ExportFormats = new HashSet<BackupFormat> { BackupFormat.Tar } };

    public static WslCapabilities Parse(string helpText)
    {
        var export = Section(helpText, "--export");
        var import = Section(helpText, "--import");
        var manage = Section(helpText, "--manage");
        var install = Section(helpText, "--install");

        var formats = new HashSet<BackupFormat> { BackupFormat.Tar };
        var vhd = VhdExportSyntax.None;
        if (export.Contains("--format", StringComparison.Ordinal))
        {
            if (export.Contains("tar.gz", StringComparison.OrdinalIgnoreCase))
                formats.Add(BackupFormat.TarGz);
            if (export.Contains("tar.xz", StringComparison.OrdinalIgnoreCase))
                formats.Add(BackupFormat.TarXz);
            if (VhdWord().IsMatch(export))
                vhd = VhdExportSyntax.FormatOption;
        }
        else if (export.Contains("--vhd", StringComparison.Ordinal))
        {
            vhd = VhdExportSyntax.VhdFlag;
        }
        if (vhd != VhdExportSyntax.None)
            formats.Add(BackupFormat.Vhd);

        return new WslCapabilities
        {
            ExportFormats = formats,
            VhdExport = vhd,
            ImportVhd = import.Contains("--vhd", StringComparison.Ordinal),
            ImportInPlace = helpText.Contains("--import-in-place", StringComparison.Ordinal),
            ImportVersionOption = import.Contains("--version", StringComparison.Ordinal),
            ManageSetDefaultUser = manage.Contains("--set-default-user", StringComparison.Ordinal),
            ManageMove = manage.Contains("--move", StringComparison.Ordinal),
            ManageResize = manage.Contains("--resize", StringComparison.Ordinal),
            ManageSetSparse = manage.Contains("--set-sparse", StringComparison.Ordinal),
            ManageCompact = manage.Contains("--compact", StringComparison.Ordinal),
            Install = install.Contains("--name", StringComparison.Ordinal) && install.Contains("--location", StringComparison.Ordinal)
                && install.Contains("--no-launch", StringComparison.Ordinal),
            InstallFromFile = install.Contains("--from-file", StringComparison.Ordinal),
            InstallWebDownload = install.Contains("--web-download", StringComparison.Ordinal),
            InstallVersion = install.Contains("--version", StringComparison.Ordinal),
            InstallDiskSize = install.Contains("--vhd-size", StringComparison.Ordinal),
        };
    }

    /// <summary>Returns the help block for <paramref name="command"/>: its line plus every more-indented line after it.</summary>
    internal static string Section(string helpText, string command)
    {
        var lines = helpText.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (!(trimmed == command || trimmed.StartsWith(command + " ", StringComparison.Ordinal) || trimmed.StartsWith(command + ",", StringComparison.Ordinal)))
                continue;
            var indent = lines[i].Length - trimmed.Length;
            var section = new StringBuilder(lines[i]).Append('\n');
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (lines[j].Trim().Length == 0)
                    continue;
                if (lines[j].Length - lines[j].TrimStart().Length <= indent)
                    break;
                section.Append(lines[j]).Append('\n');
            }
            return section.ToString();
        }
        return "";
    }

    [GeneratedRegex(@"\bvhd\b", RegexOptions.IgnoreCase)]
    private static partial Regex VhdWord();
}
