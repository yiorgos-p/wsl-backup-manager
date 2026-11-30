using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Containers;

namespace WslBackupManager.Core;

/// <summary>Facts about this build: its version, the update address and signing key it was built with.</summary>
public static class WbmInfo
{
    public const string ProductName = "WSL Backup Manager";

    public static string Version { get; } =
        typeof(WbmInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>
    /// The update feed release.ps1 builds in (a web address or a folder), so the address lives in the build and
    /// not in the source. Null for development builds; the updateFeed setting overrides it.
    /// </summary>
    public static string? BuiltInUpdateFeed { get; } =
        typeof(WbmInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateFeed")?.Value is { Length: > 0 } feed
            ? feed
            : null;

    /// <summary>
    /// The public key update manifests must be signed with, when the build was given one (<c>-p:UpdatePublicKey=…</c>: release.ps1 passes
    /// the key it signs with). Null otherwise, and then the publisher's key is trusted (<see cref="Portable.UpdateSignature.PublisherKey"/>).
    /// </summary>
    public static string? BuiltInUpdatePublicKey { get; } =
        typeof(WbmInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdatePublicKey")?.Value is { Length: > 0 } key
            ? key
            : null;
}

public static class WbmJson
{
    /// <summary>
    /// Persisted types use generated serializers (trim/AOT safe); anything else, such as CLI
    /// <c>--json</c> output, falls back to reflection.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = Create(indented: true);

    public static JsonSerializerOptions Compact { get; } = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented) => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = indented,
        TypeInfoResolver = JsonTypeInfoResolver.Combine(WbmJsonContext.Default, new DefaultJsonTypeInfoResolver()),
        Converters =
        {
            new JsonStringEnumConverter<BackupFormat>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<BackupKind>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<RunningDistroPolicy>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<ContainerBackupKind>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<BackupMethod>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<Alerts.AlertKind>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<Offsite.OffsiteKind>(JsonNamingPolicy.CamelCase),
        },
    };
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(BackupMetadata))]
[JsonSerializable(typeof(ActivityRecord))]
[JsonSerializable(typeof(ContainerBackupMetadata))]
[JsonSerializable(typeof(ConfigExport))]
[JsonSerializable(typeof(Portable.UpdateManifest))]
[JsonSerializable(typeof(Offsite.OffsiteManifest))]
[JsonSerializable(typeof(Offsite.KeyFile))]
[JsonSerializable(typeof(Backups.BrowseEntry))]
[JsonSerializable(typeof(Backups.IndexHeader))]
internal sealed partial class WbmJsonContext : JsonSerializerContext;

public static class AppPaths
{
    public const string FolderName = "WslBackupManager";

    /// <summary>When set, settings and history live in this one folder instead (portable copies, tests). It wins over everything.</summary>
    public const string DataDirectoryVariable = "WBM_DATA_DIR";

    /// <summary>The data folder given by <c>--data-dir</c> or <see cref="DataDirectoryVariable"/>, or null.</summary>
    public static string? DataDirectoryOverride =>
        Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } dir ? Path.GetFullPath(dir) : null;

    /// <summary>Where the data folder chosen in Settings is remembered. Demo mode and tests swap it out.</summary>
    public static IDataFolderChoice Choice { get; set; } = RegistryDataFolderChoice.Instance;

    public static string DefaultRoamingDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);
    public static string DefaultLocalDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);

    /// <summary>The data folders in effect: an override, else the folder chosen in Settings, else the defaults.</summary>
    public static DataFolder Data => new(Choice, DefaultRoamingDirectory, DefaultLocalDirectory, DataDirectoryOverride);

    public static string RoamingDirectory => Data.SettingsDirectory;
    public static string LocalDirectory => Data.HistoryDirectory;

    public static string SettingsFile => Path.Combine(RoamingDirectory, DataFolder.SettingsFileName);
    public static string HistoryFile => Path.Combine(LocalDirectory, DataFolder.HistoryFileName);

    public static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
