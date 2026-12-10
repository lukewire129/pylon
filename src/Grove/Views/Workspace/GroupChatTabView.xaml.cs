using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Views.Workspace;

public partial class GroupChatTabView : UserControl
{
    private GroupChatTabViewModel? _boundVm;

    public GroupChatTabView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.Messages.CollectionChanged -= OnMessagesChanged;
        }

        _boundVm = e.NewValue as GroupChatTabViewModel;
        if (_boundVm is not null)
        {
            _boundVm.Messages.CollectionChanged += OnMessagesChanged;
            ChatScrollViewer.ScrollToEnd();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.Messages.CollectionChanged -= OnMessagesChanged;
            _boundVm = null;
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() => ChatScrollViewer.ScrollToEnd());
    }

    private void OnChatInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            if (_boundVm?.SendCommand.CanExecute(null) == true)
            {
                _boundVm.SendCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
