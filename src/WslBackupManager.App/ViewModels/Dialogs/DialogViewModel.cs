using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace WslBackupManager.App.ViewModels.Dialogs;

/// <summary>
/// Base for everything shown in a <c>DialogWindow</c>: title, button captions, and live validation that
/// re-runs whenever any property changes and enables or disables the primary button.
/// </summary>
public abstract partial class DialogViewModel : ObservableObject
{
    private bool _initialized;
    private bool _validating;

    protected DialogViewModel() => CanAccept = true;

    public abstract string Title { get; }
    public virtual string PrimaryButtonText => "OK";

    /// <summary>Null hides the second button (plain messages only need OK).</summary>
    public virtual string? CloseButtonText => "Cancel";

    /// <summary>Paints the primary button red: for replace, delete and clean-up.</summary>
    public virtual bool IsDestructive => false;

    public virtual double DialogWidth => 520;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand))]
    public partial bool CanAccept { get; private set; }

    /// <summary>Why the dialog can't be accepted yet, when that's worth telling the user.</summary>
    [ObservableProperty]
    public partial string? ValidationMessage { get; private set; }

    /// <summary>Raised with true (accepted) or false (cancelled); the window closes itself in response.</summary>
    public event EventHandler<bool>? CloseRequested;

    [RelayCommand(CanExecute = nameof(CanAccept))]
    private void Accept()
    {
        Revalidate();
        if (CanAccept)
            CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, false);

    /// <summary>Null when the dialog can be accepted; "" to block quietly; anything else is shown to the user.</summary>
    protected virtual string? Validate() => null;

    /// <summary>Call at the end of the constructor: validation starts only once every field is set.</summary>
    protected void Initialized()
    {
        _initialized = true;
        Revalidate();
    }

    protected void Revalidate()
    {
        if (!_initialized)
            return;
        var error = Validate();
        ValidationMessage = string.IsNullOrEmpty(error) ? null : error;
        CanAccept = error is null;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_validating || e.PropertyName is nameof(CanAccept) or nameof(ValidationMessage))
            return;
        _validating = true;
        try
        {
            Revalidate();
        }
        finally
        {
            _validating = false;
        }
    }
}
