using System.Windows;
using System.Windows.Controls;

namespace AgentIde.App.Views.Workspace;

public partial class WorkflowProcessTabView : UserControl
{
    private const double CompactBreakpointWidth = 760.0;
    private bool? _isCompactLayout;

    public WorkflowProcessTabView()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyResponsiveLayout(ActualWidth);
        SizeChanged += (_, e) => ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var isCompact = width < CompactBreakpointWidth;
        if (_isCompactLayout == isCompact)
        {
            return;
        }

        _isCompactLayout = isCompact;

        if (isCompact)
        {
            HeaderBorder.Padding = new Thickness(12, 10, 12, 10);
            FlowMapBorder.Padding = new Thickness(12, 10, 12, 10);
            BodyGrid.Margin = new Thickness(12, 10, 12, 10);

            HeaderActionsCol.Width = new GridLength(0);
            Grid.SetRow(HeaderActionsPanel, 1);
            Grid.SetColumn(HeaderActionsPanel, 0);
            HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            HeaderActionsPanel.Margin = new Thickness(0, 8, 0, 0);

            BodyLeftCol.Width = new GridLength(1, GridUnitType.Star);
            BodyGapCol.Width = new GridLength(0);
            BodyRightCol.Width = new GridLength(0);

            BodyTopRow.Height = new GridLength(1, GridUnitType.Star);
            BodyRowGap.Height = new GridLength(10);
            BodyBottomRow.Height = new GridLength(1.15, GridUnitType.Star);

            Grid.SetRow(DetailEditorPane, 2);
            Grid.SetColumn(DetailEditorPane, 0);
            return;
        }

        HeaderBorder.Padding = new Thickness(20, 12, 20, 12);
        FlowMapBorder.Padding = new Thickness(20, 12, 20, 12);
        BodyGrid.Margin = new Thickness(20, 16, 20, 16);

        HeaderActionsCol.Width = GridLength.Auto;
        Grid.SetRow(HeaderActionsPanel, 0);
        Grid.SetColumn(HeaderActionsPanel, 1);
        HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
        HeaderActionsPanel.Margin = new Thickness(12, 0, 0, 0);

        BodyLeftCol.Width = new GridLength(1.25, GridUnitType.Star);
        BodyGapCol.Width = new GridLength(16);
        BodyRightCol.Width = new GridLength(1, GridUnitType.Star);

        BodyTopRow.Height = new GridLength(1, GridUnitType.Star);
        BodyRowGap.Height = new GridLength(0);
        BodyBottomRow.Height = new GridLength(0);

        Grid.SetRow(DetailEditorPane, 0);
        Grid.SetColumn(DetailEditorPane, 2);
    }
}
