namespace WslBackupManager.Cli;

internal static class ExitCodes
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int Partial = 3;

    public const string HelpText = """
        Exit codes:
          0  Success.
          1  Failed, or cancelled with Ctrl+C.
          2  Usage error: unknown command or option, bad value, or a missing --yes.
          3  Partly done: some distros, containers, images or backups in a batch failed or were skipped.
        """;

    public const string ShortHelpText = "Exit codes: 0 success, 1 failure, 2 usage error, 3 partial (see 'wbm --help').";

    /// <summary>Success only if everything worked; failure if something failed and nothing succeeded; partial otherwise (some failed or were skipped).</summary>
    public static int ForBatch(int succeeded, int failed, int skipped) =>
        failed == 0 && skipped == 0 ? Success
        : succeeded == 0 && failed > 0 ? Failure
        : Partial;
}

/// <summary>How a backup run went, for the alerts of its schedule.</summary>
internal sealed record RunOutcome(int ExitCode, bool Succeeded, IReadOnlyList<string> Summary)
{
    /// <summary>The run found nothing to back up, so no backup wrote a line to the history: a scheduled run writes one itself.</summary>
    public bool NothingRan { get; init; }

    /// <summary>
    /// A batch succeeded when nothing failed and something was backed up: skipping one that's running is fine, but a
    /// run that skips everything, night after night, is worth hearing about.
    /// </summary>
    public static RunOutcome ForBatch(int created, int failed, int skipped, bool otherProblems, IEnumerable<string> details)
    {
        // otherProblems: the clean-up or the off-site copy failed. The backups themselves are fine, but it is worth hearing about.
        var code = ExitCodes.ForBatch(created, failed, skipped);
        if (code == ExitCodes.Success && otherProblems)
            code = ExitCodes.Partial;
        var succeeded = failed == 0 && !otherProblems && (created > 0 || created + skipped == 0);
        return new RunOutcome(code, succeeded, [$"{created} backed up, {skipped} skipped, {failed} failed.", .. details]);
    }
}

/// <summary>The command line parsed but can't be acted on as given (exit code 2). The message is user-facing.</summary>
internal sealed class UsageException(string message) : Exception(message);
