using System.Windows;
using System.Windows.Input;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class LinkOpenPickerDialogWindow : FluentWindow
{
    private sealed record ChoiceItem(bool OpenInInternalBrowser, string Label, string Description);

    private static readonly IReadOnlyList<ChoiceItem> Choices =
    [
        new(true, "Pylon 내장 브라우저", "Pylon 작업 공간 타일에서 바로 엽니다."),
        new(false, "외부 기본 브라우저", "Windows 기본 웹 브라우저(Edge/Chrome 등)로 엽니다.")
    ];

    public WebLinkOpenChoice? SelectedChoice { get; private set; }

    public LinkOpenPickerDialogWindow(Window owner, string url)
    {
        InitializeComponent();
        Owner = owner;
        UrlTextBlock.Text = url;
        OptionListBox.ItemsSource = Choices;
        OptionListBox.SelectedIndex = 0;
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

    private void OnOptionListDoubleClick(object sender, MouseButtonEventArgs e)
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
        if (OptionListBox.SelectedItem is not ChoiceItem item)
        {
            return;
        }

        SelectedChoice = new WebLinkOpenChoice(item.OpenInInternalBrowser, RememberCheckBox.IsChecked == true);
        DialogResult = true;
        Close();
    }
}
