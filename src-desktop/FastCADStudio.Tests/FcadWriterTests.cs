using System.Text.Json;
using FastCADStudio.Compiler;

namespace FastCADStudio.Tests;

public sealed class FcadWriterTests
{
    [Fact]
    public void WritesLittleEndianHeaderAlignedSectionsAndPackedAttributes()
    {
        const double worldX = 8_000_000_000;
        const double worldY = -9_000_000_000;
        var model = new FcadModel { EntityCount = 3, ParseMs = 12.5 };
        var rgba = FcadModel.PackColor(0x12, 0x34, 0x56, 0x78);
        var flags = FcadModel.PackFlags(0x0345, 12, 2);
        model.Layers.Add(new(0x0345, "工程", rgba, true));
        model.Lines.Add(new(new(worldX, worldY), new(worldX + 1, worldY + 2), rgba, flags));
        model.Triangles.AddRange([
            new(new(worldX, worldY), rgba, 0x0345),
            new(new(worldX + 1, worldY), rgba, 0x0345),
            new(new(worldX + 1, worldY + 2), rgba, 0x0345)
        ]);
        model.Texts.Add(new(worldX, worldY, 0.1, 0, 0x0345, rgba, "阀门 Ø"));

        using var stream = new MemoryStream();
        FcadWriter.Write(stream, model);
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        Assert.Equal("FCAD"u8.ToArray(), reader.ReadBytes(4));
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal(worldX + .5, reader.ReadDouble());
        Assert.Equal(worldY + 1, reader.ReadDouble());
        Assert.Equal(new[] { -.5f, -1f, .5f, 1f }, Enumerable.Range(0, 4).Select(_ => reader.ReadSingle()));
        var metadataAt = reader.ReadUInt32();
        var metadataLength = reader.ReadUInt32();
        var lineAt = reader.ReadUInt32();
        Assert.Equal(1u, reader.ReadUInt32());
        var triAt = reader.ReadUInt32();
        Assert.Equal(3u, reader.ReadUInt32());
        Assert.Equal(64u, metadataAt);
        Assert.Equal((64u + metadataLength + 3) & ~3u, lineAt);
        Assert.Equal(0u, triAt % 4);
        Assert.Equal(lineAt + 24, triAt);
        Assert.Equal(triAt + 48, stream.Length);

        using var metadata = JsonDocument.Parse(reader.ReadBytes((int)metadataLength));
        var layer = metadata.RootElement.GetProperty("layers")[0];
        Assert.Equal("工程", layer.GetProperty("name").GetString());
        Assert.Equal(rgba, layer.GetProperty("color").GetUInt32());
        var text = metadata.RootElement.GetProperty("texts")[0];
        Assert.Equal("阀门 Ø", text.GetProperty("text").GetString());
        Assert.Equal(-.5, text.GetProperty("x").GetDouble());
        Assert.Equal(12.5, metadata.RootElement.GetProperty("stats").GetProperty("parseMs").GetDouble());
        while (stream.Position < lineAt) Assert.Equal(0, reader.ReadByte());

        Assert.Equal(new[] { -.5f, -1f, .5f, 1f }, Enumerable.Range(0, 4).Select(_ => reader.ReadSingle()));
        Assert.Equal(0x78563412u, reader.ReadUInt32());
        Assert.Equal(0x020c0345u, reader.ReadUInt32());
        Assert.Equal(5u, (FcadModel.PackFlags(65535, -9, 1) >> 16) & 255);
        Assert.Equal(255u, (FcadModel.PackFlags(65535, 400, 3) >> 16) & 255);
        foreach (var vertex in model.Triangles)
        {
            Assert.Equal((float)(vertex.Point.X - worldX - .5), reader.ReadSingle());
            Assert.Equal((float)(vertex.Point.Y - worldY - 1), reader.ReadSingle());
            Assert.Equal(rgba, reader.ReadUInt32());
            Assert.Equal(0x0345u, reader.ReadUInt32());
        }
    }

    [Fact]
    public void BenchmarkProvidesExactly200000LinesAcrossLayersAndStyles()
    {
        var model = BenchmarkGenerator.Create();
        Assert.Equal(200_000, model.EntityCount);
        Assert.Equal(200_000, model.Lines.Count);
        Assert.Equal(4, model.Lines.Select(line => line.Flags >> 24).Distinct().Count());
        Assert.All(model.Layers, layer => Assert.Contains(model.Lines, line => (line.Flags & 65535u) == layer.Id));
    }
}
