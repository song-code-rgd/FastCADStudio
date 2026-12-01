using System.Text.Json;
using FastCADStudio.Compiler;
using FastCADStudio.History;

namespace FastCADStudio.Tests;

public sealed class TilePyramidTests
{
    [Fact]
    public void ReadsBackFcadBinaryAndGeneratesNonEmptyPngTiles()
    {
        using var folder = new TestDirectory();
        var model = new FcadModel { EntityCount = 4, ParseMs = 5.5 };
        var cyan = FcadModel.PackColor(130, 220, 203);
        model.Layers.Add(new(0, "0", cyan, true));
        model.Layers.Add(new(1, "HIDDEN", cyan, false));
        model.Lines.Add(new(new(0, 0), new(100, 0), cyan, FcadModel.PackFlags(0, 14, 0)));
        model.Lines.Add(new(new(0, 0), new(0, 100), cyan, FcadModel.PackFlags(0, 14, 1)));
        model.Lines.Add(new(new(20, 20), new(80, 80), cyan, FcadModel.PackFlags(1, 14, 0)));
        model.Triangles.AddRange([
            new(new(10, 10), cyan, 0),
            new(new(30, 10), cyan, 0),
            new(new(20, 30), cyan, 0)
        ]);
        model.Texts.Add(new(40, 40, 8, 0, 0, cyan, "仓库主通道"));

        var fcadPath = folder.File("sample.fcad");
        FcadWriter.Write(fcadPath, model);
        var data = FcadReader.Read(fcadPath);

        Assert.Equal(50.0, data.OriginX, 6);
        Assert.Equal(50.0, data.OriginY, 6);
        Assert.Equal(2, data.Layers.Count);
        Assert.Equal(3, data.Lines.Length);
        Assert.Equal(3, data.Triangles.Length);
        Assert.Single(data.Texts);
        Assert.Equal("仓库主通道", data.Texts[0].Text);

        var outDir = Path.Combine(folder.Path, "pyramid");
        var manifest = TilePyramidGenerator.Generate(data, outDir, "示例平面图", maxZoom: 2);
        Assert.InRange(manifest.TileCount, 1, 21);
        Assert.True(File.Exists(Path.Combine(outDir, "tilemap.json")));

        var sparse = new FcadModel { EntityCount = 2 };
        sparse.Layers.Add(new(0, "0", cyan, true));
        sparse.Lines.Add(new(new(0, 0), new(10, 0), cyan, FcadModel.PackFlags(0, 12, 0)));
        sparse.Lines.Add(new(new(990, 990), new(1000, 1000), cyan, FcadModel.PackFlags(0, 12, 0)));
        var sparsePath = folder.File("sparse.fcad");
        FcadWriter.Write(sparsePath, sparse);
        var sparseManifest = TilePyramidGenerator.Generate(FcadReader.Read(sparsePath), Path.Combine(folder.Path, "sparse-tiles"), "稀疏图纸", maxZoom: 3);
        Assert.True(sparseManifest.TileCount < 1 + 4 + 16 + 64);

        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(outDir, "tilemap.json")));
        Assert.Equal("示例平面图", json.RootElement.GetProperty("title").GetString());
        Assert.Equal(512, json.RootElement.GetProperty("renderSize").GetInt32());

        var firstTile = Path.Combine(outDir, "tiles", "0", "0", "0.png");
        Assert.True(File.Exists(firstTile));
        var header = File.ReadAllBytes(firstTile).Take(4).ToArray();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, header);
    }

    [Fact]
    public void HistoryGeneratesTilesAndCleansUpOnDelete()
    {
        using var folder = new TestDirectory();
        var repository = new HistoryRepository(folder.Path);
        var dxf = folder.File("warehouse.dxf");
        CadCompilerTests.WriteLine(dxf, 10);

        var imported = Assert.IsType<HistoryItem>(repository.Import(dxf).Item);
        Assert.Null(imported.TileMapUrl);

        var result = repository.GenerateTiles(imported.Id, maxZoom: 2);
        Assert.True(result.TileCount > 0);
        Assert.StartsWith($"https://data.fcad.local/tiles/{imported.Id}/tilemap.json", result.TileMapUrl);
        Assert.True(File.Exists(repository.TileMapPath(imported.Id)));

        var listed = Assert.Single(repository.List().Items);
        Assert.Equal($"https://data.fcad.local/tiles/{imported.Id}/tilemap.json", listed.TileMapUrl);

        repository.Delete(imported.Id);
        Assert.False(Directory.Exists(repository.TilesDirectory(imported.Id)));
    }
}
