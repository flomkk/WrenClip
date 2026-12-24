// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;

namespace WrenClip.Settings;

/// <summary>Whether clips are currently selected in the gallery. All tiles then show their circle (MainWindow.Pick.cs).</summary>
public sealed class ClipPicker : INotifyPropertyChanged
{
    public static ClipPicker Instance { get; } = new();

    private bool _isActive;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
