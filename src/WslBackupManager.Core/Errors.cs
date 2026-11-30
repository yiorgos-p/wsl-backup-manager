namespace WslBackupManager.Core;

/// <summary>An error whose message is written for the user and safe to show as-is.</summary>
public class WbmException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A command in a distro ran out of its time and was stopped: what it was doing may be half done.</summary>
public sealed class CommandTimedOutException(string distro, TimeSpan timeout)
    : WbmException($"The command in {distro} didn't finish within {Format.Duration(timeout)}, so it was stopped.");

/// <summary>A wsl.exe / wslc.exe invocation returned a non-zero exit code.</summary>
public sealed class WslCommandException(string command, int exitCode, string output)
    : WbmException(BuildMessage(command, exitCode, output))
{
    public string Command { get; } = command;
    public int ExitCode { get; } = exitCode;
    public string Output { get; } = output;

    private static string BuildMessage(string command, int exitCode, string output)
    {
        var detail = string.Join(" ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return detail.Length == 0
            ? $"'{command}' failed with exit code {exitCode}."
            : $"'{command}' failed: {detail}";
    }
}

/// <summary>A distro didn't start: Diagnose (v0.13) says why, and what can be done.</summary>
public sealed class DistroWontStartException(string distroName, string wslMessage)
    : WbmException($"{distroName} didn't start: {wslMessage} Diagnose it to see why and what can be done.")
{
    public string DistroName { get; } = distroName;
    public string WslMessage { get; } = wslMessage;
}

/// <summary>The distro is running and the caller asked not to stop it.</summary>
public sealed class DistroRunningException(string distroName, string action = "Exporting")
    : WbmException($"'{distroName}' is running. {action} shuts it down, so stop it first or allow it to be stopped.")
{
    public string DistroName { get; } = distroName;
}

public sealed class InsufficientSpaceException(string path, long requiredBytes, long availableBytes)
    : WbmException($"Not enough free space for '{path}': about {Format.Bytes(requiredBytes)} needed, {Format.Bytes(availableBytes)} available.")
{
    public long RequiredBytes { get; } = requiredBytes;
    public long AvailableBytes { get; } = availableBytes;
}

/// <summary>
/// WSL still has the distro's disk attached, so it can't be copied as a disk image. WSL keeps a disk
/// attached from the distro's first use until its VM stops, about a minute after the last distro exits.
/// </summary>
public sealed class DiskInUseException(string distroName, IReadOnlyCollection<string> runningDistros, string? alternative = "or use a tar.gz backup instead")
    : WbmException(BuildMessage(distroName, runningDistros, alternative))
{
    public string DistroName { get; } = distroName;
    public IReadOnlyCollection<string> RunningDistros { get; } = runningDistros;

    private static string BuildMessage(string distro, IReadOnlyCollection<string> running, string? alternative)
    {
        var or = alternative is null ? "." : $", {alternative}.";
        return running.Count > 0
            ? $"WSL is still holding {distro}'s disk, and it can't let go while other distros run ({string.Join(", ", running)}). " +
              $"Stop them (or run 'wsl --shutdown') and try again{or}"
            : $"WSL didn't release {distro}'s disk in time. Try again in a minute{or}";
    }
}

public enum WslcPolicyBlock
{
    /// <summary>WSLC_E_CONTAINER_DISABLED: the AllowWSLContainer policy is off.</summary>
    ContainersDisabled,

    /// <summary>WSLC_E_REGISTRY_BLOCKED_BY_POLICY: the image's registry isn't in WSLContainerRegistryAllowlist.</summary>
    RegistryNotAllowed,

    /// <summary>The AllowWSL policy is off: wsl.exe refuses everything but --version. (wslc keeps working, measured on 3.0.3.)</summary>
    WslDisabled,

    /// <summary>ERROR_ACCESS_DISABLED_BY_POLICY: some WSL policy refused, without saying which.</summary>
    DisabledByPolicy,
}

/// <summary>wsl.exe or wslc refused because of a Group Policy or Intune setting rather than a problem with the request.</summary>
public sealed class WslcPolicyException(WslcPolicyBlock block, Exception? inner = null)
    : WbmException(MessageFor(block), inner)
{
    public WslcPolicyBlock Block { get; } = block;

    public static string MessageFor(WslcPolicyBlock block) => block switch
    {
        WslcPolicyBlock.ContainersDisabled =>
            "Containers are turned off on this PC by your organization's policy (WSL's AllowWSLContainer setting), so wslc can't be used. " +
            "Existing container backups can still be listed and verified. Ask your IT admin if you need containers.",
        WslcPolicyBlock.WslDisabled =>
            "WSL is turned off on this PC by your organization's policy (WSL's AllowWSL setting), so distros can't be started, backed up or restored. " +
            "Existing backups can still be listed and verified, and containers aren't affected. Ask your IT admin if you need WSL.",
        WslcPolicyBlock.DisabledByPolicy =>
            "wslc was refused by your organization's policy for WSL, so containers can't be used. " +
            "Existing container backups can still be listed and verified. Ask your IT admin if you need containers.",
        _ =>
            "Your organization only allows images from approved registries, and this image's registry isn't one of them. " +
            "Use an image from an approved registry, or ask your IT admin to add this one.",
    };

    /// <summary>
    /// The block the machine policy causes for containers, if any. Only AllowWSLContainer: with AllowWSL off,
    /// wslc 3.0.3 still lists, imports, creates and runs containers (measured).
    /// </summary>
    public static WslcPolicyBlock? For(Wsl.WslPolicyState policy) =>
        policy.ContainersDisabled ? WslcPolicyBlock.ContainersDisabled : null;
}
