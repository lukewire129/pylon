using System.Windows;
using System.Windows.Input;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class AgentPickerDialogWindow : FluentWindow
{
    public string? SelectedAgentKey { get; private set; }
    public bool RememberAsDefault => RememberCheckBox.IsChecked == true;

    public AgentPickerDialogWindow(Window owner)
        : this(
            owner,
            MainShellViewModel.DefaultAgentOptions.Where(o => !string.IsNullOrEmpty(o.Key)).ToList(),
            "새 낙서장에서 시작할 에이전트를 선택하세요.",
            showRemember: true)
    {
    }

    public AgentPickerDialogWindow(
        Window owner,
        IReadOnlyList<DefaultAgentOption> choices,
        string prompt,
        bool showRemember)
    {
        InitializeComponent();
        Owner = owner;
        PromptText.Text = prompt;
        RememberCheckBox.Visibility = showRemember ? Visibility.Visible : Visibility.Collapsed;

        AgentListBox.ItemsSource = choices;
        if (choices.Count > 0)
        {
            AgentListBox.SelectedIndex = 0;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ConfirmSelection();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnAgentListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ConfirmSelection();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ConfirmSelection();
        }
    }

    private void ConfirmSelection()
    {
        if (AgentListBox.SelectedItem is not DefaultAgentOption option)
        {
            return;
        }

        SelectedAgentKey = option.Key;
        DialogResult = true;
        Close();
    }
}
