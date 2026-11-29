using XASweep.App;
using Xunit;

namespace XASweep.Tests;

public class TreemapTests
{
    [Fact]
    public void RectanglesAreProportionalBoundedAndNonoverlapping()
    {
        long[] weights = [9000, 7000, 2300, 1200, 800, 100, 5, 0];
        var boxes = TreemapLayout.Arrange(weights, 1000, 600);
        Assert.Equal(7, boxes.Count);
        Assert.Equal(600000, boxes.Sum(b => b.Width * b.Height), 5);
        foreach (var box in boxes)
        {
            Assert.InRange(box.X, 0, 1000); Assert.InRange(box.Y, 0, 600);
            Assert.InRange(box.X + box.Width, 0, 1000.000001); Assert.InRange(box.Y + box.Height, 0, 600.000001);
            Assert.Equal(weights[box.Index] / (double)weights.Sum(), box.Width * box.Height / 600000, 8);
            foreach (var other in boxes.Where(o => o.Index > box.Index))
                Assert.True(Math.Min(box.X + box.Width, other.X + other.Width) - Math.Max(box.X, other.X) < .000001 || Math.Min(box.Y + box.Height, other.Y + other.Height) - Math.Max(box.Y, other.Y) < .000001);
        }
    }

    [Fact]
    public void EmptyAndInvalidLayoutsStayEmpty()
    {
        Assert.Empty(TreemapLayout.Arrange([0, -1], 100, 100));
        Assert.Empty(TreemapLayout.Arrange([100], double.NaN, 100));
        Assert.Empty(TreemapLayout.Arrange([100], 100, 0));
        Assert.Single(TreemapLayout.Arrange([long.MaxValue], 300, 200));
    }
}
