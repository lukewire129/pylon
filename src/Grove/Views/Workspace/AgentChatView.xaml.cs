using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Views.Workspace;

public partial class AgentChatView : UserControl
{
    // Follow new messages only while the user is already at the bottom, so reading older ones isn't interrupted.
    private const double StickToBottomTolerance = 40;

    private AgentChatViewModel? _boundVm;

    public AgentChatView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind(DataContext as AgentChatViewModel);
        Loaded += (_, _) => Bind(DataContext as AgentChatViewModel);
        Unloaded += (_, _) => Bind(null);
        // Poll the transcript only while on screen (not for hidden panes or background tabs).
        IsVisibleChanged += (_, _) => UpdatePolling();
    }

    private void UpdatePolling()
    {
        if (IsVisible)
        {
            _boundVm?.Start();
        }
        else
        {
            _boundVm?.Stop();
        }
    }

    public void FocusInput() => ChatInputBox.Focus();

    private void Bind(AgentChatViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        if (_boundVm is not null)
        {
            _boundVm.Entries.CollectionChanged -= OnEntriesChanged;
            _boundVm.Stop();
        }

        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.Entries.CollectionChanged += OnEntriesChanged;
            UpdatePolling();
            Dispatcher.InvokeAsync(ChatScrollViewer.ScrollToEnd);
        }
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var atBottom = e.Action == NotifyCollectionChangedAction.Reset ||
                       ChatScrollViewer.VerticalOffset >= ChatScrollViewer.ScrollableHeight - StickToBottomTolerance;
        if (atBottom)
        {
            Dispatcher.InvokeAsync(ChatScrollViewer.ScrollToEnd, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void OnChatInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            return;
        }

        e.Handled = true;
        if (_boundVm?.SendCommand.CanExecute(null) == true)
        {
            _boundVm.SendCommand.Execute(null);
        }
    }
}
