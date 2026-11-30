using CommunityToolkit.Mvvm.ComponentModel;
using WslBackupManager.Core;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>One setting of /etc/wsl.conf in the dialog: a switch (WSL's default, on, off) or a text box (empty: not set).</summary>
public sealed partial class WslConfRowViewModel : ObservableObject
{
    public const string On = "true";
    public const string Off = "false";

    public WslConfRowViewModel(WslConfField field, string? value, Action changed)
    {
        Field = field;
        _changed = changed;
        Original = field.Kind == WslConfKind.Bool ? Tidy(value) : value;
        DefaultOption = field.WslDefault is { } d ? $"Not set (WSL's default: {d})" : "Not set";
        Options = [DefaultOption, On, Off];
        Choice = Original ?? DefaultOption;
        Text = field.Kind == WslConfKind.Text ? value ?? "" : "";
    }

    private readonly Action _changed;

    public WslConfField Field { get; }
    public string Name => Field.Id;
    public string Description => Field.Description;
    public bool IsSwitch => Field.Kind == WslConfKind.Bool;
    public bool IsText => !IsSwitch;
    public string DefaultOption { get; }
    public IReadOnlyList<string> Options { get; }
    public string Placeholder => Field.WslDefault is { } d ? $"not set (WSL's default: {d})" : "not set";

    /// <summary>The value as the file had it (switches as true/false), or null.</summary>
    public string? Original { get; }

    [ObservableProperty]
    public partial string Choice { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; }

    /// <summary>What the row now says: null for "not set".</summary>
    public string? Value => IsSwitch ? (Choice == DefaultOption ? null : Choice) : (Text.Trim().Length == 0 ? null : Text.Trim());

    public bool IsChanged => IsSwitch ? Value != Original : !string.Equals(Value, Original?.Trim(), StringComparison.Ordinal);

    partial void OnChoiceChanged(string value) => _changed();

    partial void OnTextChanged(string value) => _changed();

    private static string? Tidy(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "true" or "yes" or "on" or "1" => On,
            "false" or "no" or "off" or "0" => Off,
            _ => value.Trim(),
        };
}

/// <summary>v0.12: a distro's /etc/wsl.conf as settings to change; the rest of the file is kept, the old one backed up beside it.</summary>
public sealed partial class WslConfDialogViewModel : DialogViewModel
{
    public WslConfDialogViewModel(DistroInfo distro, WslConf conf)
    {
        Distro = distro;
        Rows = WslConf.Fields.Select(f => new WslConfRowViewModel(f, conf.Get(f), Revalidate)).ToList();
        HasFile = conf.Text.Length > 0;
        Initialized();
    }

    public DistroInfo Distro { get; }
    public IReadOnlyList<WslConfRowViewModel> Rows { get; }
    public bool HasFile { get; }
    public override string Title => $"{Distro.Name}'s wsl.conf";
    public override string PrimaryButtonText => "Save";
    public override double DialogWidth => 640;

    public string Intro => (HasFile ? "Settings from /etc/wsl.conf in " : "There's no /etc/wsl.conf in ") + Distro.Name
        + (HasFile ? ". Settings not listed here, and comments, stay as they are; the old file is kept beside it." : " yet: saving makes one.")
        + " They apply from its next start.";

    [ObservableProperty]
    public partial bool RestartNow { get; set; }

    public IReadOnlyDictionary<string, string?> Changes =>
        Rows.Where(r => r.IsChanged).ToDictionary(r => r.Name, r => r.Value, StringComparer.OrdinalIgnoreCase);

    protected override string? Validate()
    {
        foreach (var row in Rows.Where(r => r.IsChanged))
        {
            try
            {
                WslConfService.Normalize(row.Field, row.Value);
            }
            catch (WbmException ex)
            {
                return ex.Message;
            }
        }
        return Rows.Any(r => r.IsChanged) ? null : "";
    }
}
