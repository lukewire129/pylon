using System.Windows;
using System.Windows.Controls;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Inspector;

namespace AgentIde.App.Views.Inspector;

public partial class RightInspectorView : UserControl
{
    public RightInspectorView()
    {
        InitializeComponent();
    }

    private void OnFileTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        if (e.NewValue is FileTreeNode { IsDirectory: false } fileNode)
        {
            vm.OpenFileNodeCommand.Execute(fileNode);
        }
    }

    private void OnHarnessTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        if (e.NewValue is HarnessTreeNode harnessNode)
        {
            _ = vm.HandleHarnessTreeNodeSelectedAsync(harnessNode);
        }
    }
}
