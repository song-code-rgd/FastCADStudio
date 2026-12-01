using System.Security.Cryptography;
using FastCADStudio.History;

namespace FastCADStudio.Tests;

public sealed class HistoryRepositoryTests
{
    // A complete, lossless 1x1 WebP fixture for disk persistence tests.
    private static readonly byte[] Webp = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA");

    [Fact]
    public void ImportsDeduplicatesSearchesAndUpdatesAChangedSourceWhileKeepingMetadata()
    {
        using var folder = new TestDirectory();
        var repository = new HistoryRepository(folder.Path);
        var path = folder.File("plan.dxf");
        CadCompilerTests.WriteLine(path, 12);

        var opened = repository.Import(path);
        var item = Assert.IsType<HistoryItem>(opened.Item);
        Assert.False(opened.Deduplicated);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), item.FileHash);
        Assert.Equal($"https://data.fcad.local/models/{item.Id}.fcad", opened.ModelUrl);
        Assert.True(File.Exists(repository.ModelPath(item.Id)));
        repository.UpdateMetadata(item.Id, "Floor plan", "Pump room 阀门 %", "Mechanical", true);
        repository.SaveViewState(item.Id, 2.5, -3, 4, [0, 0, 90000]);
        Assert.EndsWith(item.Id + ".webp", repository.SaveThumbnail(item.Id, Webp));

        var copy = folder.File("copy.dxf");
        File.Copy(path, copy);
        var duplicate = repository.Import(copy);
        Assert.True(duplicate.Deduplicated);
        var same = Assert.IsType<HistoryItem>(duplicate.Item);
        Assert.Equal(item.Id, same.Id);
        Assert.True(same.LastOpenedAt > item.LastOpenedAt);
        Assert.Equal(2.5, same.LastCamX);
        Assert.Equal(0, Assert.Single(same.HiddenLayers));
        Assert.Equal("Pump room 阀门 %", Assert.Single(repository.List("ROOM 阀门 %").Items).Remark);
        Assert.Single(repository.List("mechanical").Items);
        Assert.Single(repository.List("PLAN.DXF").Items);
        Assert.Empty(repository.List("copy").Items);
        Assert.Equal(same.FcadSize, repository.List("no results").TotalFcadBytes);

        CadCompilerTests.WriteLine(path, 23);
        var conflict = repository.Import(path);
        Assert.Equal("conflict", conflict.Status);
        Assert.Equal(item.Id, conflict.Existing?.Id);
        Assert.NotEqual(item.FileHash, conflict.NewFileHash);

        var changed = Assert.IsType<HistoryItem>(repository.Import(path, "updateExisting").Item);
        Assert.Equal(item.Id, changed.Id);
        Assert.Equal("Floor plan", changed.DisplayTitle);
        Assert.Equal("Pump room 阀门 %", changed.Remark);
        Assert.Equal("Mechanical", changed.Tags);
        Assert.True(changed.IsPinned);
        Assert.Null(changed.LastCamZoom);
        Assert.Empty(changed.HiddenLayers);
        Assert.Null(changed.ThumbUrl);
        Assert.False(File.Exists(repository.ThumbnailPath(item.Id)));

        repository.SaveThumbnail(item.Id, Webp);
        Assert.Equal(item.Id, repository.Open(item.Id).Item.Id);
        repository.Delete(item.Id);
        Assert.Empty(repository.List().Items);
        Assert.False(File.Exists(repository.ModelPath(item.Id)));
        Assert.False(File.Exists(repository.ThumbnailPath(item.Id)));
    }

    [Fact]
    public async Task KeepsSeparateRevisionsAndSerializesConcurrentImports()
    {
        using var folder = new TestDirectory();
        var repository = new HistoryRepository(folder.Path);
        var path = folder.File("survey.dxf");
        CadCompilerTests.WriteLine(path, 6);
        var first = Assert.IsType<HistoryItem>(repository.Import(path).Item);
        repository.UpdateMetadata(first.Id, remark: "Original issue", isPinned: true);
        CadCompilerTests.WriteLine(path, 9);
        var second = Assert.IsType<HistoryItem>(repository.Import(path, "saveAsNew").Item);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("Original issue", repository.List().Items[0].Remark);
        Assert.Empty(second.Remark);
        Assert.Equal(first.FcadSize + second.FcadSize, repository.List().TotalFcadBytes);

        var independent = new HistoryRepository(folder.Path);
        var other = folder.File("other.dxf");
        CadCompilerTests.WriteLine(other, 25);
        var results = await Task.WhenAll(Task.Run(() => repository.Import(other)), Task.Run(() => independent.Import(other)));
        Assert.Single(results.Where(result => result.Deduplicated));
        Assert.Equal(results[0].Item?.Id, results[1].Item?.Id);
        Assert.Equal(3, repository.List().Items.Count);
    }

    [Fact]
    public void RepairsMissingCompiledFilesAndKeepsTheirMetadata()
    {
        using var folder = new TestDirectory();
        var repository = new HistoryRepository(folder.Path);
        var path = folder.File("drawing.dxf");
        CadCompilerTests.WriteLine(path, 6);
        var item = Assert.IsType<HistoryItem>(repository.Import(path).Item);
        repository.UpdateMetadata(item.Id, remark: "Keep this");
        File.Delete(repository.ModelPath(item.Id));
        var result = repository.Import(path);
        Assert.False(result.Deduplicated);
        Assert.Equal(item.Id, result.Item?.Id);
        Assert.Equal("Keep this", result.Item?.Remark);
        Assert.Single(repository.List().Items);
    }
}
