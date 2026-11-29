namespace XASweep.App;

public sealed record MapRectangle(int Index, double X, double Y, double Width, double Height);

public static class TreemapLayout
{
    public static IReadOnlyList<MapRectangle> Arrange(IReadOnlyList<long> weights, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return [];
        var positive = weights.Select((weight, index) => (Weight: (double)Math.Max(0, weight), Index: index)).Where(p => p.Weight > 0).ToArray();
        var result = new List<MapRectangle>();
        void Split(int start, int count, double x, double y, double w, double h)
        {
            if (count == 0) return;
            if (count == 1) { result.Add(new(positive[start].Index, x, y, w, h)); return; }
            var total = 0d;
            for (var i = start; i < start + count; i++) total += positive[i].Weight;
            var sum = positive[start].Weight;
            var boundary = start + 1;
            while (boundary < start + count - 1 && Math.Abs(sum + positive[boundary].Weight - total / 2) < Math.Abs(sum - total / 2)) sum += positive[boundary++].Weight;
            var fraction = sum / total;
            if (w >= h)
            {
                Split(start, boundary - start, x, y, w * fraction, h);
                Split(boundary, start + count - boundary, x + w * fraction, y, w * (1 - fraction), h);
            }
            else
            {
                Split(start, boundary - start, x, y, w, h * fraction);
                Split(boundary, start + count - boundary, x, y + h * fraction, w, h * (1 - fraction));
            }
        }
        Split(0, positive.Length, 0, 0, width, height);
        return result;
    }
}
