using Microsoft.Win32;

namespace WslBackupManager.Core.Wsl;

/// <summary>
/// The Group Policy / Intune settings WSL reads from HKLM\SOFTWARE\Policies\WSL that matter here. The names
/// come from WSL's own binaries (wslservice.exe, wslcsession.exe 3.0.3); a value that's absent means "allowed".
/// </summary>
public sealed record WslPolicyState
{
    public const string KeyPath = @"SOFTWARE\Policies\WSL";

    /// <summary>AllowWSL = 0: WSL itself is turned off.</summary>
    public bool WslDisabled { get; init; }

    /// <summary>AllowWSLContainer = 0: wslc refuses every command with WSLC_E_CONTAINER_DISABLED.</summary>
    public bool ContainersDisabled { get; init; }

    /// <summary>WSLContainerRegistryAllowlist: the only registries images may be pulled from; null when there's no such restriction.</summary>
    public IReadOnlyList<string>? RegistryAllowlist { get; init; }

    public static WslPolicyState None { get; } = new();

    /// <summary>Reads the machine policy; anything unreadable counts as "not set", as WSL treats it.</summary>
    public static WslPolicyState Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            if (key is null)
                return None;
            using var allowlistKey = key.OpenSubKey(AllowlistName);
            return FromValues(key.GetValue, allowlistKey is null ? null : allowlistKey.GetValueNames().Select(n => allowlistKey.GetValue(n)).ToList());
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return None;
        }
    }

    private const string AllowlistName = "WSLContainerRegistryAllowlist";

    /// <summary>
    /// <paramref name="value"/> reads a value of the policy key; <paramref name="allowlistKeyValues"/> are the values
    /// of a WSLContainerRegistryAllowlist subkey, if there is one (Group Policy list settings are stored that way).
    /// </summary>
    public static WslPolicyState FromValues(Func<string, object?> value, IReadOnlyList<object?>? allowlistKeyValues = null)
    {
        var allowlist = Strings(value(AllowlistName)) ?? (allowlistKeyValues is null ? null : allowlistKeyValues.SelectMany(v => Strings(v) ?? []).ToList());
        return new WslPolicyState
        {
            WslDisabled = IsOff(value("AllowWSL")),
            ContainersDisabled = IsOff(value("AllowWSLContainer")),
            RegistryAllowlist = allowlist is { Count: > 0 } ? allowlist : null,
        };
    }

    private static bool IsOff(object? value) => value switch
    {
        int dword => dword == 0,
        long qword => qword == 0,
        string text => text.Trim() == "0",
        _ => false,
    };

    /// <summary>A REG_SZ (comma or semicolon separated) or REG_MULTI_SZ list of registries.</summary>
    private static List<string>? Strings(object? value) => value switch
    {
        string[] many => many.Select(s => s.Trim()).Where(s => s.Length > 0).ToList(),
        string one => one.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        _ => null,
    };
}
