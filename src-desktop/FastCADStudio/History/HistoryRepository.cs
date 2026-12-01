using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastCADStudio.Compiler;
using Microsoft.Data.Sqlite;

namespace FastCADStudio.History;

public sealed record HistoryItem(
    string Id, string FileHash, string SourceName, string? SourcePath, string DisplayTitle,
    string Remark, string Tags, bool IsPinned, long SourceSize, long FcadSize, int EntityCount,
    int LayerCount, double? LastCamX, double? LastCamY, double? LastCamZoom, int[] HiddenLayers,
    long CreatedAt, long UpdatedAt, long LastOpenedAt, string? ThumbUrl, string? TileMapUrl = null);

public sealed record HistoryListing(IReadOnlyList<HistoryItem> Items, long TotalFcadBytes);
public sealed record HistoryOpen(HistoryItem Item, string ModelUrl);
public sealed record ImportResult(string Status, HistoryItem? Item = null, string? ModelUrl = null,
    bool Deduplicated = false, HistoryItem? Existing = null, string? NewFileHash = null,
    string? SourcePath = null, string? SourceName = null);

public sealed class HistoryRepository
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS cad_history (
            id              TEXT PRIMARY KEY,
            file_hash       TEXT NOT NULL,
            source_name     TEXT NOT NULL,
            source_path     TEXT,
            display_title   TEXT NOT NULL,
            remark          TEXT NOT NULL DEFAULT '',
            tags            TEXT NOT NULL DEFAULT '',
            is_pinned       INTEGER NOT NULL DEFAULT 0,
            source_size     INTEGER NOT NULL DEFAULT 0,
            fcad_size       INTEGER NOT NULL DEFAULT 0,
            entity_count    INTEGER NOT NULL DEFAULT 0,
            layer_count     INTEGER NOT NULL DEFAULT 0,
            last_cam_x      REAL,
            last_cam_y      REAL,
            last_cam_zoom   REAL,
            hidden_layers   TEXT NOT NULL DEFAULT '[]',
            created_at      INTEGER NOT NULL,
            updated_at      INTEGER NOT NULL,
            last_opened_at  INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_history_hash ON cad_history(file_hash);
        CREATE INDEX IF NOT EXISTS idx_history_last_opened ON cad_history(is_pinned DESC, last_opened_at DESC);
        """;

    private const string Columns = """
        id, file_hash, source_name, source_path, display_title, remark, tags, is_pinned, source_size, fcad_size,
        entity_count, layer_count, last_cam_x, last_cam_y, last_cam_zoom, hidden_layers, created_at, updated_at, last_opened_at
        """;

    private readonly string _connectionString;
    private readonly CadCompiler _compiler;
    private readonly string _models;
    private readonly string _thumbs;
    private readonly string _tiles;
    public string DataDirectory { get; }

    public HistoryRepository(string appBase, CadCompiler? compiler = null)
    {
        _compiler = compiler ?? new();
        DataDirectory = Path.Combine(appBase, "data");
        _models = Path.Combine(DataDirectory, "models");
        _thumbs = Path.Combine(DataDirectory, "thumbs");
        _tiles = Path.Combine(DataDirectory, "tiles");
        Directory.CreateDirectory(_models);
        Directory.CreateDirectory(_thumbs);
        Directory.CreateDirectory(_tiles);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(DataDirectory, "history.db"),
            DefaultTimeout = 120
        }.ToString();

        using var connection = Connect();
        using (var schema = Command(connection, null, Schema)) schema.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        RecoverFiles(connection, transaction, _models, ".fcad");
        RecoverFiles(connection, transaction, _thumbs, ".webp");
        CleanupTempTileDirectories(_tiles);
        transaction.Commit();
    }

    public string ModelPath(string id) => Path.Combine(_models, SafeId(id) + ".fcad");
    public string ThumbnailPath(string id) => Path.Combine(_thumbs, SafeId(id) + ".webp");
    public string TilesDirectory(string id) => Path.Combine(_tiles, SafeId(id));
    public string TileMapPath(string id) => Path.Combine(TilesDirectory(id), "tilemap.json");
    private static string ModelUrl(string id) => $"https://data.fcad.local/models/{id}.fcad";
    private static string ThumbUrl(string id) => $"https://data.fcad.local/thumbs/{id}.webp";
    private static string TileMapUrl(string id) => $"https://data.fcad.local/tiles/{id}/tilemap.json";

    public ImportResult Import(string path, string? conflictAction = null)
    {
        if (conflictAction is not (null or "updateExisting" or "saveAsNew"))
            throw new ArgumentException("Choose updateExisting or saveAsNew.", nameof(conflictAction));

        path = Path.GetFullPath(path);
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".dwg", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("请选择 DWG 或 DXF 格式的 CAD 图纸。");

        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        string hash = Convert.ToHexStringLower(SHA256.HashData(source));
        string name = Path.GetFileName(path);
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var duplicate = FindByHash(connection, transaction, hash);
        if (duplicate is not null)
        {
            var opened = Touch(connection, transaction, duplicate);
            transaction.Commit();
            return opened;
        }

        var atPath = Select(connection, transaction, "WHERE source_path = $path COLLATE CADNOCASE ORDER BY created_at DESC, rowid DESC LIMIT 1",
            ("$path", path)).FirstOrDefault();
        if (atPath is not null && atPath.FileHash != hash && conflictAction is null)
        {
            transaction.Commit();
            return new("conflict", Existing: atPath, NewFileHash: hash, SourcePath: path, SourceName: name);
        }

        var replace = atPath is not null && (atPath.FileHash == hash || conflictAction == "updateExisting") ? atPath : null;
        var imported = StoreCompiled(connection, transaction, path, hash, name, source.Length, replace);
        ReclaimMemory();
        return imported;
    }

    public ImportResult GenerateBenchmark(int lineCount = BenchmarkGenerator.DefaultLineCount)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"FastCADStudio benchmark v1:{lineCount}")));
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var duplicate = FindByHash(connection, transaction, hash);
        if (duplicate is not null)
        {
            var opened = Touch(connection, transaction, duplicate);
            transaction.Commit();
            return opened;
        }

        var result = Store(connection, transaction, BenchmarkGenerator.Create(lineCount), hash,
            $"基准压测 · {lineCount:N0} 线", null, 0, null);
        ReclaimMemory();
        return result;
    }

    private ImportResult StoreCompiled(SqliteConnection connection, SqliteTransaction transaction, string path,
        string hash, string name, long sourceSize, HistoryItem? replace)
    {
        var model = _compiler.Compile(path);
        return Store(connection, transaction, model, hash, name, path, sourceSize, replace);
    }

    public HistoryListing List(string? keyword = null, int limit = 200)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction(deferred: true);
        var items = Select(connection, transaction, """
            WHERE $word = '' OR cad_contains(display_title, $word) OR cad_contains(source_name, $word)
                OR cad_contains(remark, $word) OR cad_contains(tags, $word)
            ORDER BY is_pinned DESC, last_opened_at DESC, rowid DESC LIMIT $limit
            """, ("$word", keyword?.Trim() ?? ""), ("$limit", Math.Clamp(limit, 1, 10_000)));
        using var command = Command(connection, transaction, "SELECT COALESCE(SUM(fcad_size), 0) FROM cad_history");
        var result = new HistoryListing(items, (long)command.ExecuteScalar()!);
        transaction.Commit();
        return result;
    }

    public HistoryOpen Open(string id)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var item = Required(connection, transaction, id);
        if (!File.Exists(ModelPath(id))) throw new FileNotFoundException("已编译的模型文件不存在，请重新导入原 CAD 图纸。");
        var opened = Touch(connection, transaction, item);
        transaction.Commit();
        return new(opened.Item!, opened.ModelUrl!);
    }

    public HistoryItem Get(string id)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction(deferred: true);
        var item = Required(connection, transaction, id);
        transaction.Commit();
        return item;
    }

    public TileBuildResult GenerateTiles(string id, int maxZoom = 4)
    {
        var item = Get(id);
        var modelPath = ModelPath(id);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("已编译的模型文件不存在，请重新导入原 CAD 图纸。");

        string title = string.IsNullOrWhiteSpace(item.DisplayTitle) ? item.SourceName : item.DisplayTitle;
        string targetDir = TilesDirectory(id);
        string stageDir = targetDir + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            int tileCount = GenerateTilesCore(modelPath, stageDir, title, maxZoom);
            TryDeleteDirectory(targetDir);
            Directory.Move(stageDir, targetDir);
            ReclaimMemory();
            return new(TileMapUrl(id) + "?v=" + tileCount + "-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), tileCount);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private static int GenerateTilesCore(string modelPath, string stageDir, string title, int maxZoom)
    {
        var data = FcadReader.Read(modelPath);
        return TilePyramidGenerator.Generate(data, stageDir, title, maxZoom).TileCount;
    }

    public HistoryItem UpdateMetadata(string id, string? displayTitle = null, string? remark = null,
        string? tags = null, bool? isPinned = null)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var current = Required(connection, transaction, id);
        var when = Math.Max(Now(), current.UpdatedAt + 1);
        using var command = Command(connection, transaction, """
            UPDATE cad_history SET display_title = COALESCE($title, display_title), remark = COALESCE($remark, remark),
                tags = COALESCE($tags, tags), is_pinned = COALESCE($pinned, is_pinned), updated_at = $when WHERE id = $id
            """, ("$id", id), ("$title", displayTitle?.Trim()), ("$remark", remark),
            ("$tags", tags?.Trim()), ("$pinned", isPinned), ("$when", when));
        command.ExecuteNonQuery();
        var updated = Required(connection, transaction, id);
        transaction.Commit();
        return updated;
    }

    public string SaveThumbnail(string id, byte[] webp)
    {
        if (webp.Length < 20 || webp.Length > 2_000_000
            || !webp.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !webp.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidDataException("缩略图必须是有效的 WebP 格式。");
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        _ = Required(connection, transaction, id);
        var path = ThumbnailPath(id);
        string staged = path + ".tmp";
        try
        {
            File.WriteAllBytes(staged, webp);
            File.Move(staged, path, overwrite: true);
            transaction.Commit();
        }
        finally { File.Delete(staged); }
        return ThumbUrl(id);
    }

    public void SaveViewState(string id, double camX, double camY, double camZoom, IEnumerable<int> hiddenLayers)
    {
        if (!double.IsFinite(camX) || !double.IsFinite(camY) || !double.IsFinite(camZoom) || camZoom <= 0)
            throw new ArgumentException("相机坐标必须为有限数值，且缩放倍率必须大于 0。");
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var item = Required(connection, transaction, id);
        var layers = hiddenLayers.Where(layer => layer >= 0 && layer < item.LayerCount).Distinct();
        using var command = Command(connection, transaction, """
            UPDATE cad_history SET last_cam_x = $x, last_cam_y = $y, last_cam_zoom = $z, hidden_layers = $layers WHERE id = $id
            """, ("$id", id), ("$x", camX), ("$y", camY), ("$z", camZoom), ("$layers", JsonSerializer.Serialize(layers)));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Delete(string id)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        _ = Required(connection, transaction, id);
        var modelPath = ModelPath(id);
        var thumbPath = ThumbnailPath(id);
        string modelTrash = modelPath + ".deleted", thumbTrash = thumbPath + ".deleted";
        bool modelMoved = false, thumbMoved = false;
        try
        {
            modelMoved = MoveIfPresent(modelPath, modelTrash);
            thumbMoved = MoveIfPresent(thumbPath, thumbTrash);
            using var command = Command(connection, transaction, "DELETE FROM cad_history WHERE id = $id", ("$id", id));
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            if (modelMoved) File.Move(modelTrash, modelPath);
            if (thumbMoved) File.Move(thumbTrash, thumbPath);
            throw;
        }
        TryCleanup(modelTrash);
        TryCleanup(thumbTrash);
        TryDeleteDirectory(TilesDirectory(id));
    }

    public void CopyModel(string id, Stream output)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        _ = Required(connection, transaction, id);
        using var model = File.OpenRead(ModelPath(id));
        model.CopyTo(output);
        transaction.Commit();
    }

    private ImportResult Store(SqliteConnection connection, SqliteTransaction transaction, FcadModel model,
        string hash, string name, string? sourcePath, long sourceSize, HistoryItem? replace)
    {
        string id = replace?.Id ?? Guid.NewGuid().ToString("N");
        string modelPath = ModelPath(id), thumbPath = ThumbnailPath(id);
        string staged = modelPath + ".tmp";
        string backupSuffix = ".previous-" + (replace?.FileHash ?? "new");
        string modelBackup = modelPath + backupSuffix, thumbBackup = thumbPath + backupSuffix;
        bool modelMoved = false, thumbMoved = false, installed = false;
        try
        {
            int entityCount = model.EntityCount;
            int layerCount = model.Layers.Count;
            FcadWriter.Write(staged, model);
            model.Lines.Clear();
            model.Lines.TrimExcess();
            model.Triangles.Clear();
            model.Triangles.TrimExcess();
            model.Texts.Clear();
            model.Texts.TrimExcess();

            long size = new FileInfo(staged).Length;
            long now = Math.Max(Now(), (replace?.UpdatedAt ?? 0) + 1);
            if (replace is null)
            {
                // A marker lets startup discard an uncommitted first model after an interrupted import.
                File.WriteAllBytes(modelBackup, []);
            }
            else
            {
                modelMoved = MoveIfPresent(modelPath, modelBackup);
                thumbMoved = MoveIfPresent(thumbPath, thumbBackup);
            }
            File.Move(staged, modelPath);
            installed = true;

            using var command = Command(connection, transaction, replace is null ? """
                INSERT INTO cad_history (id, file_hash, source_name, source_path, display_title, source_size, fcad_size,
                    entity_count, layer_count, created_at, updated_at, last_opened_at)
                VALUES ($id, $hash, $name, $path, $title, $sourceSize, $size, $entities, $layers, $now, $now, $now)
                """ : """
                UPDATE cad_history SET file_hash = $hash, source_name = $name, source_path = $path, source_size = $sourceSize,
                    fcad_size = $size, entity_count = $entities, layer_count = $layers,
                    last_cam_x = NULL, last_cam_y = NULL, last_cam_zoom = NULL, hidden_layers = '[]',
                    updated_at = $now, last_opened_at = $now WHERE id = $id
                """, ("$id", id), ("$hash", hash), ("$name", name), ("$path", sourcePath),
                ("$title", sourcePath is null ? name : Path.GetFileNameWithoutExtension(name)), ("$sourceSize", sourceSize),
                ("$size", size), ("$entities", entityCount), ("$layers", layerCount), ("$now", now));
            command.ExecuteNonQuery();
            var item = Required(connection, transaction, id);
            transaction.Commit();
            TryCleanup(modelBackup);
            TryCleanup(thumbBackup);
            if (replace is not null) TryDeleteDirectory(TilesDirectory(id));
            return new("opened", item, ModelUrl(id));
        }
        catch
        {
            if (installed) File.Delete(modelPath);
            if (modelMoved) File.Move(modelBackup, modelPath);
            if (thumbMoved) File.Move(thumbBackup, thumbPath);
            if (replace is null) TryCleanup(modelBackup);
            throw;
        }
        finally { TryCleanup(staged); }
    }

    private void RecoverFiles(SqliteConnection connection, SqliteTransaction transaction, string directory, string extension)
    {
        foreach (var file in Directory.EnumerateFiles(directory, $"*{extension}.*"))
        {
            string name = Path.GetFileName(file);
            int boundary = name.IndexOf(extension, StringComparison.Ordinal);
            if (boundary < 0 || !Guid.TryParseExact(name[..boundary], "N", out _)) continue;
            string id = name[..boundary];
            string suffix = name[(boundary + extension.Length)..];
            string original = Path.Combine(directory, id + extension);
            if (suffix == ".tmp") { TryCleanup(file); continue; }

            var item = Select(connection, transaction, "WHERE id = $id", ("$id", id)).FirstOrDefault();
            if (suffix == ".deleted")
            {
                if (item is null) TryCleanup(file);
                else File.Move(file, original, overwrite: true);
            }
            else if (suffix == ".previous-new")
            {
                if (item is null) TryCleanup(original);
                TryCleanup(file);
            }
            else if (suffix.StartsWith(".previous-", StringComparison.Ordinal))
            {
                if (item?.FileHash == suffix[".previous-".Length..]) File.Move(file, original, overwrite: true);
                else TryCleanup(file);
            }
        }
    }

    private static bool MoveIfPresent(string path, string destination)
    {
        if (!File.Exists(path)) return false;
        File.Move(path, destination, overwrite: true);
        return true;
    }

    private static void TryCleanup(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanupTempTileDirectories(string tilesRoot)
    {
        foreach (var dir in Directory.EnumerateDirectories(tilesRoot, "*.tmp-*"))
            TryDeleteDirectory(dir);
    }

    private HistoryItem? FindByHash(SqliteConnection connection, SqliteTransaction transaction, string hash) =>
        Select(connection, transaction, "WHERE file_hash = $hash ORDER BY last_opened_at DESC", ("$hash", hash))
            .FirstOrDefault(item => File.Exists(ModelPath(item.Id)));

    private static ImportResult Touch(SqliteConnection connection, SqliteTransaction transaction, HistoryItem item)
    {
        long opened = Math.Max(Now(), item.LastOpenedAt + 1);
        using var command = Command(connection, transaction, "UPDATE cad_history SET last_opened_at = $now WHERE id = $id",
            ("$now", opened), ("$id", item.Id));
        command.ExecuteNonQuery();
        return new("opened", item with { LastOpenedAt = opened }, ModelUrl(item.Id), true);
    }

    private HistoryItem Required(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        SafeId(id);
        return Select(connection, transaction, "WHERE id = $id", ("$id", id)).FirstOrDefault()
            ?? throw new KeyNotFoundException("该图纸记录已从历史库中移除。");
    }

    private List<HistoryItem> Select(SqliteConnection connection, SqliteTransaction transaction, string clause,
        params (string Key, object? Value)[] args)
    {
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cad_history {clause}", args);
        using var reader = command.ExecuteReader();
        var items = new List<HistoryItem>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            double? ReadDouble(int index) => reader.IsDBNull(index) ? null : reader.GetDouble(index);
            items.Add(new(id, reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetBoolean(7), reader.GetInt64(8),
                reader.GetInt64(9), reader.GetInt32(10), reader.GetInt32(11), ReadDouble(12), ReadDouble(13), ReadDouble(14),
                JsonSerializer.Deserialize<int[]>(reader.GetString(15)) ?? [], reader.GetInt64(16), reader.GetInt64(17),
                reader.GetInt64(18), File.Exists(ThumbnailPath(id)) ? ThumbUrl(id) : null,
                File.Exists(TileMapPath(id)) ? TileMapUrl(id) : null));
        }
        return items;
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.CreateCollation("CADNOCASE", (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b));
        connection.CreateFunction<string, string, bool>("cad_contains",
            (value, keyword) => value.Contains(keyword, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Key, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static void ReclaimMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }
    private static string SafeId(string id) => Guid.TryParseExact(id, "N", out _)
        ? id : throw new ArgumentException("Invalid drawing ID.", nameof(id));
}
