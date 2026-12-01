using System.Diagnostics;

namespace FastCADStudio.Compiler;

public static class BenchmarkGenerator
{
    public const int DefaultLineCount = 200_000;

    public static FcadModel Create(int lineCount = DefaultLineCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lineCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lineCount, 2_000_000);
        var timer = Stopwatch.StartNew();
        var model = new FcadModel { EntityCount = lineCount };
        model.Lines.EnsureCapacity(lineCount);
        model.Layers.AddRange([
            new(0, "Structure", 0xffdfbd76, true),
            new(1, "Contours", 0xffe7c795, true),
            new(2, "Utilities", 0xff92b3ef, true),
            new(3, "Survey", 0xffabd08f, true)
        ]);

        int segments = Math.Min(320, Math.Max(12, (int)Math.Sqrt(lineCount)));
        for (int i = 0; i < lineCount; i++)
        {
            int ring = i / segments;
            int segment = i % segments;
            int layer = (ring % 13) switch { 0 => 2, 1 => 3, 2 => 1, _ => 0 };
            double pitch = 0.45 + ring * 0.48;
            double phase = ring * 0.006;
            Point2 Sample(int part)
            {
                double angle = Math.Tau * part / segments;
                double radius = pitch * (1 + 0.18 * Math.Sin(3 * angle + phase) + 0.1 * Math.Cos(5 * angle - phase));
                return new(Math.Cos(angle) * radius, Math.Sin(angle) * radius);
            }
            model.Lines.Add(new(Sample(segment), Sample(segment + 1), model.Layers[layer].Color,
                FcadModel.PackFlags(layer, layer == 0 ? 8 : 12, layer)));
        }

        model.ParseMs = timer.Elapsed.TotalMilliseconds;
        return model;
    }
}
