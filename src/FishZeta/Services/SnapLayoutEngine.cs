namespace FishZeta.Services;

public readonly record struct RectBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public static class SnapLayoutEngine
{
    public const double DefaultGap = 12;

    public static RectBox SnapMove(
        RectBox moving,
        IReadOnlyList<RectBox> siblings,
        RectBox workArea,
        int gridSize,
        int edgeThreshold)
    {
        var x = moving.X;
        var y = moving.Y;
        var snappedX = false;
        var snappedY = false;

        if (edgeThreshold > 0)
        {
            // Try snapping X against work area and sibling fences
            var bestDx = (double)edgeThreshold + 1;
            var candidateX = x;

            void TryX(double targetX)
            {
                var d = Math.Abs(x - targetX);
                if (d <= edgeThreshold && d < bestDx)
                {
                    bestDx = d;
                    candidateX = targetX;
                    snappedX = true;
                }
            }

            TryX(workArea.X);
            TryX(workArea.Right - moving.Width);

            foreach (var s in siblings)
            {
                TryX(s.X);                                // Align left edges
                TryX(s.Right - moving.Width);             // Align right edges
                TryX(s.Right);                            // Flush right of sibling
                TryX(s.Right + DefaultGap);               // Spaced right of sibling
                TryX(s.X - moving.Width);                 // Flush left of sibling
                TryX(s.X - moving.Width - DefaultGap);    // Spaced left of sibling
            }

            if (snappedX)
                x = candidateX;

            // Try snapping Y against work area and sibling fences
            var bestDy = (double)edgeThreshold + 1;
            var candidateY = y;

            void TryY(double targetY)
            {
                var d = Math.Abs(y - targetY);
                if (d <= edgeThreshold && d < bestDy)
                {
                    bestDy = d;
                    candidateY = targetY;
                    snappedY = true;
                }
            }

            TryY(workArea.Y);
            TryY(workArea.Bottom - moving.Height);

            foreach (var s in siblings)
            {
                TryY(s.Y);                                // Align top edges
                TryY(s.Bottom - moving.Height);           // Align bottom edges
                TryY(s.Bottom);                           // Flush below sibling
                TryY(s.Bottom + DefaultGap);              // Spaced below sibling
                TryY(s.Y - moving.Height);                // Flush above sibling
                TryY(s.Y - moving.Height - DefaultGap);   // Spaced above sibling
            }

            if (snappedY)
                y = candidateY;
        }

        if (gridSize > 1)
        {
            if (!snappedX)
                x = Math.Round(x / gridSize) * gridSize;
            if (!snappedY)
                y = Math.Round(y / gridSize) * gridSize;
        }

        // Clamp within workArea so fence remains accessible
        var maxX = Math.Max(workArea.X, workArea.Right - moving.Width);
        var maxY = Math.Max(workArea.Y, workArea.Bottom - Math.Min(moving.Height, 48));

        x = Math.Clamp(x, workArea.X, maxX);
        y = Math.Clamp(y, workArea.Y, maxY);

        return new RectBox(x, y, moving.Width, moving.Height);
    }

    public static RectBox SnapResize(
        RectBox resized,
        double minWidth,
        double minHeight,
        RectBox workArea,
        int gridSize)
    {
        var w = Math.Max(minWidth, resized.Width);
        var h = Math.Max(minHeight, resized.Height);

        if (gridSize > 1)
        {
            w = Math.Max(minWidth, Math.Round(w / gridSize) * gridSize);
            h = Math.Max(minHeight, Math.Round(h / gridSize) * gridSize);
        }

        var maxW = Math.Max(minWidth, workArea.Right - resized.X);
        var maxH = Math.Max(minHeight, workArea.Bottom - resized.Y);

        w = Math.Min(w, maxW);
        h = Math.Min(h, maxH);

        return new RectBox(resized.X, resized.Y, w, h);
    }

    public static RectBox SnapResizeLeft(
        RectBox original,
        double horizontalChange,
        double minWidth,
        RectBox workArea,
        int gridSize)
    {
        var rightEdge = original.Right;
        var maxLeft = rightEdge - minWidth;
        var proposedLeft = original.X + horizontalChange;

        if (gridSize > 1)
            proposedLeft = Math.Round(proposedLeft / gridSize) * gridSize;

        var clampedLeft = Math.Clamp(proposedLeft, workArea.X, Math.Max(workArea.X, maxLeft));
        var newWidth = Math.Max(minWidth, rightEdge - clampedLeft);
        clampedLeft = rightEdge - newWidth;

        return new RectBox(clampedLeft, original.Y, newWidth, original.Height);
    }

    public static RectBox ClampToVisibleBounds(RectBox box, IReadOnlyList<RectBox> monitorWorkAreas)
    {
        if (monitorWorkAreas.Count == 0)
            return box;

        foreach (var wa in monitorWorkAreas)
        {
            var overlapW = Math.Min(box.Right, wa.Right) - Math.Max(box.X, wa.X);
            var overlapH = Math.Min(box.Bottom, wa.Bottom) - Math.Max(box.Y, wa.Y);
            if (overlapW >= 40 && overlapH >= 24 && box.Y >= wa.Y - 8)
                return box;
        }

        var centerX = box.X + box.Width / 2;
        var centerY = box.Y + box.Height / 2;
        var nearest = monitorWorkAreas[0];
        var bestDistSq = double.MaxValue;
        for (var i = 0; i < monitorWorkAreas.Count; i++)
        {
            var wa = monitorWorkAreas[i];
            var cx = Math.Clamp(centerX, wa.X, wa.Right);
            var cy = Math.Clamp(centerY, wa.Y, wa.Bottom);
            var dx = centerX - cx;
            var dy = centerY - cy;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                nearest = wa;
            }
        }

        var width = Math.Min(box.Width, nearest.Width);
        var height = Math.Min(box.Height, nearest.Height);
        var x = Math.Clamp(box.X, nearest.X, Math.Max(nearest.X, nearest.Right - width));
        var y = Math.Clamp(box.Y, nearest.Y, Math.Max(nearest.Y, nearest.Bottom - Math.Min(height, 48)));

        return new RectBox(x, y, width, height);
    }

    public static Models.EdgeDockSide DetectDockEdge(RectBox box, RectBox workArea, double threshold = 10.0)
    {
        var distLeft = Math.Abs(box.X - workArea.X);
        var distRight = Math.Abs(box.Right - workArea.Right);
        var distTop = Math.Abs(box.Y - workArea.Y);

        var minDist = Math.Min(distLeft, Math.Min(distRight, distTop));
        if (minDist > threshold)
            return Models.EdgeDockSide.None;

        if (distLeft <= distRight && distLeft <= distTop)
            return Models.EdgeDockSide.Left;
        if (distRight <= distTop)
            return Models.EdgeDockSide.Right;
        return Models.EdgeDockSide.Top;
    }
}
