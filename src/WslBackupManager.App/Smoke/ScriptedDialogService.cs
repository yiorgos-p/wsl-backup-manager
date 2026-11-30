using WslBackupManager.App.Services;
using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;

namespace WslBackupManager.App.Smoke;

/// <summary>
/// Answers dialogs from a script instead of a user. Plain messages (including errors) are acknowledged
/// and recorded; every other dialog must have been queued with <see cref="Expect{T}"/>.
/// </summary>
internal sealed class ScriptedDialogService(SmokeLog log) : IDialogService
{
    private readonly Queue<Func<DialogViewModel, bool>> _script = new();

    public List<DialogViewModel> Shown { get; } = [];

    public IEnumerable<MessageDialogViewModel> Messages => Shown.OfType<MessageDialogViewModel>();

    /// <summary>The folder the next folder picker "chooses"; null cancels it.</summary>
    public string? NextFolder { get; set; }

    /// <summary>Queues the answer for the next prompt: it must be a <typeparamref name="T"/>; adjust it, then accept or cancel.</summary>
    public void Expect<T>(Action<T>? fill = null, bool accept = true) where T : DialogViewModel =>
        _script.Enqueue(dialog =>
        {
            if (dialog is not T typed)
            {
                log.Fail($"expected a {typeof(T).Name}", $"got {dialog.GetType().Name} \"{dialog.Title}\"");
                return false;
            }
            fill?.Invoke(typed);
            return accept;
        });

    public int Pending => _script.Count;

    public bool Show(DialogViewModel dialog)
    {
        Shown.Add(dialog);
        log.Line($"      dialog {dialog.GetType().Name}: {dialog.Title}" + (dialog is MessageDialogViewModel m ? $" | {m.Severity}: {m.Message}" : ""));
        if (dialog is MessageDialogViewModel { IsConfirmation: false })
            return true;
        if (_script.Count == 0)
        {
            log.Fail("unexpected dialog", dialog.Title);
            return false;
        }
        if (!_script.Dequeue()(dialog))
            return false;
        if (!dialog.CanAccept)
        {
            log.Fail("dialog refused to accept", $"{dialog.Title}: {dialog.ValidationMessage}");
            return false;
        }
        dialog.AcceptCommand.Execute(null);
        return true;
    }

    /// <summary>The file the next save or open picker "chooses"; null cancels it.</summary>
    public string? NextFile { get; set; }

    public string? PickSaveFile(string title, string fileName, string filter) => NextFileFor(title);

    public string? PickOpenFile(string title, string filter) => NextFileFor(title);

    private string? NextFileFor(string title)
    {
        log.Line($"      file picker: {title} -> {NextFile ?? "(cancelled)"}");
        var file = NextFile;
        NextFile = null;
        return file;
    }

    public string? PickFolder(string title, string? initialDirectory)
    {
        log.Line($"      folder picker: {title} -> {NextFolder ?? "(cancelled)"}");
        var folder = NextFolder;
        NextFolder = null;
        return folder;
    }
}

/// <summary>Records shell requests instead of opening Explorer windows.</summary>
internal sealed class RecordingShell(SmokeLog log) : IShellService
{
    public bool OpenFolder(string path)
    {
        log.Line($"      shell: open folder {path}");
        return Directory.Exists(path);
    }

    public bool ShowInExplorer(string filePath)
    {
        log.Line($"      shell: show {filePath}");
        return File.Exists(filePath);
    }

    public void OpenUrl(string url) => log.Line($"      shell: open {url}");

    public bool CopyText(string text) => true;

    public bool OpenTerminal(string distro)
    {
        log.Line($"      shell: open a terminal in {distro}");
        Terminals.Add(distro);
        return true;
    }

    public bool OpenRootTerminal(string distro, IReadOnlyList<string> shell)
    {
        log.Line($"      shell: open a root terminal in {distro} ({string.Join(' ', shell)})");
        Terminals.Add($"{distro} as root, {string.Join(' ', shell)}");
        return true;
    }

    /// <summary>The distros a terminal was opened in.</summary>
    public List<string> Terminals { get; } = [];

    /// <summary>What else was opened: "files Debian", "code Debian", "wsl settings".</summary>
    public List<string> Opened { get; } = [];

    public bool OpenDistroFiles(string distro)
    {
        log.Line($"      shell: open {distro}'s files");
        Opened.Add("files " + distro);
        return true;
    }

    public bool HasVsCode { get; set; } = true;

    public bool OpenVsCode(string distro)
    {
        log.Line($"      shell: open VS Code in {distro}");
        Opened.Add("code " + distro);
        return HasVsCode;
    }

    public bool HasWslSettings { get; set; } = true;

    public bool OpenWslSettings()
    {
        log.Line("      shell: open WSL Settings");
        Opened.Add("wsl settings");
        return HasWslSettings;
    }
}

internal sealed class SmokeLog(string filePath)
{
    private readonly object _gate = new();

    public string FilePath { get; } = filePath;
    public int Checks { get; private set; }
    public int Failures { get; private set; }

    public void Line(string text)
    {
        lock (_gate)
        {
            Console.WriteLine(text);
            try
            {
                File.AppendAllText(FilePath, text + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }

    public void Step(string name) => Line($"-- {name}");

    public bool Check(string what, bool ok, string? detail = null)
    {
        Checks++;
        if (!ok)
            Failures++;
        Line($"   [{(ok ? "ok" : "FAIL")}] {what}{(ok || detail is null ? "" : $" ({detail})")}");
        return ok;
    }

    public void Fail(string what, string detail)
    {
        Checks++;
        Failures++;
        Line($"   [FAIL] {what}: {detail}");
    }
}

internal static class MessageDialogExtensions
{
    public static bool IsError(this MessageDialogViewModel message) => message.Severity == MessageSeverity.Error;
}
