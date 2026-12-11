using System.Windows;
using System.Windows.Input;

namespace Grove.Windows;

public partial class ScratchNameDialogWindow : Window
{
    private ScratchNameDialogWindow(Window owner, string initialName)
    {
        InitializeComponent();
        Owner = owner;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);
        NameTextBox.Text = initialName;
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    /// <summary>Returns the trimmed name, or null when cancelled or left empty.</summary>
    public static string? Ask(Window? owner, string initialName)
    {
        if (owner is null)
        {
            return null;
        }

        var dialog = new ScratchNameDialogWindow(owner, initialName);
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.NameTextBox.Text)
            ? dialog.NameTextBox.Text.Trim()
            : null;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }
}
