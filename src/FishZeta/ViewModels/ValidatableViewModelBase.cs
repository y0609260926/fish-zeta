using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FishZeta.Resources;

namespace FishZeta.ViewModels;

/// <summary>
/// Shared base for dialog ViewModels using <see cref="ObservableValidator"/>,
/// exposing reactive <see cref="CanSave"/> and <see cref="ValidationSummary"/> bindings.
/// </summary>
public abstract class ValidatableViewModelBase : ObservableValidator
{
    protected ValidatableViewModelBase()
    {
        ErrorsChanged += OnValidationErrorsChanged;
    }

    public bool CanSave => !HasErrors;

    public string ValidationSummary => string.Join(Strings.Common_ValidationSeparator, GetErrors().Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)));

    private void OnValidationErrorsChanged(object? sender, DataErrorsChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(ValidationSummary));
    }
}
