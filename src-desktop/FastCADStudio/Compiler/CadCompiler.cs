using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using CSMath;
using EarcutDotNet;
using CadColor = ACadSharp.Color;

namespace FastCADStudio.Compiler;

public sealed partial class CadCompiler(string? odaExecutable = null)
{
    private const int MaxInsertDepth = 64;
    private const int CircleSteps = 64;
    private const uint White = 0xffffffff;

    public FcadModel Compile(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var timer = Stopwatch.StartNew();
        CadDocument document;
        try
        {
            document = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".dxf" => DxfReader.Read(path),
                ".dwg" => ReadDwgWithRecovery(path),
                _ => throw new NotSupportedException("请选择 DWG 或 DXF 格式的 CAD 图纸。")
            };
        }
        catch (Exception nativeError) when (nativeError is not OutOfMemoryException
            && !string.IsNullOrWhiteSpace(odaExecutable)
            && Path.GetExtension(path).Equals(".dwg", StringComparison.OrdinalIgnoreCase))
        {
            try { document = ConvertWithOda(path, odaExecutable); }
            catch (Exception odaError)
            {
                throw new InvalidDataException(
                    $"原生读取 DWG 失败：{nativeError.Message}；ODA 转换也失败：{odaError.Message}", odaError);
            }
        }

        var model = new Extraction().Run(document);
        model.ParseMs = timer.Elapsed.TotalMilliseconds;
        return model;
    }

    private static CadDocument ReadDwgWithRecovery(string path)
    {
        try
        {
            return DwgReader.Read(path);
        }
        catch (Exception firstError) when (firstError is not OutOfMemoryException)
        {
            using var reader = new DwgReader(path);
            reader.Configuration.Failsafe = true;
            try
            {
                return reader.Read();
            }
            catch (ArgumentException)
            {
                var recovered = TryRecoverDocumentBuilder(reader);
                if (recovered is not null && (recovered.Entities.Count > 0 || recovered.BlockRecords.Count > 0))
                    return recovered;
                throw;
            }
        }
    }

    private static CadDocument? TryRecoverDocumentBuilder(DwgReader reader)
    {
        var builder = typeof(DwgReader).GetField("_builder", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(reader);
        if (builder is null) return null;

        var builderType = builder.GetType();
        if (builderType.GetProperty("DocumentToBuild")?.GetValue(builder) is not CadDocument document)
            return null;

        if (builderType.GetProperty("BlockRecordTemplates")?.GetValue(builder) is IEnumerable blockTemplates)
        {
            foreach (var template in blockTemplates)
            {
                var buildMethod = template?.GetType().GetMethod("build", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (buildMethod is null) continue;
                try { buildMethod.Invoke(template, [builder]); }
                catch { }
            }
        }

        var cadEntityTemplateType = typeof(DwgReader).Assembly.GetType("ACadSharp.IO.Templates.CadEntityTemplate");
        var templatesMap = builderType.BaseType?.GetField("templatesMap", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(builder) as IDictionary;
        if (cadEntityTemplateType is not null && templatesMap is not null)
        {
            foreach (DictionaryEntry entry in templatesMap)
            {
                var template = entry.Value;
                if (template is null) continue;
                var type = template.GetType();
                if (type != cadEntityTemplateType && !type.IsSubclassOf(cadEntityTemplateType)) continue;
                var buildMethod = type.GetMethod("build", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (buildMethod is null) continue;
                try { buildMethod.Invoke(template, [builder]); }
                catch { }
            }
        }

        if (builderType.GetProperty("ModelSpaceEntities")?.GetValue(builder) is IEnumerable<Entity> modelSpaceEntities)
        {
            foreach (var entity in modelSpaceEntities)
            {
                if (entity.Owner is null)
                {
                    try { document.Entities.Add(entity); }
                    catch { }
                }
            }
        }

        return document;
    }

    private static CadDocument ConvertWithOda(string source, string executable)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("未找到 ODA File Converter 可执行文件。", executable);
        var root = Directory.CreateTempSubdirectory("fastcad-oda-");
        try
        {
            var input = root.CreateSubdirectory("input");
            var output = root.CreateSubdirectory("output");
            File.Copy(source, Path.Combine(input.FullName, "drawing.dwg"));
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var arg in new[] { input.FullName, output.FullName, "ACAD2018", "DXF", "0", "1", "drawing.dwg" })
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start) ?? throw new IOException("无法启动 ODA File Converter 进程。");
            if (!process.WaitForExit(120_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException("ODA File Converter 转换超时。");
            }

            var result = Path.Combine(output.FullName, "drawing.dxf");
            if (process.ExitCode != 0 || !File.Exists(result))
                throw new IOException($"ODA File Converter 退出码为 {process.ExitCode}，未生成 DXF 文件。");
            return DxfReader.Read(result);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class Extraction
    {
        private readonly FcadModel _model = new();
        private readonly Dictionary<string, int> _layerIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<BlockRecord> _activeBlocks = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<LineType, int> _styles = new(ReferenceEqualityComparer.Instance);

        private readonly record struct Appearance(Layer Layer, int Id, uint Color, LineType LineType, LineWeightType Weight, uint Flags);

        public FcadModel Run(CadDocument document)
        {
            AddLayer(document.Layers.FirstOrDefault(layer => layer.Name == "0") ?? Layer.Default);
            foreach (var layer in document.Layers) AddLayer(layer);
            foreach (var entity in document.Entities) Extract(entity, Affine.Identity, null, 0);
            return _model;
        }

        private int AddLayer(Layer layer)
        {
            if (_layerIds.TryGetValue(layer.Name, out int id)) return id;
            id = _layerIds.Count;
            if (id > ushort.MaxValue) throw new InvalidDataException("FCAD supports at most 65,536 layers.");
            _layerIds.Add(layer.Name, id);
            _model.Layers.Add(new(id, layer.Name, ResolveColor(layer.Color), layer.IsOn && !layer.Flags.HasFlag(LayerFlags.Frozen)));
            return id;
        }

        private Appearance Resolve(Entity entity, Appearance? parent)
        {
            var layer = entity.Layer.Name == "0" && parent.HasValue ? parent.Value.Layer : entity.Layer;
            var color = entity.Color.IsByLayer ? ResolveColor(layer.Color)
                : entity.Color.IsByBlock ? parent?.Color ?? White : ResolveColor(entity.Color);
            var lineType = entity.LineType.Name.ToUpperInvariant() switch
            {
                "BYLAYER" => layer.LineType,
                "BYBLOCK" => parent?.LineType ?? LineType.Continuous,
                _ => entity.LineType
            };
            var weight = entity.LineWeight switch
            {
                LineWeightType.ByLayer => layer.LineWeight,
                LineWeightType.ByBlock => parent?.Weight ?? LineWeightType.Default,
                _ => entity.LineWeight
            };
            if (!_styles.TryGetValue(lineType, out int style))
                _styles[lineType] = style = Style(lineType);
            int id = AddLayer(layer);
            int weightPx10 = (int)weight < 0 ? 12 : (int)Math.Round((int)weight * 96d / 254);
            return new(layer, id, color, lineType, weight, FcadModel.PackFlags(id, weightPx10, style));
        }

        private void Extract(Entity entity, Affine transform, Appearance? parent, int depth)
        {
            _model.EntityCount++;
            if (entity.IsInvisible) return;
            var appearance = Resolve(entity, parent);
            int circleSteps = depth == 0 ? CircleSteps : 16;
            switch (entity)
            {
                case Insert insert:
                    ExtractInsert(insert, transform, appearance, depth);
                    break;
                case Line line:
                    AddLine(P(line.StartPoint), P(line.EndPoint), transform, appearance);
                    break;
                case LwPolyline lightweight:
                    AddPolyline(lightweight.Vertices.Select(v => (P(v.Location), v.Bulge)), lightweight.IsClosed,
                        transform.Then(Ocs(lightweight.Normal, lightweight.Elevation)), appearance, circleSteps);
                    break;
                case Polyline2D poly:
                    AddPolyline(poly.Vertices.Select(v => (P(v.Location), v.Bulge)), poly.IsClosed,
                        transform.Then(Ocs(poly.Normal, poly.Elevation)), appearance, circleSteps);
                    break;
                case Polyline3D poly:
                    AddPolyline(poly.Vertices.Select(v => (P(v.Location), 0d)), poly.IsClosed, transform, appearance, circleSteps);
                    break;
                case Arc arc:
                    AddCurve(Elliptic(P(arc.Center), new(arc.Radius, 0), new(0, arc.Radius), arc.StartAngle, Sweep(arc.StartAngle, arc.EndAngle), circleSteps),
                        transform.Then(Ocs(arc.Normal, arc.Center.Z)), appearance);
                    break;
                case Circle circle:
                    AddCurve(Elliptic(P(circle.Center), new(circle.Radius, 0), new(0, circle.Radius), 0, Math.Tau, circleSteps),
                        transform.Then(Ocs(circle.Normal, circle.Center.Z)), appearance);
                    break;
                case Ellipse ellipse:
                    var minor = XYZ.Cross(ellipse.Normal, ellipse.MajorAxisEndPoint) * ellipse.RadiusRatio;
                    AddCurve(Elliptic(P(ellipse.Center), P(ellipse.MajorAxisEndPoint), P(minor), ellipse.StartParameter,
                        Sweep(ellipse.StartParameter, ellipse.EndParameter), circleSteps), transform, appearance);
                    break;
                case Spline spline:
                    AddCurve(SplinePoints(spline), transform, appearance);
                    break;
                case Solid solid:
                    Fill([P(solid.FirstCorner), P(solid.SecondCorner), P(solid.FourthCorner), P(solid.ThirdCorner)], [],
                        transform.Then(Ocs(solid.Normal, solid.FirstCorner.Z)), appearance);
                    break;
                case Face3D face:
                    Fill([P(face.FirstCorner), P(face.SecondCorner), P(face.ThirdCorner), P(face.FourthCorner)], [], transform, appearance);
                    break;
                case Hatch hatch:
                    AddHatch(hatch, transform.Then(Ocs(hatch.Normal, hatch.Elevation)), appearance);
                    break;
                case AttributeDefinition attribute when !attribute.Flags.HasFlag(AttributeFlags.Constant):
                    break;
                case TextEntity text:
                    var point = text.HorizontalAlignment == TextHorizontalAlignment.Left && text.VerticalAlignment == TextVerticalAlignmentType.Baseline
                        ? text.InsertPoint : text.AlignmentPoint;
                    AddText(point, text.Height, text.Rotation, FormatText(text.Value, false),
                        transform.Then(Ocs(text.Normal, point.Z)), appearance);
                    break;
                case MText text:
                    var value = FormatText(text.Value, true);
                    var rows = value.Split('\n');
                    int anchor = (int)text.AttachmentPoint - 1;
                    double width = text.RectangleWidth > 0 ? text.RectangleWidth : rows.Max(r => r.Length) * text.Height * 0.6;
                    double x = -(anchor % 3) * width / 2;
                    double y = -text.Height + (anchor / 3) * text.Height * (1 + 1.2 * (rows.Length - 1)) / 2;
                    double c = Math.Cos(text.Rotation), s = Math.Sin(text.Rotation);
                    var position = text.InsertPoint + new XYZ(x * c - y * s, x * s + y * c, 0);
                    AddText(position, text.Height, text.Rotation, value, transform, appearance);
                    break;
            }
        }

        private void ExtractInsert(Insert insert, Affine transform, Appearance appearance, int depth)
        {
            var block = insert.Block;
            if (block is null || depth >= MaxInsertDepth || !_activeBlocks.Add(block)) return;
            try
            {
                double c = Math.Cos(insert.Rotation), s = Math.Sin(insert.Rotation);
                var rotation = new Affine(c, s, -s, c, 0, 0);
                var basis = Ocs(insert.Normal, insert.InsertPoint.Z);
                var scale = new Affine(insert.XScale, 0, 0, insert.YScale, 0, 0);
                var local = rotation.Then(scale);
                var basePoint = P(block.BlockEntity.BasePoint);
                for (int row = 0; row < Math.Max(1, (int)insert.RowCount); row++)
                for (int col = 0; col < Math.Max(1, (int)insert.ColumnCount); col++)
                {
                    var offset = rotation.Vector(new(col * insert.ColumnSpacing, row * insert.RowSpacing));
                    var origin = P(insert.InsertPoint) + offset - local.Vector(basePoint);
                    var nested = transform.Then(basis).Then(local with { X = origin.X, Y = origin.Y });
                    foreach (var child in block.Entities) Extract(child, nested, appearance, depth + 1);

                    // ATTRIB coordinates already include the insert's position, scale, and rotation.
                    var displacement = basis.Vector(offset);
                    var attributeTransform = transform.Then(Affine.Identity with { X = displacement.X, Y = displacement.Y });
                    foreach (var attribute in insert.Attributes) Extract(attribute, attributeTransform, appearance, depth + 1);
                }
            }
            finally { _activeBlocks.Remove(block); }
        }

        private void AddPolyline(IEnumerable<(Point2 Point, double Bulge)> points, bool closed, Affine transform, Appearance appearance, int circleSteps = CircleSteps) =>
            AddCurve(PolylinePoints(points, closed, circleSteps), transform, appearance);

        private void AddCurve(IEnumerable<Point2> points, Affine transform, Appearance appearance)
        {
            using var it = points.GetEnumerator();
            if (!it.MoveNext()) return;
            var previous = it.Current;
            while (it.MoveNext())
            {
                AddLine(previous, it.Current, transform, appearance);
                previous = it.Current;
            }
        }

        private void AddLine(Point2 start, Point2 end, Affine transform, Appearance appearance)
        {
            if (start == end) return;
            var a = transform.Apply(start);
            var b = transform.Apply(end);
            if (a.IsFinite && b.IsFinite && a != b) _model.Lines.Add(new(a, b, appearance.Color, appearance.Flags));
        }

        private void AddText(XYZ position, double height, double rotation, string value, Affine transform, Appearance appearance)
        {
            if (string.IsNullOrWhiteSpace(value) || !double.IsFinite(height) || height <= 0) return;
            var point = transform.Apply(P(position));
            var direction = transform.Vector(new(Math.Cos(rotation), Math.Sin(rotation)));
            var vertical = transform.Vector(new(-Math.Sin(rotation), Math.Cos(rotation)));
            double size = height * vertical.Length;
            if (point.IsFinite && direction.IsFinite && double.IsFinite(size) && size > 0)
                _model.Texts.Add(new(point.X, point.Y, size, Math.Atan2(direction.Y, direction.X), appearance.Id, appearance.Color, value));
        }

        private void AddHatch(Hatch hatch, Affine transform, Appearance appearance)
        {
            var rings = hatch.Paths.Select(path => CleanRing(path.Edges.SelectMany(HatchEdgePoints)))
                .Where(ring => ring.Count >= 3).OrderByDescending(ring => Math.Abs(SignedArea(ring))).ToArray();
            var parents = new int[rings.Length];
            var depths = new int[rings.Length];
            for (int i = 0; i < rings.Length; i++)
            {
                parents[i] = -1;
                for (int j = i - 1; j >= 0; j--)
                {
                    if (!Contains(rings[j], rings[i][0])) continue;
                    parents[i] = j;
                    depths[i] = depths[j] + 1;
                    break;
                }
            }
            for (int i = 0; i < rings.Length; i++)
            {
                if (depths[i] % 2 != 0 || (hatch.Style != HatchStyleType.Normal && depths[i] > 0)) continue;
                int outer = i;
                IEnumerable<IReadOnlyList<Point2>> holes = hatch.Style == HatchStyleType.Ignore
                    ? [] : rings.Where((_, index) => parents[index] == outer);
                Fill(rings[i], holes, transform, appearance);
            }
        }

        private void Fill(IReadOnlyList<Point2> outer, IEnumerable<IReadOnlyList<Point2>> holes, Affine transform, Appearance appearance)
        {
            var points = CleanRing(outer);
            if (points.Count < 3) return;
            var holeIndices = new List<int>();
            foreach (var hole in holes)
            {
                holeIndices.Add(points.Count);
                points.AddRange(hole);
            }
            // Earcut's area calculations are also more stable near a local origin.
            var pivot = points[0];
            var coordinates = new double[points.Count * 2];
            for (int i = 0; i < points.Count; i++)
            {
                coordinates[2 * i] = points[i].X - pivot.X;
                coordinates[2 * i + 1] = points[i].Y - pivot.Y;
                points[i] = transform.Apply(points[i]);
                if (!points[i].IsFinite) return;
            }
            foreach (int index in Earcut.Triangulate(coordinates, holeIndices.ToArray()))
                _model.Triangles.Add(new(points[index], appearance.Color, (uint)appearance.Id));
        }
    }

    private static IEnumerable<Point2> HatchEdgePoints(Hatch.BoundaryPath.Edge edge) => edge switch
    {
        Hatch.BoundaryPath.Line line => [P(line.Start), P(line.End)],
        Hatch.BoundaryPath.Polyline poly => PolylinePoints(poly.Vertices.Zip(poly.Bulges.DefaultIfEmpty(0).Concat(Enumerable.Repeat(0d, poly.Vertices.Count)), (v, bulge) => (P(v), bulge)), poly.IsClosed, 16),
        Hatch.BoundaryPath.Arc arc => HatchCurve(P(arc.Center), new(arc.Radius, 0), new(0, arc.Radius),
            arc.StartAngle, arc.EndAngle, arc.CounterClockWise, 16),
        Hatch.BoundaryPath.Ellipse ellipse => HatchCurve(P(ellipse.Center), P(ellipse.MajorAxisEndPoint),
            new(-ellipse.MajorAxisEndPoint.Y * ellipse.RadiusRatio, ellipse.MajorAxisEndPoint.X * ellipse.RadiusRatio),
            ellipse.StartAngle, ellipse.EndAngle, ellipse.CounterClockWise, 16),
        Hatch.BoundaryPath.Spline spline => SplinePoints((Spline)spline.ToEntity()),
        _ => []
    };

    private static IEnumerable<Point2> HatchCurve(Point2 center, Point2 major, Point2 minor, double start, double end, bool ccw, int circleSteps = 16)
    {
        var points = Elliptic(center, major, minor, start, Sweep(start, end), circleSteps);
        return ccw ? points : points.Reverse();
    }

    private static IEnumerable<Point2> SplinePoints(Spline spline)
    {
        if (spline.ControlPoints.Count == 0 && spline.FitPoints.Count > 1)
            spline.UpdateFromFitPoints();

        var control = spline.ControlPoints;
        var knots = spline.Knots;
        int degree = spline.Degree;
        if (degree is >= 1 and <= 16 && control.Count >= degree + 1 && knots.Count == control.Count + degree + 1)
        {
            var evaluated = EvaluateNurbs(spline, degree, control, knots);
            if (evaluated.Count >= 2) return evaluated;
        }

        int steps = (int)Math.Clamp(control.Count * 4L, 12, 256);
        if (spline.TryPolygonalVertexes(steps, out var samples))
        {
            bool controlAwayFromOrigin = control.Count > 0 && control.All(c => Math.Abs(c.X) > 1 || Math.Abs(c.Y) > 1);
            var filtered = new List<Point2>(samples.Count);
            foreach (var sample in samples)
            {
                if (controlAwayFromOrigin && sample.X == 0 && sample.Y == 0) continue;
                filtered.Add(P(sample));
            }
            if (filtered.Count >= 2) return filtered;
        }

        return (spline.FitPoints.Count > 0 ? spline.FitPoints : control).Select(P);
    }

    private static List<Point2> EvaluateNurbs(Spline spline, int degree, IList<XYZ> control, IList<double> knots)
    {
        int n = control.Count - 1;
        double uStart = knots[degree];
        double uEnd = knots[knots.Count - 1 - degree];
        if (!double.IsFinite(uStart) || !double.IsFinite(uEnd) || uEnd <= uStart) return [];

        bool isRational = spline.Weights.Count == control.Count;
        bool startClamped = Math.Abs(knots[0] - knots[degree]) <= 1e-12;
        bool endClamped = Math.Abs(knots[n + 1] - knots[knots.Count - 1]) <= 1e-12;
        int steps = (int)Math.Clamp(control.Count * 4L, 12, 256);
        var result = new List<Point2>(steps + 2);

        Span<double> left = stackalloc double[degree + 1];
        Span<double> right = stackalloc double[degree + 1];
        Span<double> basis = stackalloc double[degree + 1];

        for (int s = 0; s <= steps; s++)
        {
            if (s == 0 && startClamped)
            {
                result.Add(P(control[0]));
                continue;
            }
            if (s == steps && endClamped)
            {
                result.Add(P(control[n]));
                continue;
            }

            double u = s == steps ? uEnd : uStart + (uEnd - uStart) * s / steps;
            int span;
            if (u >= knots[n + 1])
            {
                int k = n;
                while (k > degree && knots[k] >= knots[n + 1]) k--;
                span = k;
            }
            else if (u <= knots[degree])
            {
                span = degree;
            }
            else
            {
                int low = degree, high = n + 1, mid = (low + high) / 2;
                while (u < knots[mid] || u >= knots[mid + 1])
                {
                    if (u < knots[mid]) high = mid;
                    else low = mid;
                    mid = (low + high) / 2;
                }
                span = mid;
            }

            basis[0] = 1.0;
            for (int j = 1; j <= degree; j++)
            {
                left[j] = u - knots[span + 1 - j];
                right[j] = knots[span + j] - u;
                double saved = 0.0;
                for (int r = 0; r < j; r++)
                {
                    double denom = right[r + 1] + left[j - r];
                    double temp = Math.Abs(denom) > 1e-14 ? basis[r] / denom : 0.0;
                    basis[r] = saved + right[r + 1] * temp;
                    saved = left[j - r] * temp;
                }
                basis[j] = saved;
            }

            double sx = 0.0, sy = 0.0, sw = 0.0;
            for (int i = 0; i <= degree; i++)
            {
                int idx = span - degree + i;
                double w = isRational ? spline.Weights[idx] : 1.0;
                double bw = basis[i] * w;
                sx += bw * control[idx].X;
                sy += bw * control[idx].Y;
                sw += bw;
            }
            if (Math.Abs(sw) > 1e-14 && double.IsFinite(sx) && double.IsFinite(sy))
                result.Add(new(sx / sw, sy / sw));
        }

        if ((spline.Flags.HasFlag(SplineFlags.Closed) || spline.Flags.HasFlag(SplineFlags.Periodic))
            && result.Count > 2 && (result[0] - result[^1]).Length > 1e-6)
        {
            result.Add(result[0]);
        }

        return result;
    }

    private static IEnumerable<Point2> PolylinePoints(IEnumerable<(Point2 Point, double Bulge)> points, bool closed, int circleSteps = CircleSteps)
    {
        using var it = points.GetEnumerator();
        if (!it.MoveNext()) yield break;
        var first = it.Current;
        var previous = first;
        yield return first.Point;
        while (it.MoveNext())
        {
            foreach (var p in BulgePoints(previous.Point, it.Current.Point, previous.Bulge, circleSteps)) yield return p;
            previous = it.Current;
        }
        if (closed)
            foreach (var p in BulgePoints(previous.Point, first.Point, previous.Bulge, circleSteps)) yield return p;
    }

    private static IEnumerable<Point2> BulgePoints(Point2 start, Point2 end, double bulge, int circleSteps = CircleSteps)
    {
        if (start != end && double.IsFinite(bulge) && Math.Abs(bulge) > 1e-10)
        {
            var chord = end - start;
            var offset = new Point2(-chord.Y, chord.X) * ((1 / bulge - bulge) / 4);
            var radial = chord * -0.5 - offset;
            double sweep = 4 * Math.Atan(bulge);
            int steps = Steps(sweep, circleSteps);
            for (int i = 1; i < steps; i++)
            {
                double angle = sweep * i / steps, s = Math.Sin(angle);
                double half = Math.Sin(angle / 2), deltaCos = -2 * half * half;
                // Compute the displacement from the first vertex without subtracting two large radii.
                yield return start + new Point2(radial.X * deltaCos - radial.Y * s, radial.X * s + radial.Y * deltaCos);
            }
        }
        yield return end;
    }

    private static IEnumerable<Point2> Elliptic(Point2 center, Point2 u, Point2 v, double start, double sweep, int circleSteps = CircleSteps)
    {
        if (!double.IsFinite(sweep) || !double.IsFinite(start)) yield break;
        int steps = Steps(sweep, circleSteps);
        for (int i = 0; i <= steps; i++)
        {
            double angle = start + sweep * i / steps;
            yield return center + u * Math.Cos(angle) + v * Math.Sin(angle);
        }
    }

    private static int Steps(double sweep, int circleSteps = CircleSteps) => Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / Math.Tau * circleSteps));

    private static double Sweep(double start, double end)
    {
        double sweep = (end - start) % Math.Tau;
        return sweep <= 0 ? sweep + Math.Tau : sweep;
    }

    private static List<Point2> CleanRing(IEnumerable<Point2> source)
    {
        var points = new List<Point2>();
        foreach (var point in source)
            if (point.IsFinite && (points.Count == 0 || (points[^1] - point).Length > 1e-10))
                points.Add(point);
        if (points.Count > 1 && (points[0] - points[^1]).Length <= 1e-10) points.RemoveAt(points.Count - 1);
        return points;
    }

    private static double SignedArea(IReadOnlyList<Point2> ring)
    {
        double twiceArea = 0;
        var origin = ring[0];
        for (int i = 1; i < ring.Count - 1; i++)
        {
            var a = ring[i] - origin;
            var b = ring[i + 1] - origin;
            twiceArea += a.X * b.Y - a.Y * b.X;
        }
        return twiceArea / 2;
    }

    private static bool Contains(IReadOnlyList<Point2> ring, Point2 point)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i] - point;
            var b = ring[j] - point;
            if ((a.Y > 0) != (b.Y > 0) && a.X + (b.X - a.X) * -a.Y / (b.Y - a.Y) > 0) inside = !inside;
        }
        return inside;
    }

    private static Affine Ocs(XYZ normal, double elevation)
    {
        if (normal == XYZ.AxisZ || normal == XYZ.Zero) return Affine.Identity;
        var z = Unit(normal);
        var x = Unit(XYZ.Cross(Math.Abs(z.X) < 1d / 64 && Math.Abs(z.Y) < 1d / 64 ? XYZ.AxisY : XYZ.AxisZ, z));
        var y = XYZ.Cross(z, x);
        return new(x.X, x.Y, y.X, y.Y, z.X * elevation, z.Y * elevation);
    }

    private static XYZ Unit(XYZ p) => p * (1 / Math.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z));

    private static Point2 P(XYZ p) => new(p.X, p.Y);
    private static Point2 P(XY p) => new(p.X, p.Y);
    private static uint ResolveColor(CadColor color) =>
        color.IsTrueColor || color.Index is >= 1 and <= 255 ? FcadModel.PackColor(color.R, color.G, color.B) : White;

    private static int Style(LineType lineType)
    {
        var name = lineType.Name.AsSpan();
        if (name.Contains("DASHDOT", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("CENTER", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PHANTOM", StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Contains("DOT", StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.Contains("DASH", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("HIDDEN", StringComparison.OrdinalIgnoreCase)) return 1;
        bool dash = false, dot = false, gap = false;
        foreach (var segment in lineType.Segments)
        {
            dash |= segment.Length > 0;
            dot |= segment.Length == 0;
            gap |= segment.Length < 0;
        }
        return gap ? dash ? dot ? 2 : 1 : dot ? 3 : 0 : 0;
    }

    private static string FormatText(string value, bool mtext)
    {
        value = value.Replace("%%c", "Ø", StringComparison.OrdinalIgnoreCase)
            .Replace("%%d", "°", StringComparison.OrdinalIgnoreCase)
            .Replace("%%p", "±", StringComparison.OrdinalIgnoreCase)
            .Replace("%%u", "", StringComparison.OrdinalIgnoreCase)
            .Replace("%%o", "", StringComparison.OrdinalIgnoreCase);
        value = UnicodeEscape().Replace(value, match =>
            ((char)int.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
        if (!mtext) return value;

        var plain = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch is '{' or '}') continue;
            if (ch != '\\' || i + 1 == value.Length) { plain.Append(ch); continue; }
            char code = value[++i];
            if (code == 'P') plain.Append('\n');
            else if (code == '~') plain.Append('\u00a0');
            else if (code is '\\' or '{' or '}') plain.Append(code);
            else if ("AaCcFfHhQqSsTtWwp".Contains(code))
            {
                int end = value.IndexOf(';', i + 1);
                if (end < 0) continue;
                if (code is 'S' or 's')
                    plain.Append(value[(i + 1)..end].Replace('^', '/').Replace('#', '/'));
                i = end;
            }
            else if (!"LlOoKkXx".Contains(code)) plain.Append(code);
        }
        return plain.ToString();
    }

    [GeneratedRegex(@"\\U\+([0-9a-fA-F]{4})")]
    private static partial Regex UnicodeEscape();
}
