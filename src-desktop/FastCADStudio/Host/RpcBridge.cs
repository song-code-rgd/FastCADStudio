using System.Text.Json;
using FastCADStudio.Compiler;
using FastCADStudio.History;

namespace FastCADStudio.Host;

internal sealed class RpcBridge(Form owner, HistoryRepository history, Func<string, string> mapExternalTiles)
{
    public async Task<object?> ExecuteAsync(string? method, JsonElement args)
    {
        switch (method)
        {
            case "pickAndOpenCadFile":
                using (var picker = new OpenFileDialog
                {
                    Title = "打开 CAD 图纸",
                    Filter = "CAD 图纸 (*.dwg;*.dxf)|*.dwg;*.dxf|DWG 图纸 (*.dwg)|*.dwg|DXF 图纸 (*.dxf)|*.dxf",
                    CheckFileExists = true,
                    RestoreDirectory = true
                })
                {
                    if (picker.ShowDialog(owner) != DialogResult.OK) return null;
                    return ImportResponse(await Task.Run(() => history.Import(picker.FileName)));
                }
            case "openCadPath":
                return ImportResponse(await Task.Run(() => history.Import(RequiredString(args, "path"), OptionalString(args, "conflictAction"))));
            case "listHistory":
                return await Task.Run(() => history.List(OptionalString(args, "keyword"), OptionalInt(args, "limit", 200)));
            case "openHistoryItem":
                return await Task.Run(() => history.Open(RequiredString(args, "id")));
            case "updateHistoryMeta":
                return await Task.Run(() => history.UpdateMetadata(RequiredString(args, "id"),
                    OptionalString(args, "displayTitle"), OptionalString(args, "remark"), OptionalString(args, "tags"),
                    args.TryGetProperty("isPinned", out var pinned) ? pinned.GetBoolean() : null));
            case "saveHistoryThumbnail":
                return await Task.Run(() =>
                {
                    var base64 = RequiredString(args, "base64Webp");
                    if (base64.Length > 2_700_000) throw new InvalidDataException("缩略图体积过大。");
                    return new { thumbUrl = history.SaveThumbnail(RequiredString(args, "id"), Convert.FromBase64String(base64)) };
                });
            case "saveHistoryViewState":
                await Task.Run(() => history.SaveViewState(RequiredString(args, "id"), args.GetProperty("camX").GetDouble(),
                    args.GetProperty("camY").GetDouble(), args.GetProperty("camZoom").GetDouble(),
                    args.GetProperty("hiddenLayers").EnumerateArray().Select(layer => layer.GetInt32())));
                return new { };
            case "deleteHistoryItem":
                await Task.Run(() => history.Delete(RequiredString(args, "id")));
                return new { };
            case "exportWebPackage":
                return await ExportAsync(RequiredString(args, "id"), RequiredString(args, "mode"));
            case "generateBenchmarkSample":
                return ImportResponse(await Task.Run(() => history.GenerateBenchmark(OptionalInt(args, "lineCount", BenchmarkGenerator.DefaultLineCount))));
            case "generateTiles":
                return await Task.Run(() => history.GenerateTiles(RequiredString(args, "id"), OptionalInt(args, "maxZoom", 4)));
            case "pickTilePackage":
                using (var picker = new OpenFileDialog
                {
                    Title = "选择瓦片包清单 (tilemap.json)",
                    Filter = "瓦片包清单 (tilemap.json)|tilemap.json|JSON 文件 (*.json)|*.json",
                    CheckFileExists = true,
                    RestoreDirectory = true
                })
                {
                    if (picker.ShowDialog(owner) != DialogResult.OK) return null;
                    return OpenTileManifest(picker.FileName);
                }
            case "openTilePackagePath":
                return OpenTileManifest(RequiredString(args, "path"));
            default:
                throw new ArgumentException($"未知的 RPC 方法“{method}”。");
        }
    }

    private object OpenTileManifest(string path)
    {
        string full = Path.GetFullPath(path);
        string manifestPath = Directory.Exists(full) ? Path.Combine(full, "tilemap.json") : full;
        string folder = Path.GetDirectoryName(manifestPath) ?? full;
        string title = Path.GetFileName(folder);
        string tileMapUrl = mapExternalTiles(manifestPath);
        return new { tileMapUrl, title, folderPath = folder };
    }

    private async Task<object?> ExportAsync(string id, string mode)
    {
        if (mode == "singleHtml")
        {
            using var dialog = new SaveFileDialog
            {
                Title = "导出单文件网页查看器",
                Filter = "HTML 网页 (*.html)|*.html",
                FileName = "drawing.html",
                DefaultExt = "html",
                OverwritePrompt = true,
                RestoreDirectory = true
            };
            if (dialog.ShowDialog(owner) != DialogResult.OK) return null;
            var path = dialog.FileName;
            await Task.Run(() => WebPackageExporter.WriteSingle(history, id, path));
            return new { outputPath = path };
        }

        if (mode == "folder")
        {
            using var picker = new FolderBrowserDialog { Description = "选择导出文件夹（将生成 index.html 与 model.fcad）", UseDescriptionForTitle = true };
            if (picker.ShowDialog(owner) != DialogResult.OK) return null;
            var folder = picker.SelectedPath;
            await Task.Run(() => WebPackageExporter.WriteFolder(history, id, folder));
            return new { outputPath = folder };
        }

        if (mode == "tiles")
        {
            using var picker = new FolderBrowserDialog { Description = "选择金字塔瓦片网页包导出目录（将生成 index.html、tilemap.json 与 tiles/）", UseDescriptionForTitle = true };
            if (picker.ShowDialog(owner) != DialogResult.OK) return null;
            var folder = picker.SelectedPath;
            int tileCount = await Task.Run(() => WebPackageExporter.WriteTilesFolder(history, id, folder));
            return new { outputPath = folder, tileCount };
        }

        throw new ArgumentException("导出模式仅支持 singleHtml、folder 或 tiles。", nameof(mode));
    }

    private static object ImportResponse(ImportResult result) => result.Status == "conflict"
        ? new { result.Status, result.Existing, result.NewFileHash, result.SourcePath, result.SourceName }
        : new { result.Status, result.Item, result.ModelUrl, result.Deduplicated };

    private static string RequiredString(JsonElement args, string key) =>
        OptionalString(args, key) ?? throw new ArgumentException($"缺少必填参数“{key}”。");

    private static string? OptionalString(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static int OptionalInt(JsonElement args, string key, int fallback) =>
        args.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt32() : fallback;
}
