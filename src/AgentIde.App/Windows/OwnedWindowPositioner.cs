using System.Windows;
using System.Windows.Media;

namespace AgentIde.App.Windows;

internal static class OwnedWindowPositioner
{
    public static Rect GetOwnerBoundsInDips(Window owner)
    {
        try
        {
            var topLeftPx = owner.PointToScreen(new Point(0, 0));
            var source = PresentationSource.FromVisual(owner);
            var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeftDip = transform.Transform(topLeftPx);
            return new Rect(topLeftDip.X, topLeftDip.Y, owner.ActualWidth, owner.ActualHeight);
        }
        catch
        {
            return new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
        }
    }

    public static void MatchOwnerBounds(Window modal, Window owner)
    {
        var bounds = GetOwnerBoundsInDips(owner);
        modal.WindowStartupLocation = WindowStartupLocation.Manual;
        modal.Left = bounds.Left;
        modal.Top = bounds.Top;
        modal.Width = Math.Max(360, bounds.Width);
        modal.Height = Math.Max(280, bounds.Height);
    }

    public static void AnchorBottomRight(Window floating, Window owner, double rightMargin = 20, double bottomMargin = 40)
    {
        var bounds = GetOwnerBoundsInDips(owner);
        var width = floating.ActualWidth > 0 ? floating.ActualWidth : floating.Width;
        var height = floating.ActualHeight > 0 ? floating.ActualHeight : floating.Height;
        if (double.IsNaN(width) || width <= 0)
        {
            width = 400;
        }

        if (double.IsNaN(height) || height <= 0)
        {
            height = 170;
        }

        floating.Left = bounds.Right - width - rightMargin;
        floating.Top = bounds.Bottom - height - bottomMargin;
    }
}
