using System.Windows;
using PokerAssistant.Config;

namespace PokerAssistant.UI;

public static class RegionGeometry
{
    public static bool TryNormalize(Rect selection, Rect target, out RectF region)
    {
        region = RectF.Zero;
        if (target.IsEmpty || selection.IsEmpty || !Finite(target) || !Finite(selection) || target.Width <= 0 || target.Height <= 0) return false;
        selection.Intersect(target);
        if (selection.IsEmpty || selection.Width < 10 || selection.Height < 10) return false;
        region = new RectF((float)((selection.Left - target.Left) / target.Width),
            (float)((selection.Top - target.Top) / target.Height),
            (float)(selection.Width / target.Width), (float)(selection.Height / target.Height));
        return true;
    }

    private static bool Finite(Rect rectangle) => double.IsFinite(rectangle.X) && double.IsFinite(rectangle.Y) &&
        double.IsFinite(rectangle.Width) && double.IsFinite(rectangle.Height);
}
