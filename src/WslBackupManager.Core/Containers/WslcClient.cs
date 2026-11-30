using System.Text.Json;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Containers;

public sealed record ContainerInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Image { get; init; } = "";
    public string State { get; init; } = "";
    public string Status { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string Size { get; init; } = "";

    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
}

public sealed record ImageInfo
{
    public required string Id { get; init; }
    public string Repository { get; init; } = "";
    public string Tag { get; init; } = "";
    public string Size { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public int Containers { get; init; }

    /// <summary>repository:tag, or the image id for an untagged image.</summary>
    // An image with a repository but no tag (one pulled by digest, as the volume helper is) is named by its id: its repository alone ("alpine")
    // is what people write for "alpine:latest", and would find this one instead.
    public string Reference => IsNone(Repository) || IsNone(Tag) ? Id : $"{Repository}:{Tag}";

    /// <summary>The repository, when the image has one ("alpine" for an untagged alpine image).</summary>
    public string? RepositoryName => IsNone(Repository) ? null : Repository;

    private static bool IsNone(string value) => value.Length == 0 || value == "<none>";
}

public sealed record VolumeInfo
{
    public required string Name { get; init; }
    public string Driver { get; init; } = "";
}

/// <summary>Typed wrapper over wslc.exe, the WSL 3 container CLI. Every method throws <see cref="WslCommandException"/> on failure.</summary>
public interface IWslcClient
{
    /// <summary>wslc.exe ships with WSL 3.0 and later.</summary>
    bool IsInstalled { get; }

    Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImageInfo>> ListImagesAsync(CancellationToken cancellationToken = default);

    /// <summary>The container's full configuration, as <c>wslc inspect</c> prints it (JSON).</summary>
    Task<string> InspectContainerAsync(string container, CancellationToken cancellationToken = default);

    Task StopContainerAsync(string container, CancellationToken cancellationToken = default);
    Task StartContainerAsync(string container, CancellationToken cancellationToken = default);
    Task ExportContainerAsync(string container, string outputFile, CancellationToken cancellationToken = default);
    Task SaveImageAsync(string image, string outputFile, CancellationToken cancellationToken = default);

    /// <summary>Loads a saved image archive (plain or gzipped); returns what it contained, e.g. "alpine:latest".</summary>
    Task<IReadOnlyList<string>> LoadImagesAsync(string inputFile, CancellationToken cancellationToken = default);

    /// <summary>Creates an image from a container filesystem tarball (plain or gzipped); returns the image id.</summary>
    Task<string> ImportImageAsync(string inputFile, string imageReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates (doesn't start) a container; returns its id. Settings this wslc's <c>create</c> doesn't know are
    /// left out (see <see cref="ContainerSpec.BuildCreate"/> with <see cref="WslcCapabilities.CreateOptions"/>).
    /// </summary>
    Task<string> CreateContainerAsync(ContainerSpec spec, CancellationToken cancellationToken = default);

    /// <summary>What this wslc supports, from its own help; cached. Never throws: unknown parts stay null or empty.</summary>
    Task<WslcCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't list volumes.");

    /// <summary><c>wslc volume inspect</c>: the volume's own record (JSON).</summary>
    Task<string> InspectVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't inspect volumes.");

    Task CreateVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't create volumes.");

    Task RemoveVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't remove volumes.");

    /// <summary>Makes sure an image is here, pulling it if not. Returns true when it had to be pulled.</summary>
    Task<bool> EnsureImageAsync(string reference, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't pull images.");

    /// <summary>
    /// Writes the volume's whole content as a tar archive to <paramref name="outputFile"/>, read through a throwaway container
    /// of <paramref name="helperImage"/> that mounts it read-only.
    /// </summary>
    Task ArchiveVolumeAsync(string volume, string helperImage, string outputFile, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't read volumes.");

    /// <summary>Unpacks a tar archive (plain or gzipped) into the volume through a throwaway container, keeping owners and permissions.</summary>
    Task FillVolumeAsync(string volume, string helperImage, string inputFile, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't fill volumes.");

    // Stream versions (v0.13): an encrypted backup is sealed as the archive streams out of wslc, so it is never on the disk in the clear
    // (wslc 3.0.3 checked: export and save write the archive to standard output without --output), and a volume is filled straight from
    // the decrypted stream. load --input - and import - can't read a pipe ("unexpected EOF", plain or gzipped; a redirected file works),
    // so an encrypted image or container backup is decrypted into a work file for them.

    /// <summary><c>wslc export</c> to <paramref name="output"/>: the container's filesystem as a tar stream.</summary>
    Task ExportContainerAsync(string container, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't stream an export.");

    /// <summary><c>wslc save</c> to <paramref name="output"/>.</summary>
    Task SaveImageAsync(string image, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't stream a save.");

    /// <summary>The volume's content as a tar stream to <paramref name="output"/> (see the file version).</summary>
    Task ArchiveVolumeAsync(string volume, string helperImage, Stream output, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't stream a volume.");

    /// <summary>Fills the volume from what <paramref name="input"/> opens: a tar archive, gzipped when <paramref name="gzipped"/>.</summary>
    Task FillVolumeAsync(string volume, string helperImage, Func<Stream> input, bool gzipped, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} can't fill a volume from a stream.");

    /// <summary>
    /// <c>wslc info --format json</c>: the settings file and the sessions; null if wslc couldn't say.
    /// Throws <see cref="WslcPolicyException"/> when a policy refused it.
    /// </summary>
    Task<WslcSystemInfo?> GetSystemInfoAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs wslc.exe (WSL's container tool): lists containers, images and volumes, and saves, exports, loads, imports and creates them.
/// </summary>
public sealed class WslcClient(IProcessRunner runner, string? wslcPath = null) : IWslcClient
{
    private readonly string _wslc = wslcPath ?? DefaultPath();
    private readonly SemaphoreSlim _capabilitiesLock = new(1, 1);
    private WslcCapabilities? _capabilities;

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslc.exe");

    public bool IsInstalled => File.Exists(_wslc);

    public async Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default) =>
        WslcJson.Rows(await RunAsync(["list", "--all", "--size", "--format", "json"], cancellationToken), "containers", "ID")
            .Select(e => new ContainerInfo
            {
                Id = e.Text("ID"),
                // Names can list several, comma-separated, and Docker-style ones start with '/'.
                Name = e.Text("Names").Split(',')[0].Trim().TrimStart('/'),
                Image = e.Text("Image"),
                State = e.Text("State"),
                Status = e.Text("Status"),
                CreatedAt = e.Text("CreatedAt"),
                Size = e.Text("Size"),
            })
            .Where(c => c.Id.Length > 0)
            .ToList();

    public async Task<IReadOnlyList<ImageInfo>> ListImagesAsync(CancellationToken cancellationToken = default) =>
        WslcJson.Rows(await RunAsync(["images", "--format", "json"], cancellationToken), "images", "ID")
            .Select(e => new ImageInfo
            {
                Id = e.Text("ID"),
                Repository = e.Text("Repository"),
                Tag = e.Text("Tag"),
                Size = e.Text("Size"),
                CreatedAt = e.Text("CreatedAt"),
                Containers = int.TryParse(e.Text("Containers"), out var count) ? count : 0,
            })
            .Where(i => i.Id.Length > 0)
            .ToList();

    public Task<string> InspectContainerAsync(string container, CancellationToken cancellationToken = default) =>
        RunAsync(["inspect", "--format", "json", container], cancellationToken);

    public Task StopContainerAsync(string container, CancellationToken cancellationToken = default) =>
        RunAsync(["stop", container], cancellationToken);

    public Task StartContainerAsync(string container, CancellationToken cancellationToken = default) =>
        RunAsync(["start", container], cancellationToken);

    // wslc, like wsl.exe, can't use paths of 260+ characters and only says "path not found" (seen with 3.0.3).
    public Task ExportContainerAsync(string container, string outputFile, CancellationToken cancellationToken = default)
    {
        WslClient.EnsureShortEnough(outputFile);
        return RunAsync(["export", "--output", outputFile, container], cancellationToken);
    }

    public Task SaveImageAsync(string image, string outputFile, CancellationToken cancellationToken = default)
    {
        WslClient.EnsureShortEnough(outputFile);
        return RunAsync(["save", "--output", outputFile, image], cancellationToken);
    }

    public async Task<IReadOnlyList<string>> LoadImagesAsync(string inputFile, CancellationToken cancellationToken = default)
    {
        WslClient.EnsureShortEnough(inputFile);
        return LoadedImages(await RunAsync(["load", "--quiet", "--input", inputFile], cancellationToken));
    }

    public async Task<string> ImportImageAsync(string inputFile, string imageReference, CancellationToken cancellationToken = default)
    {
        WslClient.EnsureShortEnough(inputFile);
        return LastLine(await RunAsync(["import", inputFile, imageReference], cancellationToken));
    }

    public Task ExportContainerAsync(string container, Stream output, CancellationToken cancellationToken = default) =>
        StreamOutAsync(["export", container], output, cancellationToken);

    public Task SaveImageAsync(string image, Stream output, CancellationToken cancellationToken = default) =>
        StreamOutAsync(["save", image], output, cancellationToken);

    // "Loaded image: alpine:latest" or, for untagged images, "Loaded image ID: sha256:...".
    private static List<string> LoadedImages(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("Loaded image", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
            .Select(line => line[(line.IndexOf(':') + 1)..].Trim())
            .ToList();

    // What comes is checked to be an archive (v0.16.1): a wslc that printed something else there would have it kept as a good backup.
    private async Task StreamOutAsync(IReadOnlyList<string> args, Stream output, CancellationToken cancellationToken)
    {
        var head = new Infrastructure.ArchiveHead(output);
        Check(await runner.StreamAsync(new ProcessSpec(_wslc, args) { StartFailureHint = "Containers need WSL 3.0 or later." }, head, cancellationToken), args);
        head.Require("wslc", null);
    }

    public async Task<string> CreateContainerAsync(ContainerSpec spec, CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        return LastLine(await RunAsync(spec.BuildCreate(capabilities.CreateOptions).Arguments, cancellationToken));
    }

    public async Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken cancellationToken = default) =>
        WslcJson.Rows(await RunAsync(["volume", "list", "--format", "json"], cancellationToken), "volumes", "Name")
            .Select(e => new VolumeInfo { Name = e.Text("Name"), Driver = e.Text("Driver") })
            .Where(v => v.Name.Length > 0)
            .ToList();

    public Task<string> InspectVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        RunAsync(["volume", "inspect", volume], cancellationToken);

    public Task CreateVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        RunAsync(["volume", "create", volume], cancellationToken);

    public Task RemoveVolumeAsync(string volume, CancellationToken cancellationToken = default) =>
        RunAsync(["volume", "remove", volume], cancellationToken);

    public async Task<bool> EnsureImageAsync(string reference, CancellationToken cancellationToken = default)
    {
        var withTag = ContainerBackupService.WithDefaultTag(reference);
        // An image pulled by digest (the pinned volume helper) is listed without a tag, so the list can't find it by that reference: wslc is
        // asked for it by name instead (exit 0 when it is there, checked on wslc 3.0.3). Pulling it every time would fail offline.
        if (withTag.Contains('@'))
        {
            if (await TryRunAsync(["image", "inspect", withTag], cancellationToken) is not null)
                return false;
        }
        else if ((await ListImagesAsync(cancellationToken)).Any(i => string.Equals(i.Reference, withTag, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        // Pulled on its own, so that its progress can't end up inside the archive a later run writes to standard output.
        await RunAsync(["pull", withTag], cancellationToken);
        return true;
    }

    // The volume is mounted at /data in a throwaway container; tar writes the archive to standard output, which is taken as raw bytes.
    public async Task ArchiveVolumeAsync(string volume, string helperImage, string outputFile, CancellationToken cancellationToken = default)
    {
        WslClient.EnsureShortEnough(outputFile);
        await using var output = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        await ArchiveVolumeAsync(volume, helperImage, output, cancellationToken);
    }

    public async Task ArchiveVolumeAsync(string volume, string helperImage, Stream output, CancellationToken cancellationToken = default)
    {
        var name = HelperName();
        string[] args = ["run", "--rm", "--name", name, "--volume", $"{volume}:/data:ro", helperImage, "tar", "-C", "/data", "-cf", "-", "."];
        try
        {
            var head = new Infrastructure.ArchiveHead(output);
            Check(await runner.StreamAsync(new ProcessSpec(_wslc, args) { StartFailureHint = "Containers need WSL 3.0 or later." }, head, cancellationToken), args);
            head.Require("wslc", null);
        }
        finally
        {
            await RemoveHelperAsync(name);
        }
    }

    public Task FillVolumeAsync(string volume, string helperImage, string inputFile, CancellationToken cancellationToken = default) =>
        FillVolumeAsync(volume, helperImage, () => new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true),
            inputFile.EndsWith(".gz", StringComparison.OrdinalIgnoreCase), cancellationToken);

    public async Task FillVolumeAsync(string volume, string helperImage, Func<Stream> input, bool gzipped, CancellationToken cancellationToken = default)
    {
        var name = HelperName();
        string[] args = ["run", "--rm", "-i", "--name", name, "--volume", $"{volume}:/data", helperImage, "tar", "-C", "/data", gzipped ? "-xzpf" : "-xpf", "-"];
        try
        {
            var result = await runner.RunAsync(new ProcessSpec(_wslc, args) { StartFailureHint = "Containers need WSL 3.0 or later.", StandardInputSource = input }, cancellationToken);
            Check(result, args);
        }
        finally
        {
            await RemoveHelperAsync(name);
        }
    }

    private static string HelperName() => "wbm-volume-" + Guid.NewGuid().ToString("N")[..8];

    // --rm takes the container away when it ends; this is for when it didn't get that far (cancelled, or wslc went away).
    private async Task RemoveHelperAsync(string name)
    {
        foreach (var args in new[] { new[] { "kill", name }, ["container", "remove", "--force", name] })
        {
            try { await runner.RunAsync(new ProcessSpec(_wslc, args), CancellationToken.None); } catch (WbmException) { }
        }
    }

    private static void Check(ProcessResult result, IReadOnlyList<string> args)
    {
        if (result.ExitCode == 0)
            return;
        var error = new WslCommandException("wslc " + string.Join(' ', args), result.ExitCode, result.CombinedOutput);
        throw PolicyBlock(result.CombinedOutput) is { } block ? new WslcPolicyException(block, error) : error;
    }

    public async Task<WslcCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        if (_capabilities is not null)
            return _capabilities;
        if (!IsInstalled)
            return WslcCapabilities.Unknown;
        await _capabilitiesLock.WaitAsync(cancellationToken);
        try
        {
            if (_capabilities is not null)
                return _capabilities;
            // Help and --version are answered by wslc.exe itself: no session or VM is started for them.
            var probed = WslcCapabilities.Parse(
                await TryRunAsync(["--version"], cancellationToken),
                await TryRunAsync(["create", "--help"], cancellationToken),
                await TryRunAsync(["container", "--help"], cancellationToken));
            // A failed probe (wslc mid-update, say) isn't pinned for the life of the process: the next call asks again.
            if (probed.Version is not null && probed.CreateOptions is not null)
                _capabilities = probed;
            return probed;
        }
        finally
        {
            _capabilitiesLock.Release();
        }
    }

    public async Task<WslcSystemInfo?> GetSystemInfoAsync(CancellationToken cancellationToken = default)
    {
        if (!IsInstalled)
            return null;
        ProcessResult result;
        try
        {
            result = await runner.RunAsync(new ProcessSpec(_wslc, ["info", "--format", "json"]), cancellationToken);
        }
        catch (WbmException)
        {
            return null;
        }
        if (result.ExitCode == 0)
            return WslcSystemInfo.Parse(result.StandardOutput);
        // info talks to wslc's service, so it's where a policy block shows; anything else just means "don't know".
        if (PolicyBlock(result.CombinedOutput) is { } block)
            throw new WslcPolicyException(block, new WslCommandException("wslc info --format json", result.ExitCode, result.CombinedOutput));
        return null;
    }

    /// <summary>Output of a call whose failure only means "don't know"; null when it failed.</summary>
    private async Task<string?> TryRunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        try
        {
            var result = await runner.RunAsync(new ProcessSpec(_wslc, args), cancellationToken);
            return result.ExitCode == 0 ? result.StandardOutput : null;
        }
        catch (WbmException)
        {
            return null;
        }
    }

    private async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(new ProcessSpec(_wslc, args) { StartFailureHint = "Containers need WSL 3.0 or later." }, cancellationToken);
        if (result.ExitCode != 0)
        {
            var error = new WslCommandException("wslc " + string.Join(' ', args), result.ExitCode, result.CombinedOutput);
            throw PolicyBlock(result.CombinedOutput) is { } block ? new WslcPolicyException(block, error) : error;
        }
        return result.StandardOutput;
    }

    /// <summary>
    /// wslc ends every error with "Error code: WSLC_E_...", and those names aren't translated, unlike the message.
    /// ERROR_ACCESS_DISABLED_BY_POLICY is the Win32 code behind a disabled feature.
    /// </summary>
    internal static WslcPolicyBlock? PolicyBlock(string output) =>
        output.Contains("WSLC_E_CONTAINER_DISABLED", StringComparison.Ordinal) ? WslcPolicyBlock.ContainersDisabled
        : output.Contains("WSLC_E_REGISTRY_BLOCKED_BY_POLICY", StringComparison.Ordinal) ? WslcPolicyBlock.RegistryNotAllowed
        : output.Contains("ERROR_ACCESS_DISABLED_BY_POLICY", StringComparison.Ordinal) ? WslcPolicyBlock.DisabledByPolicy
        : null;

    private static string LastLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
}

/// <summary>A list from wslc in a form the app can't read: not an empty list, and not a reason to lose the lists that could be read.</summary>
public sealed class WslcListException(string message) : WbmException(message);

/// <summary>Reading wslc's Docker-style JSON, where field names and shapes vary a little between commands.</summary>
internal static class WslcJson
{
    /// <summary>
    /// wslc 3.0's <c>--format json</c> lists print one object per line, and nothing at all when the list is empty.
    /// A JSON array (Docker's other style) is read too, in case a later wslc switches.
    /// </summary>
    public static IEnumerable<JsonElement> ParseLines(string output)
    {
        // (see Rows for a list that must not come back empty by mistake)
        var trimmed = output.Trim();
        if (trimmed.StartsWith('[') && TryParse(trimmed) is { ValueKind: JsonValueKind.Array } array)
        {
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object)
                    yield return element;
            }
            yield break;
        }
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('{') && TryParse(line) is { } element)
                yield return element;
        }
    }

    /// <summary>
    /// The rows of a list. wslc said something, and none of it is a row with <paramref name="key"/> (v0.16.1): its output changed, and
    /// taking that for an empty list would have "back up all" find nothing and say all is well.
    /// </summary>
    public static List<JsonElement> Rows(string output, string what, string key)
    {
        var rows = ParseLines(output).ToList();
        // An empty array is an empty list in the other style (v0.16.2).
        var emptyArray = TryParse(output.Trim()) is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 0;
        if (output.Trim().Length > 0 && !emptyArray && !rows.Any(row => row.Text(key).Length > 0))
            throw new WslcListException($"wslc's list of {what} came in a form this version of the app can't read, so nothing was done with it. Update the app.");
        return rows;
    }

    public static JsonElement? TryParse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonElement? Property(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }
        return null;
    }

    public static string Text(this JsonElement element, string name) => element.Property(name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString() ?? "",
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "",
        { } value => value.ToString(),
        null => "",
    };

    public static IReadOnlyList<string> Strings(this JsonElement? element) => element is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
        : element is { ValueKind: JsonValueKind.String } single && single.GetString() is { Length: > 0 } text ? [text] : [];
}
