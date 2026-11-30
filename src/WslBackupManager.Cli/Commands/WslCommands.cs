using System.CommandLine;

namespace WslBackupManager.Cli.Commands;

/// <summary>'wbm wsl …': WSL itself, as against one distro.</summary>
internal static class WslCommands
{
    public static Command Create() => new("wsl", "WSL itself: its version and status, and the version new distros get. (wsl --update and wsl --shutdown do the rest.)")
    {
        Status(), DefaultVersion(),
    };

    private static Command Status()
    {
        var json = CliOptions.Json();
        var command = new Command("status", "Show WSL's version, its status, and what is running.") { json };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            var status = await ctx.Services.Host.GetStatusAsync(ctx.Cancellation);
            if (ctx.Get(json))
            {
                ctx.WriteJson(new { Version = status.Version?.WslVersion, Kernel = status.Version?.KernelVersion, status.DefaultVersion, status.DefaultDistro, status.Running });
                return ExitCodes.Success;
            }
            if (status.Version is { } version)
            {
                foreach (var line in version.Lines)
                    ctx.WriteLine($"{line.Key}: {line.Value}");
            }
            ctx.WriteLine(status.StatusText);
            ctx.WriteLine($"Running: {(status.Running.Count == 0 ? "nothing" : string.Join(", ", status.Running))}");
            return ExitCodes.Success;
        });
    }

    private static Command DefaultVersion()
    {
        var version = new Argument<int>("version") { Description = "1 or 2." };
        var command = new Command("default-version", "Choose the WSL version that new distros get.") { version };
        return command.Handle(async ctx =>
        {
            ctx.LoadSettings();
            ctx.WriteLine(await ctx.Services.Host.SetDefaultVersionAsync(ctx.Get(version), ctx.Cancellation));
            return ExitCodes.Success;
        });
    }
}
