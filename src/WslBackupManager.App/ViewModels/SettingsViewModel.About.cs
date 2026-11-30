using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Infrastructure;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.App.ViewModels;

/// <summary>One detected WSL feature, for the "This PC" list.</summary>
public sealed record FeatureRow(string Name, bool Available)
{
    public string Glyph => Available ? "" : "";
}

/// <summary>The "This PC" section: what WSL and wslc can do here, found by probing them.</summary>
public sealed partial class SettingsViewModel
{
    private bool _systemChecked;

    [ObservableProperty]
    public partial string WslVersionText { get; private set; } = "Checking WSL…";

    /// <summary>"Kernel 6.18.54.1-1 · Windows 10.0.26300.9711".</summary>
    [ObservableProperty]
    public partial string? WslDetailText { get; private set; }

    /// <summary>Set when this WSL is older than the app supports (or is the inbox one).</summary>
    [ObservableProperty]
    public partial string? SupportWarning { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<FeatureRow> Features { get; private set; } = [];

    [ObservableProperty]
    public partial string ContainersText { get; private set; } = "";

    [ObservableProperty]
    public partial string? ContainerStorageText { get; private set; }

    [ObservableProperty]
    public partial string? ContainerPolicyText { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckSystemCommand))]
    public partial bool IsCheckingSystem { get; private set; }

    [RelayCommand(CanExecute = nameof(CanCheckSystem))]
    private async Task CheckSystemAsync()
    {
        IsCheckingSystem = true;
        try
        {
            var services = _session.Services;
            var environment = _session.Environment;
            var probed = await Task.Run(() => WslEnvironment.ProbeAsync(services.Wsl, services.Wslc, environment.ReadPolicy, environment.FindWslcStorage));
            _session.WslEnvironment = probed;
            ShowSystem(probed);
            _systemChecked = true;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Checking WSL");
            WslVersionText = "Couldn't check WSL";
            WslDetailText = ex.Message;
        }
        finally
        {
            IsCheckingSystem = false;
        }
    }

    private bool CanCheckSystem() => !IsCheckingSystem;

    /// <summary>"This PC" is read-only information: changes to it aren't edits to save.</summary>
    private static bool IsSystemProperty(string? name) => name is nameof(WslVersionText) or nameof(WslDetailText) or nameof(SupportWarning)
        or nameof(Features) or nameof(ContainersText) or nameof(ContainerStorageText) or nameof(ContainerPolicyText) or nameof(IsCheckingSystem);

    private void ShowSystem(WslEnvironment probed)
    {
        WslVersionText = probed.VersionText;
        WslDetailText = probed.VersionError ?? (probed.Version is { } info
            ? string.Join(" · ", new[] { info.KernelVersion is { } k ? $"Kernel {k}" : null, info.WindowsVersion is { } w ? $"Windows {w}" : null }.OfType<string>())
            : null);
        SupportWarning = probed.IsOlderThanSupported
            ? $"This WSL is older than {WslEnvironment.MinimumSupportedVersion}, so some features are missing. Update it with 'wsl --update'."
            : null;
        Features = probed.VersionError is null ? probed.Capabilities.Describe().Select(f => new FeatureRow(f.Feature, f.Available)).ToList() : [];

        ContainersText = probed.ContainersProblem
            ?? (probed.Wslc.Version is { } version ? $"Available (wslc {version}), session {probed.WslcSessionName}" : $"Available, session {probed.WslcSessionName}")
            + (probed.ContainersProblem is null && probed.IsElevated
                ? ". This window runs as administrator, so it sees wslc's administrator session, not the one a normal window or a scheduled backup uses."
                : "");
        ContainerStorageText = probed.WslcStorage is { } storage
            ? $"{Humanize.Bytes(storage.TotalBytes)} in {storage.SessionsFolder}{(storage.IsCustomLocation ? " (custom location)" : "")}"
            : null;
        ContainerPolicyText = probed.Policy.RegistryAllowlist is { } allowlist
            ? $"Your organization only allows images from: {string.Join(", ", allowlist)}"
            : null;
    }
}
