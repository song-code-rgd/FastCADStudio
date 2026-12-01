using System.Text;
using System.Text.Json;

namespace FastCADStudio.Compiler;

public readonly record struct FcadBinaryLine(float X1, float Y1, float X2, float Y2, uint Rgba, uint Flags)
{
    public int LayerId => (int)(Flags & 0xFFFFu);
    public int WeightPx10 => (int)((Flags >> 16) & 0xFFu);
    public int Style => (int)((Flags >> 24) & 0xFFu);
}

public readonly record struct FcadBinaryVertex(float X, float Y, uint Rgba, uint LayerId);

public sealed class FcadBinaryData
{
    public double OriginX { get; init; }
    public double OriginY { get; init; }
    public float MinX { get; init; }
    public float MinY { get; init; }
    public float MaxX { get; init; }
    public float MaxY { get; init; }
    public List<FcadLayer> Layers { get; init; } = [];
    public List<FcadText> Texts { get; init; } = [];
    public FcadStats Stats { get; init; } = new(0, 0);
    public FcadBinaryLine[] Lines { get; init; } = [];
    public FcadBinaryVertex[] Triangles { get; init; } = [];
}

public static class FcadReader
{
    private const int HeaderSize = 64;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class MetaEnvelope
    {
        public List<FcadLayer> Layers { get; set; } = [];
        public List<FcadText> Texts { get; set; } = [];
        public FcadStats Stats { get; set; } = new(0, 0);
    }

    public static FcadBinaryData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static FcadBinaryData Read(Stream source)
    {
        if (!source.CanSeek)
        {
            using var memory = new MemoryStream();
            source.CopyTo(memory);
            memory.Position = 0;
            return Read(memory);
        }

        if (source.Length < HeaderSize)
            throw new InvalidDataException("FCAD 文件头不完整。");

        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual("FCAD"u8))
            throw new InvalidDataException("不是有效的 FCAD 文件。");

        uint version = reader.ReadUInt32();
        if (version != 1)
            throw new InvalidDataException($"不支持的 FCAD 版本：{version}。");

        double originX = reader.ReadDouble();
        double originY = reader.ReadDouble();
        float minX = reader.ReadSingle();
        float minY = reader.ReadSingle();
        float maxX = reader.ReadSingle();
        float maxY = reader.ReadSingle();
        uint metaOffset = reader.ReadUInt32();
        uint metaLength = reader.ReadUInt32();
        uint lineOffset = reader.ReadUInt32();
        uint lineCount = reader.ReadUInt32();
        uint triOffset = reader.ReadUInt32();
        uint triVertexCount = reader.ReadUInt32();

        if (!double.IsFinite(originX) || !double.IsFinite(originY)
            || !float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY)
            || maxX < minX || maxY < minY
            || ((metaOffset | lineOffset | triOffset) & 3u) != 0
            || metaOffset < HeaderSize
            || (long)metaOffset + metaLength > lineOffset
            || (long)lineOffset + (long)lineCount * 24 > triOffset
            || triVertexCount % 3 != 0
            || (long)triOffset + (long)triVertexCount * 16 > source.Length)
        {
            throw new InvalidDataException("FCAD 文件分段或包围盒校验失败。");
        }

        source.Position = metaOffset;
        var metaBytes = reader.ReadBytes(checked((int)metaLength));
        var meta = JsonSerializer.Deserialize<MetaEnvelope>(metaBytes, Json)
            ?? throw new InvalidDataException("FCAD 元数据为空或无效。");

        source.Position = lineOffset;
        var lines = new FcadBinaryLine[lineCount];
        for (uint i = 0; i < lineCount; i++)
        {
            float x1 = reader.ReadSingle();
            float y1 = reader.ReadSingle();
            float x2 = reader.ReadSingle();
            float y2 = reader.ReadSingle();
            uint rgba = reader.ReadUInt32();
            uint flags = reader.ReadUInt32();
            lines[i] = new(x1, y1, x2, y2, rgba, flags);
        }

        source.Position = triOffset;
        var triangles = new FcadBinaryVertex[triVertexCount];
        for (uint i = 0; i < triVertexCount; i++)
        {
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            uint rgba = reader.ReadUInt32();
            uint layerId = reader.ReadUInt32();
            triangles[i] = new(x, y, rgba, layerId);
        }

        return new()
        {
            OriginX = originX,
            OriginY = originY,
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY,
            Layers = meta.Layers,
            Texts = meta.Texts,
            Stats = meta.Stats,
            Lines = lines,
            Triangles = triangles
        };
    }
}
