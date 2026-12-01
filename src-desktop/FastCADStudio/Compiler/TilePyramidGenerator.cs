using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text.Json;

namespace FastCADStudio.Compiler;

public sealed record TileBuildResult(string TileMapUrl, int TileCount);

public sealed class TileMapManifest
{
    public int Version { get; init; } = 1;
    public string Title { get; init; } = "";
    public int TileSize { get; init; } = 256;
    public int RenderSize { get; init; } = 512;
    public int MinZoom { get; init; }
    public int MaxZoom { get; init; }
    public double OriginX { get; init; }
    public double OriginY { get; init; }
    public float[] Bbox { get; init; } = [0, 0, 0, 0];
    public double WorldMinX { get; init; }
    public double WorldMaxY { get; init; }
    public double WorldSize { get; init; }
    public string Format { get; init; } = "png";
    public string Background { get; init; } = "#111619";
    public int TileCount { get; init; }
    public string[] Tiles { get; init; } = [];
}

public static class TilePyramidGenerator
{
    private const int TileSize = 256;
    private const int RenderSize = 512;
    private const double PaddingFactor = 1.08;
    private static readonly Color BackgroundColor = Color.FromArgb(255, 17, 22, 25);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed class TileBucket
    {
        public List<int> Triangles { get; } = [];
        public List<int> Lines { get; } = [];
        public List<int> Texts { get; } = [];
    }

    public static TileMapManifest Generate(FcadBinaryData model, string outputDirectory, string title, int maxZoom = 4)
    {
        maxZoom = Math.Clamp(maxZoom, 1, 5);
        Directory.CreateDirectory(outputDirectory);
        var tilesRoot = Path.Combine(outputDirectory, "tiles");
        Directory.CreateDirectory(tilesRoot);

        double spanX = Math.Max(1e-3, (double)model.MaxX - model.MinX);
        double spanY = Math.Max(1e-3, (double)model.MaxY - model.MinY);
        double worldSize = Math.Max(spanX, spanY) * PaddingFactor;
        double centerX = ((double)model.MinX + model.MaxX) * 0.5;
        double centerY = ((double)model.MinY + model.MaxY) * 0.5;
        double worldMinX = centerX - worldSize * 0.5;
        double worldMaxY = centerY + worldSize * 0.5;

        var visibleLayers = new HashSet<int>();
        foreach (var layer in model.Layers)
            if (layer.Visible) visibleLayers.Add(layer.Id);

        var writtenKeys = new ConcurrentBag<(int Z, int X, int Y, string Key)>();

        for (int z = 0; z <= maxZoom; z++)
        {
            int grid = 1 << z;
            double tileWorld = worldSize / grid;
            var buckets = BucketZoomLevel(model, visibleLayers, worldMinX, worldMaxY, tileWorld, grid);
            if (buckets.Count == 0 && z == 0)
                buckets[(0, 0)] = new TileBucket();

            var zDir = Path.Combine(tilesRoot, z.ToString());
            foreach (var x in buckets.Keys.Select(k => k.X).Distinct())
                Directory.CreateDirectory(Path.Combine(zDir, x.ToString()));

            var tileParallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4) };
            Parallel.ForEach(buckets, tileParallel, entry =>
            {
                var ((tx, ty), bucket) = entry;
                string file = Path.Combine(zDir, tx.ToString(), $"{ty}.png");
                RenderTile(model, bucket, worldMinX + tx * tileWorld, worldMaxY - ty * tileWorld, tileWorld, file);
                writtenKeys.Add((z, tx, ty, $"{z}/{tx}/{ty}"));
            });
        }

        var sortedTiles = writtenKeys
            .OrderBy(t => t.Z)
            .ThenBy(t => t.X)
            .ThenBy(t => t.Y)
            .Select(t => t.Key)
            .ToArray();

        var manifest = new TileMapManifest
        {
            Version = 1,
            Title = title,
            TileSize = TileSize,
            RenderSize = RenderSize,
            MinZoom = 0,
            MaxZoom = maxZoom,
            OriginX = model.OriginX,
            OriginY = model.OriginY,
            Bbox = [model.MinX, model.MinY, model.MaxX, model.MaxY],
            WorldMinX = worldMinX,
            WorldMaxY = worldMaxY,
            WorldSize = worldSize,
            Format = "png",
            Background = "#111619",
            TileCount = sortedTiles.Length,
            Tiles = sortedTiles
        };

        File.WriteAllBytes(Path.Combine(outputDirectory, "tilemap.json"), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        return manifest;
    }

    private static Dictionary<(int X, int Y), TileBucket> BucketZoomLevel(
        FcadBinaryData model, HashSet<int> visibleLayers, double worldMinX, double worldMaxY, double tileWorld, int grid)
    {
        var buckets = new Dictionary<(int X, int Y), TileBucket>();
        double invTile = 1.0 / tileWorld;

        TileBucket GetBucket(int x, int y)
        {
            if (!buckets.TryGetValue((x, y), out var bucket))
            {
                bucket = new TileBucket();
                buckets[(x, y)] = bucket;
            }
            return bucket;
        }

        void AddRange(double minX, double minY, double maxX, double maxY, Action<TileBucket> append)
        {
            int x0 = Math.Clamp((int)Math.Floor((minX - worldMinX) * invTile), 0, grid - 1);
            int x1 = Math.Clamp((int)Math.Floor((maxX - worldMinX) * invTile), 0, grid - 1);
            int y0 = Math.Clamp((int)Math.Floor((worldMaxY - maxY) * invTile), 0, grid - 1);
            int y1 = Math.Clamp((int)Math.Floor((worldMaxY - minY) * invTile), 0, grid - 1);
            for (int ty = y0; ty <= y1; ty++)
                for (int tx = x0; tx <= x1; tx++)
                    append(GetBucket(tx, ty));
        }

        for (int i = 0; i < model.Triangles.Length; i += 3)
        {
            var a = model.Triangles[i];
            if (!visibleLayers.Contains((int)a.LayerId)) continue;
            var b = model.Triangles[i + 1];
            var c = model.Triangles[i + 2];
            double minX = Math.Min(a.X, Math.Min(b.X, c.X));
            double maxX = Math.Max(a.X, Math.Max(b.X, c.X));
            double minY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
            double maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            int idx = i;
            AddRange(minX, minY, maxX, maxY, bucket => bucket.Triangles.Add(idx));
        }

        double margin = tileWorld * (4.0 / RenderSize);
        for (int i = 0; i < model.Lines.Length; i++)
        {
            var line = model.Lines[i];
            if (!visibleLayers.Contains(line.LayerId)) continue;
            double minX = Math.Min(line.X1, line.X2) - margin;
            double maxX = Math.Max(line.X1, line.X2) + margin;
            double minY = Math.Min(line.Y1, line.Y2) - margin;
            double maxY = Math.Max(line.Y1, line.Y2) + margin;
            int idx = i;
            AddRange(minX, minY, maxX, maxY, bucket => bucket.Lines.Add(idx));
        }

        for (int i = 0; i < model.Texts.Count; i++)
        {
            var text = model.Texts[i];
            if (!visibleLayers.Contains(text.LayerId)) continue;
            double pxHeight = text.Height / tileWorld * RenderSize;
            if (pxHeight < 3.0) continue;
            var rows = text.Text.Split('\n');
            double width = Math.Max(1, rows.Max(r => r.Length)) * text.Height * 1.1;
            double radius = Math.Sqrt(width * width + Math.Pow(rows.Length * text.Height * 1.3, 2));
            int idx = i;
            AddRange(text.X - radius, text.Y - radius, text.X + radius, text.Y + radius, bucket => bucket.Texts.Add(idx));
        }

        return buckets;
    }

    private static void RenderTile(FcadBinaryData model, TileBucket bucket,
        double tileMinX, double tileMaxY, double tileWorld, string outputPath)
    {
        using var bitmap = new Bitmap(RenderSize, RenderSize, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(BackgroundColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float scale = (float)(RenderSize / tileWorld);
        float ToPxX(double wx) => (float)((wx - tileMinX) * scale);
        float ToPxY(double wy) => (float)((tileMaxY - wy) * scale);

        var triPts = new PointF[3];
        uint lastBrushRgba = 0;
        SolidBrush? brush = null;
        try
        {
            foreach (int triIdx in bucket.Triangles)
            {
                var a = model.Triangles[triIdx];
                var b = model.Triangles[triIdx + 1];
                var c = model.Triangles[triIdx + 2];
                if (brush is null || lastBrushRgba != a.Rgba)
                {
                    brush?.Dispose();
                    brush = new SolidBrush(UnpackColor(a.Rgba));
                    lastBrushRgba = a.Rgba;
                }
                triPts[0] = new(ToPxX(a.X), ToPxY(a.Y));
                triPts[1] = new(ToPxX(b.X), ToPxY(b.Y));
                triPts[2] = new(ToPxX(c.X), ToPxY(c.Y));
                g.FillPolygon(brush, triPts);
            }
        }
        finally { brush?.Dispose(); }

        uint lastPenKeyRgba = 0;
        float lastPenWidth = -1;
        int lastPenStyle = -1;
        Pen? pen = null;
        bool skipTiny = bucket.Lines.Count > 50_000;
        try
        {
            foreach (int lineIdx in bucket.Lines)
            {
                var line = model.Lines[lineIdx];
                float x1 = ToPxX(line.X1), y1 = ToPxY(line.Y1);
                float x2 = ToPxX(line.X2), y2 = ToPxY(line.Y2);
                float dx = x2 - x1, dy = y2 - y1;
                float lenSq = dx * dx + dy * dy;
                if (skipTiny && lenSq < 0.12f) continue;

                float width = Math.Clamp(line.WeightPx10 * 0.1f * (RenderSize / (float)TileSize), 1.0f, 16.0f);
                int style = line.Style;

                if (pen is null || lastPenKeyRgba != line.Rgba || Math.Abs(lastPenWidth - width) > 0.01f || lastPenStyle != style)
                {
                    pen?.Dispose();
                    pen = new Pen(UnpackColor(line.Rgba), width)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                    pen.DashStyle = style switch
                    {
                        1 => DashStyle.Dash,
                        2 => DashStyle.DashDot,
                        3 => DashStyle.Dot,
                        _ => DashStyle.Solid
                    };
                    lastPenKeyRgba = line.Rgba;
                    lastPenWidth = width;
                    lastPenStyle = style;
                }

                if (lenSq < 0.04f)
                    g.DrawLine(pen, x1, y1, x1 + 0.5f, y1);
                else
                    g.DrawLine(pen, x1, y1, x2, y2);
            }
        }
        finally { pen?.Dispose(); }

        if (bucket.Texts.Count > 0)
        {
            using var format = new StringFormat(StringFormatFlags.NoClip) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near };
            using var fontFamily = CreateFontFamily();
            foreach (int textIdx in bucket.Texts)
            {
                var label = model.Texts[textIdx];
                float em = (float)(label.Height * scale);
                if (em < 3.0f) continue;
                float px = ToPxX(label.X), py = ToPxY(label.Y);
                var state = g.Save();
                g.TranslateTransform(px, py);
                if (Math.Abs(label.RotationRad) > 1e-6)
                    g.RotateTransform((float)(-label.RotationRad * 180.0 / Math.PI));
                using var font = new Font(fontFamily, em, FontStyle.Regular, GraphicsUnit.Pixel);
                using var textBrush = new SolidBrush(UnpackColor(label.Color));
                var rows = label.Text.Split('\n');
                for (int r = 0; r < rows.Length; r++)
                    g.DrawString(rows[r], font, textBrush, 0, (r - 0.85f) * em * 1.2f, format);
                g.Restore(state);
            }
        }

        bitmap.Save(outputPath, ImageFormat.Png);
    }

    private static FontFamily CreateFontFamily()
    {
        try { return new FontFamily("Microsoft YaHei"); }
        catch { return new FontFamily(FontFamily.GenericSansSerif.Name); }
    }

    private static Color UnpackColor(uint rgba) => Color.FromArgb(
        (int)((rgba >> 24) & 0xFF),
        (int)(rgba & 0xFF),
        (int)((rgba >> 8) & 0xFF),
        (int)((rgba >> 16) & 0xFF));
}
