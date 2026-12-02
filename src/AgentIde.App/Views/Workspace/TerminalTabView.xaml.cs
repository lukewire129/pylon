using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentIde.Core.ViewModels.Features.Workspace;

namespace AgentIde.App.Views.Workspace;

public partial class TerminalTabView : UserControl
{
    private TerminalTabViewModel? _boundVm;

    public TerminalTabView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Attach(DataContext as TerminalTabViewModel);
        CommandInputBox.Focus();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Detach();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Attach(e.NewValue as TerminalTabViewModel);
    }

    private void Attach(TerminalTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        Detach();
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.OutputLines.CollectionChanged += OnOutputLinesChanged;
        }
    }

    private void Detach()
    {
        if (_boundVm is not null)
        {
            _boundVm.OutputLines.CollectionChanged -= OnOutputLinesChanged;
            _boundVm = null;
        }
    }

    private void OnOutputLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (OutputListBox.Items.Count > 0)
        {
            OutputListBox.ScrollIntoView(OutputListBox.Items[^1]);
        }
    }

    private void OnCommandKeyDown(object sender, KeyEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            _boundVm.ExecuteCommandCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            _boundVm.NavigateHistory(-1);
            CommandInputBox.CaretIndex = CommandInputBox.Text.Length;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down)
        {
            _boundVm.NavigateHistory(1);
            CommandInputBox.CaretIndex = CommandInputBox.Text.Length;
            e.Handled = true;
        }
    }
}
