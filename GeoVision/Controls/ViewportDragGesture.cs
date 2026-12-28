using System.Windows;

namespace GeoVision.Controls;

/// <summary>Distinguishes a click from a drag without depending on mouse hardware.</summary>
public sealed class ViewportDragGesture(Point start, double horizontalOffset, double verticalOffset,
    double horizontalThreshold, double verticalThreshold)
{
    public bool HasDragged { get; private set; }
    public (double Horizontal, double Vertical) Move(Point position)
    {
        double dx = position.X - start.X, dy = position.Y - start.Y;
        if (Math.Abs(dx) >= Math.Max(1, horizontalThreshold) || Math.Abs(dy) >= Math.Max(1, verticalThreshold))
            HasDragged = true;
        // Always measure from mouse-down. Incremental offsets lose fast events
        // because ScrollViewer applies its offset updates asynchronously.
        return HasDragged ? (horizontalOffset - dx, verticalOffset - dy) : (horizontalOffset, verticalOffset);
    }
}
