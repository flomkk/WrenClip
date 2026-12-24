// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;

namespace WrenClip.Settings;

/// <summary>Input dialog (e.g. for renaming); uses the common AppDialog.</summary>
internal static class PromptDialog
{
    /// <summary>Returns the entered text, null on cancel.</summary>
    public static string? Show(Window owner, string title, string label, string initial) =>
        AppDialog.Prompt(owner, title, label, initial, "OK");
}
