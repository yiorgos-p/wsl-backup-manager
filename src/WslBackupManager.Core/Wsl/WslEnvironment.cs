using WslBackupManager.Core.Containers;

namespace WslBackupManager.Core.Wsl;

public enum ContainerAvailability
{
    Available,

    /// <summary>No wslc.exe: WSL is older than 3.0.</summary>
    NotInstalled,

    /// <summary>The AllowWSLContainer policy is off, or wslc refused by policy.</summary>
    DisabledByPolicy,
}

/// <summary>
/// Everything this PC's WSL can do, found by probing rather than by version number: for About pages,
/// <c>wbm version</c>, and deciding what to offer. Building one never throws.
/// </summary>
public sealed record WslEnvironment
{
    /// <summary>The oldest WSL app this is supported on. Older ones still get whatever their help text shows they can do.</summary>
    public static Version MinimumSupportedVersion { get; } = new(2, 0);

    /// <summary>null for the inbox wsl.exe of older Windows, which has no <c>--version</c>.</summary>
    public WslVersionInfo? Version { get; init; }

    public string? VersionError { get; init; }
    public WslCapabilities Capabilities { get; init; } = WslCapabilities.Minimal;
    public WslPolicyState Policy { get; init; } = WslPolicyState.None;

    public bool WslcInstalled { get; init; }
    public WslcCapabilities Wslc { get; init; } = WslcCapabilities.Unknown;
    public WslcSystemInfo? WslcInfo { get; init; }

    /// <summary>wslc itself refused by policy (found while probing), whatever the registry says.</summary>
    public WslcPolicyBlock? WslcRefused { get; init; }
    public WslcStorageInfo? WslcStorage { get; init; }

    /// <summary>This process runs as administrator (elevated).</summary>
    public bool IsElevated { get; init; }

    /// <summary>
    /// The wslc session this process works with: wslc gives each user "wslc-cli-&lt;user&gt;", and a separate
    /// "wslc-cli-admin-&lt;user&gt;" to elevated callers, each with its own containers and images.
    /// </summary>
    public string WslcSessionName => WslcSessionFor(Environment.UserName, IsElevated);

    public static string WslcSessionFor(string userName, bool elevated) => $"wslc-cli-{(elevated ? "admin-" : "")}{userName}";

    public ContainerAvailability Containers =>
        !WslcInstalled ? ContainerAvailability.NotInstalled
        : Policy.ContainersDisabled || WslcRefused is not null ? ContainerAvailability.DisabledByPolicy
        : ContainerAvailability.Available;

    /// <summary>
    /// The inbox wsl.exe of older Windows: no <c>--version</c>, and none of the features the Store app added in
    /// 0.58 (VHD export, import in place). A Store WSL whose <c>--version</c> merely failed isn't this.
    /// </summary>
    public bool IsInboxWsl => Version is null && VersionError is null
        && Capabilities.VhdExport == VhdExportSyntax.None && !Capabilities.ImportInPlace;

    /// <summary>The WSL app is known to be older than <see cref="MinimumSupportedVersion"/>, or is the inbox one.</summary>
    public bool IsOlderThanSupported => IsInboxWsl || (Version?.Version is { } version && version < MinimumSupportedVersion);

    /// <summary>"WSL 3.0.3.0", "WSL (inbox, no version)", "WSL not found".</summary>
    public string VersionText =>
        Version is { } info ? $"WSL {info.WslVersion}"
        : VersionError is not null ? "WSL not found"
        : IsInboxWsl ? "WSL (no version information; an older inbox WSL)"
        : "WSL (version unknown: 'wsl --version' didn't answer)";

    /// <summary>Said when WSL is newer than the app knows (v0.16.1); null otherwise.</summary>
    public string? NewerThanTestedNote => Version is { IsNewerThanTested: true }
        ? $"This WSL is newer than this version of the app was tested with (WSL {WslVersionInfo.TestedMajor}). Check for an update of the app, and look at what your backups report until then."
        : null;

    /// <summary>The AllowWSL policy is off: distros can't be used, though they're still listed (and containers still work).</summary>
    public string? WslProblem => Policy.WslDisabled ? WslcPolicyException.MessageFor(WslcPolicyBlock.WslDisabled) : null;

    /// <summary>Why containers can't be used, written for the user; null when they can.</summary>
    public string? ContainersProblem => Containers switch
    {
        ContainerAvailability.NotInstalled =>
            "Container backups need WSL 3.0 or later, which comes with the wslc container tool. Run 'wsl --update' to get it.",
        ContainerAvailability.DisabledByPolicy => WslcPolicyException.MessageFor(
            Policy.ContainersDisabled ? WslcPolicyBlock.ContainersDisabled : WslcRefused ?? WslcPolicyBlock.DisabledByPolicy),
        _ => null,
    };

    public static async Task<WslEnvironment> ProbeAsync(
        IWslClient wsl,
        IWslcClient wslc,
        Func<WslPolicyState>? readPolicy = null,
        Func<string?, WslcStorageInfo>? findStorage = null,
        bool includeContainers = true,
        CancellationToken cancellationToken = default)
    {
        readPolicy ??= WslPolicyState.Read;
        findStorage ??= settingsFile => global::WslBackupManager.Core.Containers.WslcStorage.Find(settingsFile);

        var version = Try(() => wsl.GetVersionAsync(cancellationToken));
        var capabilities = Try(() => wsl.GetCapabilitiesAsync(cancellationToken));
        var policy = Task.Run(readPolicy, cancellationToken);
        // wslc is only asked when wanted: its info call wakes its session service.
        var probeWslc = includeContainers && wslc.IsInstalled;
        var wslcCapabilities = probeWslc ? Try(() => wslc.GetCapabilitiesAsync(cancellationToken)) : Task.FromResult<(WslcCapabilities? Value, string? Error)>(default);
        var info = probeWslc ? ProbeInfoAsync(wslc, cancellationToken) : Task.FromResult<(WslcSystemInfo?, WslcPolicyBlock?)>(default);

        var (versionInfo, versionError) = await version;
        var (systemInfo, refused) = await info;
        WslcStorageInfo? storage = null;
        if (probeWslc)
        {
            try
            {
                storage = await Task.Run(() => findStorage(systemInfo?.SettingsFile), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A storage figure isn't worth failing the whole report over.
            }
        }

        return new WslEnvironment
        {
            Version = versionInfo,
            VersionError = versionError,
            Capabilities = (await capabilities).Value ?? WslCapabilities.Minimal,
            Policy = await policy,
            IsElevated = IsProcessElevated(),
            WslcInstalled = wslc.IsInstalled,
            Wslc = (await wslcCapabilities).Value ?? WslcCapabilities.Unknown,
            WslcInfo = systemInfo,
            WslcRefused = refused,
            WslcStorage = storage,
        };
    }

    private static async Task<(WslcSystemInfo?, WslcPolicyBlock?)> ProbeInfoAsync(IWslcClient wslc, CancellationToken cancellationToken)
    {
        try
        {
            return (await wslc.GetSystemInfoAsync(cancellationToken), null);
        }
        catch (WslcPolicyException ex)
        {
            return (null, ex.Block);
        }
        catch (Exception ex) when (ex is WbmException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (null, null);
        }
    }

    public static bool IsProcessElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// The signed-in account is an administrator, elevated or not. A normal window of an administrator runs with a
    /// filtered token, where the Administrators group is present but marked "deny only".
    /// </summary>
    public static bool IsAdministratorAccount()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        const string administrators = "S-1-5-32-544";
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)
            || identity.Claims.Any(c => c.Type == System.Security.Claims.ClaimTypes.DenyOnlySid && c.Value == administrators);
    }

    private static async Task<(T? Value, string? Error)> Try<T>(Func<Task<T>> probe)
    {
        try
        {
            return (await probe(), null);
        }
        catch (Exception ex) when (ex is WbmException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (default, ex.Message);
        }
    }
}
