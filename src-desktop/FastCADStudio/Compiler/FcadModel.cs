using System.Text.Json;

namespace FastCADStudio.Compiler;

public readonly record struct Point2(double X, double Y)
{
    public static Point2 operator +(Point2 a, Point2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Point2 operator -(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);
    public static Point2 operator *(Point2 p, double s) => new(p.X * s, p.Y * s);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);
}

internal readonly record struct Affine(double A, double B, double C, double D, double X, double Y)
{
    public static Affine Identity => new(1, 0, 0, 1, 0, 0);
    public Point2 Vector(Point2 p) => new(A * p.X + C * p.Y, B * p.X + D * p.Y);
    public Point2 Apply(Point2 p) => Vector(p) + new Point2(X, Y);
    public Affine Then(Affine local)
    {
        var u = Vector(new(local.A, local.B));
        var v = Vector(new(local.C, local.D));
        var origin = Apply(new(local.X, local.Y));
        return new(u.X, u.Y, v.X, v.Y, origin.X, origin.Y);
    }
}

public sealed record FcadLayer(int Id, string Name, uint Color, bool Visible);
public sealed record FcadText(double X, double Y, double Height, double RotationRad, int LayerId, uint Color, string Text);
public sealed record FcadStats(int EntityCount, double ParseMs);
public readonly record struct FcadLine(Point2 Start, Point2 End, uint Rgba, uint Flags);
public readonly record struct FcadVertex(Point2 Point, uint Rgba, uint LayerId);

public sealed class FcadModel
{
    public List<FcadLayer> Layers { get; } = [];
    public List<FcadLine> Lines { get; } = [];
    public List<FcadVertex> Triangles { get; } = [];
    public List<FcadText> Texts { get; } = [];
    public int EntityCount { get; set; }
    public double ParseMs { get; set; }

    public static uint PackColor(byte r, byte g, byte b, byte a = 255) =>
        (uint)r | (uint)g << 8 | (uint)b << 16 | (uint)a << 24;

    public static uint PackFlags(int layer, int weightPx10 = 12, int style = 0) =>
        checked((ushort)layer) | (uint)Math.Clamp(weightPx10, 5, 255) << 16 | (uint)Math.Clamp(style, 0, 3) << 24;
}

public static class FcadWriter
{
    private const int HeaderSize = 64;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Write(string path, FcadModel model)
    {
        using var file = File.Create(path);
        Write(file, model);
    }

    public static void Write(Stream destination, FcadModel model)
    {
        if (model.Triangles.Count % 3 != 0)
            throw new ArgumentException("Triangle vertices must be grouped in triples.", nameof(model));

        double minX = double.PositiveInfinity, minY = minX, maxX = double.NegativeInfinity, maxY = maxX;
        void Include(Point2 p)
        {
            if (!p.IsFinite) throw new InvalidDataException("Drawing contains a non-finite coordinate.");
            minX = Math.Min(minX, p.X);
            maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }

        foreach (var line in model.Lines) { Include(line.Start); Include(line.End); }
        foreach (var vertex in model.Triangles) Include(vertex.Point);
        foreach (var label in model.Texts)
        {
            Include(new(label.X, label.Y));
            var rows = label.Text.Split('\n');
            var width = rows.Max(row => row.Length) * label.Height;
            var baseline = new Point2(Math.Cos(label.RotationRad), Math.Sin(label.RotationRad));
            var upward = new Point2(-baseline.Y, baseline.X);
            var bottom = new Point2(label.X, label.Y) - upward * ((rows.Length - 1) * label.Height * 1.2);
            var top = new Point2(label.X, label.Y) + upward * label.Height;
            Include(bottom);
            Include(bottom + baseline * width);
            Include(top);
            Include(top + baseline * width);
        }
        if (double.IsInfinity(minX)) minX = minY = maxX = maxY = 0;
        double originX = minX / 2 + maxX / 2, originY = minY / 2 + maxY / 2;

        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model.Layers,
            Texts = model.Texts.Select(text => text with { X = text.X - originX, Y = text.Y - originY }),
            Stats = new FcadStats(model.EntityCount, model.ParseMs)
        }, Json);
        uint lineOffset = checked((uint)((HeaderSize + metadata.Length + 3) & ~3));
        uint triOffset = checked(lineOffset + (uint)model.Lines.Count * 24);
        _ = checked(triOffset + (uint)model.Triangles.Count * 16);

        using var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("FCAD"u8);
        writer.Write(1u);
        writer.Write(originX);
        writer.Write(originY);
        writer.Write(Narrow(minX - originX));
        writer.Write(Narrow(minY - originY));
        writer.Write(Narrow(maxX - originX));
        writer.Write(Narrow(maxY - originY));
        writer.Write((uint)HeaderSize);
        writer.Write((uint)metadata.Length);
        writer.Write(lineOffset);
        writer.Write((uint)model.Lines.Count);
        writer.Write(triOffset);
        writer.Write((uint)model.Triangles.Count);
        writer.Write(metadata);
        for (int i = HeaderSize + metadata.Length; i < lineOffset; i++) writer.Write((byte)0);

        void WritePoint(Point2 p)
        {
            writer.Write(Narrow(p.X - originX));
            writer.Write(Narrow(p.Y - originY));
        }
        void WriteLine(FcadLine line)
        {
            WritePoint(line.Start);
            WritePoint(line.End);
            writer.Write(line.Rgba);
            writer.Write(line.Flags);
        }

        double span = Math.Max(maxX - minX, maxY - minY);
        if (model.Lines.Count > 50_000 && span > 0)
        {
            double t0 = Math.Pow(0.005 * span, 2);
            double t1 = Math.Pow(0.0005 * span, 2);
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (var line in model.Lines)
                {
                    double dx = line.End.X - line.Start.X;
                    double dy = line.End.Y - line.Start.Y;
                    double lenSq = dx * dx + dy * dy;
                    bool match = pass switch
                    {
                        0 => lenSq >= t0,
                        1 => lenSq >= t1 && lenSq < t0,
                        _ => lenSq < t1
                    };
                    if (match) WriteLine(line);
                }
            }
        }
        else
        {
            foreach (var line in model.Lines) WriteLine(line);
        }
        foreach (var vertex in model.Triangles)
        {
            WritePoint(vertex.Point);
            writer.Write(vertex.Rgba);
            writer.Write(vertex.LayerId);
        }
    }

    private static float Narrow(double value)
    {
        var converted = (float)value;
        return float.IsFinite(converted) ? converted : throw new InvalidDataException("Drawing exceeds FCAD coordinate range.");
    }
}
