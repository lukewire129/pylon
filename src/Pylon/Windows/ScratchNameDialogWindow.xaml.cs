using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Pylon.Windows;

public partial class ScratchNameDialogWindow : Window
{
    private ScratchNameDialogWindow(
        Window owner,
        string initialName,
        string windowTitle,
        string heading,
        string confirmLabel)
    {
        InitializeComponent();
        Owner = owner;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);
        Title = windowTitle;
        HeadingTextBlock.Text = heading;
        ConfirmButton.Content = confirmLabel;
        NameTextBox.Text = initialName;
        UpdateConfirmButtonState();
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    /// <summary>Returns the trimmed name for pinning a scratch pad, or null when cancelled or left empty.</summary>
    public static string? Ask(Window? owner, string initialName)
        => ShowDialogCore(owner, initialName, "낙서 고정", "낙서 고정하고 이름 붙이기", "고정");

    /// <summary>Returns the trimmed new name for an already-pinned scratch pad, or null when cancelled or left empty.</summary>
    public static string? AskRename(Window? owner, string currentName)
        => ShowDialogCore(owner, currentName, "낙서 이름 변경", "고정된 낙서 이름 변경", "변경");

    /// <summary>Returns the trimmed new alias for a terminal pane (addressable as project/pane), or null when cancelled.</summary>
    public static string? AskPaneName(Window? owner, string currentName)
        => ShowDialogCore(owner, currentName, "패널 이름 변경", "패널 이름 지정 (예: review, api)", "저장");

    private static string? ShowDialogCore(
        Window? owner,
        string initialName,
        string windowTitle,
        string heading,
        string confirmLabel)
    {
        if (owner is null)
        {
            return null;
        }

        var dialog = new ScratchNameDialogWindow(owner, initialName, windowTitle, heading, confirmLabel);
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.NameTextBox.Text)
            ? dialog.NameTextBox.Text.Trim()
            : null;
    }

    private void UpdateConfirmButtonState()
    {
        ConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(NameTextBox.Text);
    }

    private void OnNameTextChanged(object sender, TextChangedEventArgs e) => UpdateConfirmButtonState();

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(NameTextBox.Text))
        {
            DialogResult = true;
        }
    }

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
            if (!string.IsNullOrWhiteSpace(NameTextBox.Text))
            {
                DialogResult = true;
            }
            e.Handled = true;
        }
    }
}
