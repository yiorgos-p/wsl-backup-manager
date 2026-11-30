using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli;

/// <summary>Options shared by several commands.</summary>
internal static class CliOptions
{
    public static readonly Option<bool> Verbose = new("--verbose")
    {
        Description = "Show more detail, including the stack trace of unexpected errors.",
        Recursive = true,
    };

    /// <summary>Hidden: runs against an in-memory fake WSL with data in a temp sandbox (also WBM_DEMO=1).</summary>
    public static readonly Option<bool> Demo = new("--demo") { Hidden = true, Recursive = true };

    public static Option<bool> Json() => new("--json") { Description = "Write machine-readable JSON to stdout." };

    public static Option<bool> NoOffsite() => new("--no-offsite")
    {
        Description = "Don't copy to the off-site destination afterwards, even if off-site copies are on and automatic.",
    };

    /// <summary>The schedule a run belongs to; scheduled tasks pass it, so the run can send that schedule's alerts.</summary>
    public static Option<string?> Schedule() => new("--schedule")
    {
        Description = "The schedule this run belongs to (scheduled tasks pass it): its alerts are sent when the run ends.",
        HelpName = "name",
    };

    public static Option<BackupFormat?> Format(string description) => new("--format")
    {
        Description = description,
        HelpName = "tar|tar.gz|tar.xz|vhd",
        CustomParser = result =>
        {
            var text = result.Tokens.Single().Value;
            if (BackupFormatExtensions.TryParse(text, out var format))
                return format;
            result.AddError($"Unknown format '{text}'. Use tar, tar.gz, tar.xz or vhd.");
            return null;
        },
    };

    public static Option<RunningDistroPolicy?> Running(string description) => new("--running")
    {
        Description = description,
        HelpName = "fail|stop|skip",
        CustomParser = result =>
        {
            var text = result.Tokens.Single().Value;
            if (Enum.TryParse<RunningDistroPolicy>(text, ignoreCase: true, out var policy) && Enum.IsDefined(policy) && !int.TryParse(text, out _))
                return policy;
            result.AddError($"Unknown value '{text}' for --running. Use fail, stop or skip.");
            return null;
        },
    };

    public static Option<int?> NonNegative(string name, string description) => new(name)
    {
        Description = description,
        HelpName = "n",
        CustomParser = result =>
        {
            var text = result.Tokens.Single().Value;
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                return n;
            result.AddError($"{name} needs a whole number of 0 or more, not '{text}'.");
            return null;
        },
    };

    public static string FormatName(BackupFormat? format) => format?.WslFormatName() ?? "?";

    public static string PolicyName(RunningDistroPolicy policy) => policy.ToString().ToLowerInvariant();
}

internal static class CommandExtensions
{
    /// <summary>Runs <paramref name="handler"/> with a fresh <see cref="CliContext"/>, tidying the console afterwards.</summary>
    public static Command Handle(this Command command, Func<CliContext, Task<int>> handler)
    {
        command.SetAction(async (parse, cancellationToken) =>
        {
            var context = new CliContext(parse, cancellationToken);
            try
            {
                return await handler(context);
            }
            finally
            {
                context.Complete();
            }
        });
        return command;
    }

    public static Command Handle(this Command command, Func<CliContext, int> handler) =>
        command.Handle(context => Task.FromResult(handler(context)));

    /// <summary>The words of the command, e.g. "wbm schedule add", for hints.</summary>
    public static string CommandPath(this ParseResult parse)
    {
        var names = new List<string>();
        for (SymbolResult? result = parse.CommandResult; result is not null; result = result.Parent)
        {
            if (result is CommandResult command)
                names.Insert(0, command.Command is RootCommand ? "wbm" : command.Command.Name);
        }
        return string.Join(' ', names);
    }
}
