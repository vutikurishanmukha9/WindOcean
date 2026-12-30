using System.Windows;

namespace Windocean;

internal static class TreemapLayout
{
    // Place descending weights in strips along the short edge, stopping when a new tile worsens the strip's shape.
    internal static Rect[] Squarify(IReadOnlyList<long> weights, Rect bounds)
    {
        var rectangles = new Rect[weights.Count];
        if (weights.Count == 0 || bounds.Width <= 0 || bounds.Height <= 0) return rectangles;

        var suffix = new double[weights.Count + 1];
        for (var index = weights.Count - 1; index >= 0; index--)
            suffix[index] = suffix[index + 1] + weights[index];
        for (var first = 0; first < weights.Count;)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) break;
            var remaining = suffix[first];
            var vertical = bounds.Width >= bounds.Height;
            var shortSide = vertical ? bounds.Height : bounds.Width;
            var stripScale = shortSide * shortSide * remaining / (bounds.Width * bounds.Height);
            double sum = weights[first];
            var end = first + 1;
            var worst = Aspect(sum, weights[first], weights[first], stripScale);
            while (end < weights.Count)
            {
                var next = Aspect(sum + weights[end], weights[first], weights[end], stripScale);
                if (next > worst) break;
                worst = next;
                sum += weights[end++];
            }

            var thickness = (vertical ? bounds.Width : bounds.Height) * (end == weights.Count ? 1 : sum / remaining);
            var position = vertical ? bounds.Top : bounds.Left;
            var edge = vertical ? bounds.Bottom : bounds.Right;
            for (var index = first; index < end; index++)
            {
                var length = index == end - 1 ? Math.Max(0, edge - position) : shortSide * weights[index] / sum;
                rectangles[index] = vertical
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

    private static double Aspect(double sum, double maximum, double minimum, double scale) =>
        Math.Max(scale * maximum / (sum * sum), sum * sum / (scale * minimum));
}
