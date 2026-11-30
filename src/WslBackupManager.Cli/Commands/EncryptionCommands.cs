using System.CommandLine;
using WslBackupManager.Core;
using WslBackupManager.Core.Backups;

namespace WslBackupManager.Cli.Commands;

/// <summary><c>wbm encryption</c>: encrypted backups, their recovery key and the optional password.</summary>
internal static class EncryptionCommands
{
    internal const string Warning =
        "This key is the only way to open your encrypted backups. If you lose it, nobody can open them: not you, not the app, not its author. " +
        "Keep it somewhere other than this PC and the backup drive: a password manager, a USB stick in a drawer, or on paper.";

    public static Command Create() =>
        new("encryption", "Encrypt backups (AES-256): turn it on or off, see or save the recovery key, set a password, unlock backups on another PC.")
        {
            Status(), On(), Off(), ShowKey(), Password(), Unlock(),
        };

    private static Command Status()
    {
        var command = new Command("status", "Whether new backups are encrypted, and whether this PC has the key.");
        return command.Handle(ctx =>
        {
            var status = ctx.Services.Encryption.Status();
            if (status.KeyId is null)
            {
                ctx.WriteLine("Encryption is off; it has never been turned on. 'wbm encryption on' turns it on.");
                return ExitCodes.Success;
            }
            ctx.WriteLine($"Encryption is {(status.Enabled ? "on: new backups are encrypted" : "off: new backups aren't encrypted")}.");
            ctx.WriteLine($"Key {status.KeyId}: {(status.KeyIsHere ? "on this PC (Windows' Credential Manager)" : "NOT on this PC. Unlock it: wbm encryption unlock")}.");
            ctx.WriteLine(status.HasPassword ? "A password unlocks it too (its file is in the backup folder)." : "No password: only the recovery key unlocks it on another PC.");
            if (status.Locked)
                ctx.WriteLine("Backups will fail until the key is unlocked: they are never written unencrypted while encryption is on.");
            return status.Locked ? ExitCodes.Failure : ExitCodes.Success;
        });
    }

    private static Command On()
    {
        var keyFile = new Option<string?>("--key-file") { Description = "Write the recovery key to this text file instead of showing it (to print, or keep apart from the PC). Without a console to type on, it is required: the file is the saved copy.", HelpName = "file" };
        var password = new Option<bool>("--password") { Description = "Set a password too (asked for twice): on another PC it unlocks the backups as the recovery key does." };
        var passwordStdin = new Option<bool>("--password-stdin") { Description = "With --password: read it from standard input (one line) instead of asking." };
        var command = new Command("on", "Encrypt new backups. Shows the recovery key (or, with --key-file, writes it to that file only), which you must keep: without it, the encrypted backups can't be opened.") { keyFile, password, passwordStdin };
        return command.Handle(ctx =>
        {
            var keys = ctx.Services.Encryption;
            if (keys.Status() is { Enabled: true, KeyIsHere: true })
            {
                ctx.WriteLine("Encryption is already on. 'wbm encryption show-key' shows the recovery key again.");
                return ExitCodes.Success;
            }
            if (keys.Status() is { Locked: true, KeyId: { } lockedId })
                throw new WbmException($"Encryption is on with key {lockedId}, which isn't on this PC. Unlock it first ('wbm encryption unlock'): the backups made with it need it.");
            // Turned off before, its key still here: on again with the same key (the backups made then and now open with the one recovery
            // key), nothing to show or type back.
            if (keys.Status() is { Enabled: false, KeyId: { } again, KeyIsHere: true } && keys.Find(again) is { } existing && ctx.Get(keyFile) is null && !ctx.Get(password))
            {
                keys.TurnOn(existing, RecoveryKey.LastGroup(existing));
                ctx.WriteLine($"Encryption is on again, with the key you already have ({existing.Id}). Your recovery key and password stay as they are.");
                return ExitCodes.Success;
            }
            var key = keys.ProposeKey();
            var text = RecoveryKey.Format(key);
            var file = ctx.Get(keyFile) is { } f ? Path.GetFullPath(f) : null;
            if (file is null && !ctx.CanPrompt)
                throw new UsageException("There is no console to show the key on and have it typed back. Use --key-file <file> to have it written to a file.");
            if (file is not null && File.Exists(file))
                throw new WbmException($"{file} already exists; choose another name.");

            // The password first: a wrong one (too short, typed differently twice) stops it before any key file is written.
            string? newPassword = null;
            if (ctx.Get(password))
                newPassword = ctx.Get(passwordStdin) ? CheckedPassword(OffsiteCommands.ReadLineFromStandardInput("password")) : AskNewPassword(ctx, "--password-stdin");

            if (file is null)
            {
                ctx.WriteLine();
                ctx.WriteLine("  Your recovery key:");
                ctx.WriteLine();
                ctx.WriteLine("    " + text);
                ctx.WriteLine();
            }
            else
            {
                // Written to the file only, not shown as well: where there is no console (a script, a task) what is shown ends up in logs.
                File.WriteAllText(file, BackupKeys.KeyFileText(key, Environment.MachineName, DateTimeOffset.Now));
                ctx.WriteLine($"The recovery key is written to {file}. Move it off this PC.");
            }
            ctx.WriteLine(Warning);
            if (keys.IsOffsiteKey(key))
                ctx.WriteLine("It is the same key as your off-site copies' (one key to keep, not two).");
            ctx.WriteLine();

            string typed;
            if (ctx.CanPrompt)
            {
                typed = ctx.Prompt("To show you have it saved, type its last 5 characters: ")?.Trim() ?? "";
            }
            else
            {
                typed = RecoveryKey.LastGroup(key); // the file just written is the saved copy
            }
            try
            {
                keys.TurnOn(key, typed, newPassword);
            }
            catch (WbmException) when (file is not null)
            {
                // Not turned on: the next try makes another key, so this file would be for a key that was never used.
                File.Delete(file);
                throw;
            }
            ctx.WriteLine($"Encryption is on: new backups are encrypted with key {key.Id}. Backups made before stay as they are.");
            return ExitCodes.Success;
        });
    }

    private static Command Off()
    {
        var command = new Command("off", "Stop encrypting new backups. The key stays on this PC: the backups encrypted before still need it.");
        return command.Handle(ctx =>
        {
            ctx.Services.Encryption.TurnOff();
            ctx.WriteLine("New backups aren't encrypted. Backups encrypted before still need the recovery key: keep it.");
            return ExitCodes.Success;
        });
    }

    private static Command ShowKey()
    {
        var stdin = new Option<bool>("--password-stdin") { Description = "Read the password from standard input instead of asking." };
        var keyFile = new Option<string?>("--key-file") { Description = "Write it to this text file instead of showing it.", HelpName = "file" };
        var command = new Command("show-key", "Show the recovery key again (asks for the password, if one is set).") { stdin, keyFile };
        return command.Handle(ctx =>
        {
            var keys = ctx.Services.Encryption;
            string? password = null;
            if (keys.Status().HasPassword)
                password = ctx.Get(stdin) ? OffsiteCommands.ReadLineFromStandardInput("password") : OffsiteCommands.RequireSecret(ctx, "Password: ", "--password-stdin");
            var text = keys.ShowRecoveryKey(password);
            if (ctx.Get(keyFile) is { } f)
            {
                var file = Path.GetFullPath(f);
                if (File.Exists(file))
                    throw new WbmException($"{file} already exists; choose another name.");
                RecoveryKey.TryParse(text, out var key, out _);
                File.WriteAllText(file, BackupKeys.KeyFileText(key!, Environment.MachineName, DateTimeOffset.Now));
                ctx.WriteLine($"Written to {file}. Move it off this PC.");
                return ExitCodes.Success;
            }
            ctx.WriteLine(text);
            ctx.Info(Warning);
            return ExitCodes.Success;
        });
    }

    private static Command Password()
    {
        var remove = new Option<bool>("--remove") { Description = "Remove the password: only the recovery key unlocks the backups then." };
        var stdin = new Option<bool>("--stdin") { Description = "Read the passwords from standard input, one per line (the current one first, if one is set; then the new one)." };
        var command = new Command("password", $"Set or change the password ({BackupKeys.MinimumPasswordLength} characters or more). It unlocks the backups on another PC, as the recovery key does.") { remove, stdin };
        return command.Handle(ctx =>
        {
            var keys = ctx.Services.Encryption;
            var piped = ctx.Get(stdin);
            string? current = null;
            if (keys.Status().HasPassword)
                current = piped ? OffsiteCommands.ReadLineFromStandardInput("current password") : OffsiteCommands.RequireSecret(ctx, "Current password: ", "--stdin");
            if (ctx.Get(remove))
            {
                keys.SetPassword(null, current);
                ctx.WriteLine("The password is removed: only the recovery key unlocks the backups now.");
                return ExitCodes.Success;
            }
            var next = piped ? OffsiteCommands.ReadLineFromStandardInput("new password") : AskNewPassword(ctx, "--stdin");
            keys.SetPassword(next, current);
            ctx.WriteLine($"The password is set. Its file is {BackupKeys.PasswordFilePath(ctx.LoadSettings().BackupRoot, keys.Status().KeyId!)}; the recovery key still works too.");
            return ExitCodes.Success;
        });
    }

    private static Command Unlock()
    {
        var keyOrFile = new Argument<string?>("key-or-file") { Description = "The recovery key, or the text file it was saved in. Leave it out to be asked (for the key or the password).", Arity = ArgumentArity.ZeroOrOne };
        var stdin = new Option<bool>("--stdin") { Description = "Read the recovery key or the password from standard input." };
        var folder = new Option<string?>("--folder") { Description = "A backup folder holding the password file (when it isn't the configured one: a USB drive, say).", HelpName = "folder" };
        var command = new Command("unlock", "Bring the key onto this PC (a new PC, after a reinstall), from the recovery key or the password, to open encrypted backups.") { keyOrFile, stdin, folder };
        return command.Handle(ctx =>
        {
            string secret;
            if (ctx.Get(keyOrFile) is { } given)
                secret = File.Exists(given) ? File.ReadAllText(given) : given;
            else if (ctx.Get(stdin))
                secret = OffsiteCommands.ReadLineFromStandardInput("recovery key or password");
            else
                secret = OffsiteCommands.RequireSecret(ctx, "Recovery key or password: ", "--stdin");
            var key = ctx.Services.Encryption.Unlock(secret, ctx.Get(folder) is { } f ? Path.GetFullPath(f) : null);
            ctx.WriteLine($"Key {key.Id} is on this PC now: its encrypted backups can be restored, checked and browsed.");
            if (!ctx.Services.Encryption.Status().Enabled)
                ctx.WriteLine("New backups aren't encrypted yet: 'wbm encryption on' does that, with this key.");
            return ExitCodes.Success;
        });
    }

    private static string AskNewPassword(CliContext ctx, string stdinOption)
    {
        var first = CheckedPassword(OffsiteCommands.RequireSecret(ctx, $"New password ({BackupKeys.MinimumPasswordLength} characters or more): ", stdinOption));
        return OffsiteCommands.RequireSecret(ctx, "Again: ", stdinOption) == first ? first : throw new WbmException("The two passwords differ; nothing was changed.");
    }

    private static string CheckedPassword(string password) =>
        password.Length >= BackupKeys.MinimumPasswordLength ? password
            : throw new WbmException($"Use a password of at least {BackupKeys.MinimumPasswordLength} characters: anyone with the backup drive can try passwords against it.");
}
