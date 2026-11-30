namespace WslBackupManager.App;

/// <summary>Command-line switches. Unknown arguments are ignored so a stray flag never stops the app opening.</summary>
public sealed record AppOptions
{
    /// <summary>Use an in-memory fake WSL and a throwaway sandbox folder instead of the real system.</summary>
    public bool Demo { get; init; }

    /// <summary>Run the scripted self-check against demo data and exit with 0 (passed) or 1 (failed). Implies demo mode.</summary>
    public bool Smoke { get; init; }

    /// <summary>With <see cref="Smoke"/>: also render every page and dialog to PNGs in this folder.</summary>
    public string? SnapshotDirectory { get; init; }

    /// <summary>Keep settings and history here instead of %APPDATA% / %LOCALAPPDATA% (portable or test use).</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Started by the app itself (after an update or a move of the data folder): waits for the old window to close.</summary>
    public bool Restarted { get; init; }

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var options = new AppOptions();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--smoke":
                    options = options with { Smoke = true, Demo = true };
                    break;
                case "--snapshots" when i + 1 < args.Count:
                    options = options with { SnapshotDirectory = args[++i] };
                    break;
                case "--restarted":
                    options = options with { Restarted = true };
                    break;
                case "--data-dir" when i + 1 < args.Count:
                    options = options with { DataDirectory = args[++i] };
                    break;
            }
        }
        return options;
    }
}
