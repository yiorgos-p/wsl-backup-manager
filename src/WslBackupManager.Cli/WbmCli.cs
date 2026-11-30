using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using WslBackupManager.Cli.Commands;
using WslBackupManager.Core;

namespace WslBackupManager.Cli;

internal static class WbmCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        ConsoleSetup.ConfigureEncoding();
        // "wbm --data-dir D:\wbm backup ...": like WBM_DATA_DIR, for portable copies and tests that can't set
        // environment variables. It has to come first. Schedules made with it pass it on to their tasks.
        if (args is ["--data-dir", var dataDirectory, .. var rest])
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryVariable, dataDirectory);
            args = rest;
        }
        var root = BuildRootCommand();
        var parse = root.Parse(args);
        if (parse.Action is ParseErrorAction)
            return ReportUsageErrors(parse);

        using var ctrlC = new CtrlCHandler();
        var verbose = parse.GetValue(CliOptions.Verbose);
        try
        {
            // Our own Ctrl+C handling and error reporting replace System.CommandLine's defaults.
            return await parse.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null }, ctrlC.Token);
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"Run '{parse.CommandPath()} --help' for usage.");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException) when (ctrlC.IsCancellationRequested)
        {
            Console.Error.WriteLine("Cancelled.");
            return ExitCodes.Failure;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(CliContext.Describe(ex, verbose));
            return ExitCodes.Failure;
        }
    }

    /// <summary>wbm's command words: what the app exe takes as "run this, without a window" rather than "open".</summary>
    public static IReadOnlyCollection<string> CommandNames { get; } = BuildRootCommand().Subcommands.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static RootCommand BuildRootCommand()
    {
        var root = new RootCommand($"{WbmInfo.ProductName}: back up, restore, clone and schedule backups of WSL distros, and of WSL containers, images and volumes.{Environment.NewLine}{Environment.NewLine}" +
                                   "To keep settings and history in another folder, put --data-dir <folder> first: wbm --data-dir D:\\wbm-data list")
        {
            CliOptions.Verbose,
            CliOptions.Demo,
            DistroCommands.List(),
            DistroOptionsCommand.Create(),
            ManageCommands.Create(),
            WslCommands.Create(),
            BackupCommands.Backups(),
            BackupCommands.Backup(),
            RestoreCommands.Restore(),
            RestoreCommands.Replace(),
            RestoreCommands.Clone(),
            BrowseCommands.Browse(),
            BrowseCommands.Extract(),
            BrowseCommands.PutBack(),
            VerifyCommand.Create(),
            PruneCommand.Create(),
            SettingsCommand.Create(),
            ScheduleCommand.Create(),
            OffsiteCommands.Create(),
            EncryptionCommands.Create(),
            AttentionCommand.Create(),
            BundleCommands.Create(),
            RestoreTestCommand.Create(),
            ContainerCommands.Create(),
            InfoCommands.History(),
            InfoCommands.Version(),
            UpdateCommand.Create(),
            SetupCommand.Create(),
        };
        root.SetAction(ShowHelpForMissingCommand);

        foreach (var option in root.Options)
        {
            if (option is HelpOption { Action: HelpAction help })
                option.Action = new HelpWithExitCodesAction(help);
            else if (option is VersionOption)
                option.Action = new PrintVersionAction();
        }
        return root;
    }

    /// <summary>For a command group typed on its own (e.g. 'wbm' or 'wbm schedule'): show what it can do.</summary>
    public static int ShowHelpForMissingCommand(ParseResult parse)
    {
        if (parse.RootCommandResult.Command.Options.OfType<HelpOption>().FirstOrDefault()?.Action is SynchronousCommandLineAction help)
            help.Invoke(parse);
        return ExitCodes.Usage;
    }

    private static int ReportUsageErrors(ParseResult parse)
    {
        foreach (var error in parse.Errors)
            Console.Error.WriteLine(error.Message);
        Console.Error.WriteLine($"Run '{parse.CommandPath()} --help' for usage.");
        return ExitCodes.Usage;
    }

    /// <summary>The standard help, plus the exit codes (in full on the root, as a pointer elsewhere).</summary>
    private sealed class HelpWithExitCodesAction(HelpAction inner) : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            var result = inner.Invoke(parseResult);
            var output = parseResult.InvocationConfiguration.Output;
            output.WriteLine(parseResult.CommandResult.Command is RootCommand ? ExitCodes.HelpText : ExitCodes.ShortHelpText);
            output.WriteLine();
            return result;
        }
    }

    private sealed class PrintVersionAction : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            parseResult.InvocationConfiguration.Output.WriteLine($"wbm {WbmInfo.Version}");
            return ExitCodes.Success;
        }
    }
}
