using System.Security.Cryptography;
using FastCADStudio.Compiler;
using FastCADStudio.History;

namespace FastCADStudio.Host;

internal static class WebPackageExporter
{
    private const string ResourceName = "FastCADStudio.ViewerTemplate";
    private static Stream OpenTemplate() => typeof(WebPackageExporter).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException("缺少独立网页查看器模板，请先重新构建前端资源。");

    public static void WriteSingle(HistoryRepository history, string id, string path)
    {
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
            {
                using var template = new StreamReader(OpenTemplate());
                string html = template.ReadToEnd();
                int head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
                if (head < 0) throw new InvalidDataException("独立网页模板缺少 </head> 标签。");
                output.Write(System.Text.Encoding.UTF8.GetBytes(html[..head]));
                output.Write("<script>window.__FCAD_EMBEDDED_BASE64__=\""u8);
                using (var transform = new ToBase64Transform())
                using (var base64 = new CryptoStream(output, transform, CryptoStreamMode.Write, leaveOpen: true))
                    history.CopyModel(id, base64);
                output.Write("\";</script>"u8);
                output.Write(System.Text.Encoding.UTF8.GetBytes(html[head..]));
            }
            File.Move(staged, path, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    public static void WriteFolder(HistoryRepository history, string id, string folder)
    {
        string modelPath = Path.Combine(folder, "model.fcad");
        string htmlPath = Path.Combine(folder, "index.html");
        if (File.Exists(modelPath) || File.Exists(htmlPath))
            throw new IOException("目标文件夹中已存在 index.html 或 model.fcad，请选择空目录。");

        var staging = Directory.CreateDirectory(Path.Combine(folder, ".fastcad-export-" + Guid.NewGuid().ToString("N")));
        string modelStage = Path.Combine(staging.FullName, "model.fcad");
        string htmlStage = Path.Combine(staging.FullName, "index.html");
        bool modelInstalled = false;
        try
        {
            using (var output = File.Create(modelStage)) history.CopyModel(id, output);
            using (var template = OpenTemplate())
            using (var output = File.Create(htmlStage))
                template.CopyTo(output);
            File.Move(modelStage, modelPath);
            modelInstalled = true;
            File.Move(htmlStage, htmlPath);
        }
        catch
        {
            if (modelInstalled) File.Delete(modelPath);
            throw;
        }
        finally { staging.Delete(recursive: true); }
    }

    public static int WriteTilesFolder(HistoryRepository history, string id, string folder, int maxZoom = 4)
    {
        string htmlPath = Path.Combine(folder, "index.html");
        string manifestPath = Path.Combine(folder, "tilemap.json");
        string tilesPath = Path.Combine(folder, "tiles");
        if (File.Exists(htmlPath) || File.Exists(manifestPath) || Directory.Exists(tilesPath))
            throw new IOException("目标文件夹中已存在 index.html、tilemap.json 或 tiles 目录，请选择空目录。");

        var item = history.Get(id);
        var modelPath = history.ModelPath(id);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("已编译的模型文件不存在，请重新导入原 CAD 图纸。");

        var model = FcadReader.Read(modelPath);
        string title = string.IsNullOrWhiteSpace(item.DisplayTitle) ? item.SourceName : item.DisplayTitle;
        var staging = Directory.CreateDirectory(Path.Combine(folder, ".fastcad-tiles-" + Guid.NewGuid().ToString("N")));
        string htmlStage = Path.Combine(staging.FullName, "index.html");
        string manifestStage = Path.Combine(staging.FullName, "tilemap.json");
        string tilesStage = Path.Combine(staging.FullName, "tiles");

        bool tilesMoved = false, manifestMoved = false;
        try
        {
            var manifest = TilePyramidGenerator.Generate(model, staging.FullName, title, maxZoom);
            using (var reader = new StreamReader(OpenTemplate()))
            {
                string html = reader.ReadToEnd();
                int head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
                if (head < 0) throw new InvalidDataException("独立网页模板缺少 </head> 标签。");
                string injected = string.Concat(html.AsSpan(0, head),
                    "<script>window.__FCAD_VIEW_MODE__=\"tiles\";</script>",
                    html.AsSpan(head));
                File.WriteAllText(htmlStage, injected, System.Text.Encoding.UTF8);
            }

            Directory.Move(tilesStage, tilesPath);
            tilesMoved = true;
            File.Move(manifestStage, manifestPath);
            manifestMoved = true;
            File.Move(htmlStage, htmlPath);
            return manifest.TileCount;
        }
        catch
        {
            if (manifestMoved && File.Exists(manifestPath)) File.Delete(manifestPath);
            if (tilesMoved && Directory.Exists(tilesPath)) Directory.Delete(tilesPath, recursive: true);
            throw;
        }
        finally
        {
            if (staging.Exists) staging.Delete(recursive: true);
        }
    }
}
