using System.Windows;

namespace Windocean;

internal static class TreemapLayout
{
    // Place descending weights in strips along the short edge, stopping when a new tile worsens the strip's shape.
    internal static Rect[] Squarify(IReadOnlyList<long> weights, Rect bounds)
    {
        var rectangles = new Rect[weights.Count];
        if (!IsDrawable(bounds)) return rectangles;

        var positive = Enumerable.Range(0, weights.Count).Where(index => weights[index] > 0).ToArray();
        var suffix = new double[positive.Length + 1];
        for (var index = positive.Length - 1; index >= 0; index--)
            suffix[index] = suffix[index + 1] + weights[positive[index]];
        for (var first = 0; first < positive.Length;)
        {
            if (!IsDrawable(bounds)) break;
            var remaining = suffix[first];
            var vertical = bounds.Width >= bounds.Height;
            var shortSide = vertical ? bounds.Height : bounds.Width;
            var longSide = vertical ? bounds.Width : bounds.Height;
            var stripScale = shortSide / longSide * remaining;
            double maximum = weights[positive[first]];
            var sum = maximum;
            var end = first + 1;
            var worst = Aspect(sum, maximum, maximum, stripScale);
            while (end < positive.Length)
            {
                var weight = weights[positive[end]];
                var next = Aspect(sum + weight, maximum, weight, stripScale);
                if (next > worst) break;
                worst = next;
                sum += weight;
                end++;
            }

            var thickness = longSide * (end == positive.Length ? 1 : Math.Min(1, sum / remaining));
            var position = vertical ? bounds.Top : bounds.Left;
            var edge = vertical ? bounds.Bottom : bounds.Right;
            for (var index = first; index < end; index++)
            {
                var available = Math.Max(0, edge - position);
                var length = index == end - 1 ? available : Math.Min(available, shortSide * (weights[positive[index]] / sum));
                rectangles[positive[index]] = vertical
                    ? new(bounds.Left, position, thickness, length)
                    : new(position, bounds.Top, length, thickness);
                position += length;
            }
            bounds = vertical
                ? new(bounds.Left + thickness, bounds.Top, Math.Max(0, bounds.Width - thickness), bounds.Height)
                : new(bounds.Left, bounds.Top + thickness, bounds.Width, Math.Max(0, bounds.Height - thickness));
            first = end;
        }
        return rectangles;
    }

    internal static bool IsDrawable(Rect bounds) => bounds.Width > 0 && bounds.Height > 0 &&
        double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top) && double.IsFinite(bounds.Right) && double.IsFinite(bounds.Bottom);

    private static double Aspect(double sum, double maximum, double minimum, double scale) => scale > 0
        ? Math.Max(scale * maximum / (sum * sum), sum * sum / (scale * minimum))
        : double.PositiveInfinity;
}
