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
    {
        InitializeComponent();
        Owner = owner;

        var choices = MainShellViewModel.DefaultAgentOptions
            .Where(o => !string.IsNullOrEmpty(o.Key))
            .ToList();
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
