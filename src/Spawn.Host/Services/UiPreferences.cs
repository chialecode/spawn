using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Spawn.Host.Services;

/// <summary>
/// Process-wide display preferences that any view, template or dialog can bind to without
/// walking the DataContext chain (for example <c>Source={x:Static services:UiPreferences.Instance}</c>).
/// <c>SettingsViewModel</c> owns persistence; this object only mirrors the current value.
/// </summary>
public sealed class UiPreferences : INotifyPropertyChanged
{
    private bool _showTechnicalDetails;

    public static UiPreferences Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// When <see langword="false"/> (default) the shell speaks player language only; when
    /// <see langword="true"/> it also shows hashes, storage internals, process isolation and
    /// other details intended for technically curious players (decision D-37).
    /// </summary>
    public bool ShowTechnicalDetails
    {
        get => _showTechnicalDetails;
        set
        {
            if (_showTechnicalDetails == value)
            {
                return;
            }

            _showTechnicalDetails = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HideTechnicalDetails));
        }
    }

    /// <summary>Convenience inverse of <see cref="ShowTechnicalDetails"/> for player-only content.</summary>
    public bool HideTechnicalDetails => !_showTechnicalDetails;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
