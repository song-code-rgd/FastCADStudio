using System.Text;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using CSMath;
using FastCADStudio.Compiler;

namespace FastCADStudio.Tests;

public sealed class TestDirectory : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fcad-test-");
    public string Path => _directory.FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}

public sealed class CadCompilerTests
{
    internal static void WriteLine(string path, double length, bool dwg = false)
    {
        var document = new CadDocument();
        document.Entities.Add(new Line { StartPoint = new(0, 0, 0), EndPoint = new(length, 0, 0) });
        if (dwg) DwgWriter.Write(path, document);
        else DxfWriter.Write(path, document, false);
    }

    [Fact]
    public void CompilesNativeDwgAndBinaryDxf()
    {
        using var folder = new TestDirectory();
        WriteLine(folder.File("native.dwg"), 37, true);
        Assert.Equal(37d, Assert.Single(new CadCompiler().Compile(folder.File("native.dwg")).Lines).End.X);
        var document = new CadDocument();
        document.Entities.Add(new Line { EndPoint = new(59, 3, 0) });
        DxfWriter.Write(folder.File("binary.dxf"), document, true);
        Assert.Equal(new Point2(59, 3), Assert.Single(new CadCompiler().Compile(folder.File("binary.dxf")).Lines).End);
    }

    [Fact]
    public void DxfBulgesAndNestedBlockTransformsKeepLargeCoordinatePrecision()
    {
        using var folder = new TestDirectory();
        var path = folder.File("building.dxf");
        const double x = 6_000_000_000, y = 7_000_000_000;
        var document = new CadDocument();
        var mechanical = new Layer("Mechanical") { Color = new Color(1) };
        document.Layers.Add(mechanical);
        var inner = new BlockRecord("Inner");
        inner.BlockEntity.BasePoint = new(2, 1, 0);
        inner.Entities.Add(new Line
        {
            StartPoint = new(2, 1, 0), EndPoint = new(2.125, 1, 0), Color = Color.ByBlock
        });
        document.BlockRecords.Add(inner);
        var outer = new BlockRecord("Outer");
        outer.Entities.Add(new Insert(inner)
        {
            InsertPoint = new(1, 2, 0), Rotation = Math.PI / 2, XScale = 2, Color = Color.ByBlock
        });
        document.BlockRecords.Add(outer);
        document.Entities.Add(new Insert(outer) { InsertPoint = new(x, y, 0), Layer = mechanical, Color = new Color(12, 34, 56) });
        var curve = new LwPolyline();
        curve.Vertices.Add(new() { Location = new(x, y), Bulge = 1 });
        curve.Vertices.Add(new() { Location = new(x + 4, y) });
        document.Entities.Add(curve);
        DxfWriter.Write(path, document, false);

        var model = new CadCompiler().Compile(path);
        Assert.True(model.Lines.Count > 30);
        var transformed = model.Lines[0];
        Assert.Equal(new Point2(x + 1, y + 2), transformed.Start);
        Assert.Equal(new Point2(x + 1, y + 2.25), transformed.End);
        Assert.Equal(FcadModel.PackColor(12, 34, 56), transformed.Rgba);
        Assert.Equal((uint)model.Layers.Single(l => l.Name == "Mechanical").Id, transformed.Flags & 65535u);
        Assert.Equal(FcadModel.PackColor(255, 0, 0), model.Layers.Single(l => l.Name == "Mechanical").Color);
        Assert.Equal(y - 2, model.Lines.Skip(1).Min(line => line.End.Y), 5);
        Assert.Equal(x + 4, model.Lines[^1].End.X);

        using var stream = new MemoryStream();
        FcadWriter.Write(stream, model);
        using var reader = new BinaryReader(stream);
        stream.Position = 8;
        double originX = reader.ReadDouble(), originY = reader.ReadDouble();
        stream.Position = 48;
        stream.Position = reader.ReadUInt32();
        float x1 = reader.ReadSingle(), y1 = reader.ReadSingle(), x2 = reader.ReadSingle(), y2 = reader.ReadSingle();
        Assert.Equal(.25f, y2 - y1);
        Assert.Equal(x + 1, originX + x1);
        Assert.Equal(x + 1, originX + x2);
        Assert.Equal(y + 2, originY + y1);
    }

    [Fact]
    public void CompilesFilledBoundariesWithHolesAndFormatsMText()
    {
        using var folder = new TestDirectory();
        var document = new CadDocument();
        var hatch = new Hatch { IsSolid = true };
        foreach (var (lo, hi) in new[] { (0d, 10d), (2d, 8d), (3d, 7d) })
        {
            XYZ[] points = [new(lo, lo, 0), new(hi, lo, 0), new(hi, hi, 0), new(lo, hi, 0)];
            hatch.Paths.Add(new Hatch.BoundaryPath([new Hatch.BoundaryPath.Polyline(points, true)]));
        }
        document.Entities.Add(hatch);
        document.Entities.Add(new Solid
        {
            FirstCorner = new(20, 0, 0), SecondCorner = new(24, 0, 0),
            ThirdCorner = new(20, 4, 0), FourthCorner = new(24, 4, 0)
        });
        document.Entities.Add(new MText { Value = @"{\FArial;阀门 %%C}\P%%D \U+4E2D %%P" });
        var path = folder.File("fills.dxf");
        DxfWriter.Write(path, document, false);
        var model = new CadCompiler().Compile(path);
        double area = 0;
        for (int i = 0; i < model.Triangles.Count; i += 3)
        {
            var origin = model.Triangles[i].Point;
            var a = model.Triangles[i + 1].Point - origin;
            var b = model.Triangles[i + 2].Point - origin;
            area += Math.Abs(a.X * b.Y - a.Y * b.X) / 2;
        }
        Assert.Equal(96, area, 6);
        Assert.Equal("阀门 Ø\n° 中 ±", Assert.Single(model.Texts).Text);
    }

    [Fact]
    public void ReadsLegacyAnsi936Labels()
    {
        using var folder = new TestDirectory();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = folder.File("gbk.dxf");
        System.IO.File.WriteAllText(path, """
            0
            SECTION
            2
            HEADER
            9
            $ACADVER
            1
            AC1015
            9
            $DWGCODEPAGE
            3
            ANSI_936
            0
            ENDSEC
            0
            SECTION
            2
            ENTITIES
            0
            TEXT
            8
            0
            10
            3
            20
            1
            40
            1
            1
            管道 %%P
            0
            ENDSEC
            0
            EOF
            """ + "\n", Encoding.GetEncoding(936));
        Assert.Equal("管道 ±", Assert.Single(new CadCompiler().Compile(path).Texts).Text);
    }

    [Fact]
    public void PeriodicRationalSplineDoesNotEmitOriginSpike()
    {
        using var folder = new TestDirectory();
        var document = new CadDocument();
        var spline = new Spline
        {
            Degree = 3,
            Flags = SplineFlags.Closed | SplineFlags.Periodic | SplineFlags.Rational
        };
        const double cx = 60000.0, cy = -4000.0, r = 10.0;
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.Tau / 8.0;
            spline.ControlPoints.Add(new(cx + r * Math.Cos(a), cy + r * Math.Sin(a), 0));
            spline.Weights.Add(i % 2 == 0 ? 1.0 : 0.85);
        }
        foreach (double k in new[] { 0d, 0d, 0d, 0d, 1d, 2d, 3d, 4d, 5d, 5d, 5d, 5d })
            spline.Knots.Add(k);

        document.Entities.Add(spline);
        var path = folder.File("periodic_spline.dxf");
        DxfWriter.Write(path, document, false);

        var model = new CadCompiler().Compile(path);
        Assert.NotEmpty(model.Lines);
        Assert.All(model.Lines, line =>
        {
            Assert.InRange(line.Start.X, cx - 20, cx + 20);
            Assert.InRange(line.Start.Y, cy - 20, cy + 20);
            Assert.InRange(line.End.X, cx - 20, cx + 20);
            Assert.InRange(line.End.Y, cy - 20, cy + 20);
        });
    }
}
