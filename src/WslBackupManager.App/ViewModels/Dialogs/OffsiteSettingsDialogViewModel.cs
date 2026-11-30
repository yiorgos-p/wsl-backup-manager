using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslBackupManager.App.Services;
using WslBackupManager.Core.Offsite;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>Where the second copy goes (a folder or a share), and what it keeps.</summary>
public sealed partial class OffsiteSettingsDialogViewModel : DialogViewModel
{
    private readonly OffsiteService _offsite;
    private readonly IDialogService _dialogs;
    private readonly OffsiteSettings _original;

    /// <param name="backupsEncrypted">Backup encryption is on, so the copies (the backups as they are) are encrypted too.</param>
    public OffsiteSettingsDialogViewModel(OffsiteSettings current, OffsiteService offsite, IDialogService dialogs, bool backupsEncrypted)
    {
        _original = current;
        _offsite = offsite;
        _dialogs = dialogs;
        BackupsEncrypted = backupsEncrypted;

        Enabled = current.Enabled || string.IsNullOrWhiteSpace(current.Location);
        FolderPath = current.Kind == OffsiteKind.Folder ? current.Location : "";
        PcName = current.Name;
        Auto = current.Auto;
        IncludeContainers = current.IncludeContainers;
        VerifyReadBack = current.VerifyReadBack;
        KeepLast = current.Retention.KeepLast.ToString(CultureInfo.InvariantCulture);
        KeepDaily = current.Retention.KeepDaily.ToString(CultureInfo.InvariantCulture);
        KeepWeekly = current.Retention.KeepWeekly.ToString(CultureInfo.InvariantCulture);
        KeepMonthly = current.Retention.KeepMonthly.ToString(CultureInfo.InvariantCulture);
        Initialized();
    }

    public override string Title => "Off-site copies";
    public override string PrimaryButtonText => "Save";
    public override double DialogWidth => 640;

    public string ThisPcName => Environment.MachineName;

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    // ---- where ----

    [ObservableProperty]
    public partial string FolderPath { get; set; }

    /// <summary>Settings from before v0.14 that sent copies to an SFTP server, which is gone: they have to choose a folder.</summary>
    public bool WasSftp => _original.Kind == OffsiteKind.Sftp;

    [RelayCommand]
    private void BrowseFolder()
    {
        if (_dialogs.PickFolder("Where should the second copy go?", string.IsNullOrWhiteSpace(FolderPath) ? null : FolderPath) is { } picked)
            FolderPath = picked;
    }

    // ---- who ----

    [ObservableProperty]
    public partial string PcName { get; set; }

    // ---- encryption ----

    public bool BackupsEncrypted { get; }

    public string EncryptionText => BackupsEncrypted
        ? "The backups are encrypted, so their copies are too."
        : "The copies are the backups as they are. Turn on encryption (Settings → Encryption) to encrypt both.";

    /// <summary>Copies used to be encrypted on their own; saving these settings sends the backups as they are.</summary>
    public string OldEncryptionNote => !_original.Encrypt ? ""
        : BackupsEncrypted
            ? "Before v0.14 these copies were encrypted on their own. They still only take encrypted backups: one made before encryption was " +
              "turned on isn't copied ('wbm offsite set --plain' sends those too)."
            : "Before v0.14 these copies were encrypted on their own. Saving sends the backups as they are, unencrypted, from now on " +
              "(copies made before stay encrypted and readable). To keep them encrypted, turn on encryption in Settings first.";

    // ---- what's done ----

    [ObservableProperty]
    public partial bool Auto { get; set; }

    [ObservableProperty]
    public partial bool IncludeContainers { get; set; }

    [ObservableProperty]
    public partial bool VerifyReadBack { get; set; }

    [ObservableProperty]
    public partial string KeepLast { get; set; }

    [ObservableProperty]
    public partial string KeepDaily { get; set; }

    [ObservableProperty]
    public partial string KeepWeekly { get; set; }

    [ObservableProperty]
    public partial string KeepMonthly { get; set; }

    // ---- testing ----

    [ObservableProperty]
    public partial string? TestMessage { get; private set; }

    [ObservableProperty]
    public partial bool TestOk { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    public partial bool IsTesting { get; private set; }

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        var (settings, error) = Build();
        if (settings is null || settings.Validate() is not null)
        {
            TestOk = false;
            TestMessage = error ?? settings?.Validate();
            return;
        }
        IsTesting = true;
        TestMessage = "Trying…";
        TestOk = false;
        try
        {
            var result = await Task.Run(() => _offsite.TestAsync(settings));
            TestOk = result.Ok;
            TestMessage = result.Message + (result.Ok && result.Machines.Count > 0 ? $" PC folders there: {string.Join(", ", result.Machines)}." : "");
        }
        finally
        {
            IsTesting = false;
        }
    }

    private bool CanTest() => !IsTesting;

    // ---- result ----

    protected override string? Validate()
    {
        var (settings, error) = Build();
        if (error is not null)
            return error;
        return Enabled ? settings!.Validate() : null;
    }

    public OffsiteSettings Result() => Build().Settings!;

    private (OffsiteSettings? Settings, string? Error) Build()
    {
        if (!TryCount(KeepLast, out var last) || !TryCount(KeepDaily, out var daily) || !TryCount(KeepWeekly, out var weekly) || !TryCount(KeepMonthly, out var monthly))
            return (null, "The numbers of copies to keep are whole numbers of 0 or more.");
        return (_original with
        {
            Enabled = Enabled,
            Kind = OffsiteKind.Folder,
            Location = FolderPath.Trim(),
            Name = PcName.Trim(),
            // With backup encryption off, saving is the choice the old setting waited for (the note above says what it means); with it on,
            // the setting stays and keeps backups made before it out.
            Encrypt = _original.Encrypt && BackupsEncrypted,
            Auto = Auto,
            IncludeContainers = IncludeContainers,
            VerifyReadBack = VerifyReadBack,
            Retention = new Core.Backups.RetentionPolicy { KeepLast = last, KeepDaily = daily, KeepWeekly = weekly, KeepMonthly = monthly },
        }, null);
    }

    private static bool TryCount(string text, out int value) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
