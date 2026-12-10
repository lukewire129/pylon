using System.Windows;
using System.Windows.Controls;

namespace Grove.Views.Workspace;

public partial class GitHistoryTabView : UserControl
{
    private bool _messageWidthChangedByUser;

    public GitHistoryTabView()
    {
        InitializeComponent();
        // A message column the user resized keeps its width; until then it takes the room the others leave.
        var descriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(GridViewColumn.WidthProperty, typeof(GridViewColumn));
        descriptor.AddValueChanged(MessageColumn, (_, _) =>
        {
            if (!_fittingMessageColumn)
            {
                _messageWidthChangedByUser = true;
            }
        });
    }

    private bool _fittingMessageColumn;

    private void OnCommitListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_messageWidthChangedByUser || !e.WidthChanged)
        {
            return;
        }

        var others = RefsColumn.ActualWidth + AuthorColumn.ActualWidth + DateColumn.ActualWidth + HashColumn.ActualWidth;
        const double scrollbarAllowance = 14;
        _fittingMessageColumn = true;
        MessageColumn.Width = Math.Max(200, CommitList.ActualWidth - others - scrollbarAllowance);
        _fittingMessageColumn = false;
    }
}
