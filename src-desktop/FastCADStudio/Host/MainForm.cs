using System.Text.Json;
using System.Text.Json.Serialization;
using FastCADStudio.History;
using FastCADStudio.Compiler;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FastCADStudio.Host;

internal sealed class MainForm : Form
{
    private const string AppHost = "app.fcad.local";
    private const string ExternalTilesHost = "ext-tiles.fcad.local";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(17, 22, 25) };
    private readonly Queue<string> _pendingPaths = new();
    private readonly Queue<string> _pendingTilePaths = new();
    private readonly HistoryRepository _history;
    private readonly RpcBridge _bridge;
    private bool _ready;

    public MainForm(string[] args)
    {
        Text = "FastCADStudio · 极速 CAD 看图与转换工具";
        MinimumSize = new Size(720, 500);
        Size = new Size(1280, 820);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = _web.DefaultBackgroundColor;
        _history = new(AppContext.BaseDirectory, new CadCompiler(Environment.GetEnvironmentVariable("FASTCAD_ODA_CONVERTER")));
        _bridge = new(this, _history, MapExternalTilesFolder);

        foreach (var arg in args) EnqueueSupportedPath(arg);

        Controls.Add(_web);
        EnableFileDrop(this);
        EnableFileDrop(_web);
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        };
        Shown += async (_, _) => await InitializeAsync();
    }

    public string MapExternalTilesFolder(string path)
    {
        string full = Path.GetFullPath(path);
        string manifestPath = Directory.Exists(full) ? Path.Combine(full, "tilemap.json") : full;
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("未找到瓦片清单文件 tilemap.json。", manifestPath);

        string folder = Path.GetDirectoryName(manifestPath)
            ?? throw new InvalidDataException("无法解析瓦片清单所在目录。");
        var core = _web.CoreWebView2 ?? throw new InvalidOperationException("WebView2 尚未初始化完成。");
        core.SetVirtualHostNameToFolderMapping(ExternalTilesHost, folder, CoreWebView2HostResourceAccessKind.Allow);
        return $"https://{ExternalTilesHost}/{Uri.EscapeDataString(Path.GetFileName(manifestPath))}?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }

    private async Task InitializeAsync()
    {
        try
        {
            var webDirectory = Path.Combine(AppContext.BaseDirectory, "web");
            if (!File.Exists(Path.Combine(webDirectory, "index.html"))) throw new FileNotFoundException("缺少内置前端查看器资源。");
            var profile = Path.Combine(_history.DataDirectory, "webview2");
            var options = new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update --disable-gpu-shader-disk-cache");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile, options: options);
            await _web.EnsureCoreWebView2Async(environment);
            if (IsDisposed) return;

            _web.AllowExternalDrop = true;
            var core = _web.CoreWebView2;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            core.SetVirtualHostNameToFolderMapping(AppHost, webDirectory, CoreWebView2HostResourceAccessKind.Deny);
            core.SetVirtualHostNameToFolderMapping("data.fcad.local", _history.DataDirectory, CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!IsAppSource(e.Uri)) e.Cancel = true;
                else _ready = false;
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, e) =>
            {
                _ready = e.IsSuccess;
                if (_ready) FlushPaths();
            };
            core.WebMessageReceived += ReceiveRpc;
            core.Navigate($"https://{AppHost}/index.html");
        }
        catch (Exception error) when (!IsDisposed)
        {
            MessageBox.Show(this, $"WebView2 查看器启动失败。\n\n{error.Message}",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private async void ReceiveRpc(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsAppSource(args.Source)) return;
        string? id = null;
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var request = message.RootElement;
            if (request.TryGetProperty("event", out var kind) && kind.GetString() == "droppedCadFiles")
            {
                if (args.AdditionalObjects is { } files)
                {
                    foreach (var file in files.OfType<CoreWebView2File>())
                        if (Path.IsPathFullyQualified(file.Path)) EnqueueSupportedPath(file.Path);
                    FlushPaths();
                }
                return;
            }
            id = request.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(id)) return;
            var method = request.GetProperty("method").GetString();
            var result = await _bridge.ExecuteAsync(method, request.GetProperty("params"));
            Post(new { id, ok = true, result, error = (string?)null });
        }
        catch (Exception error)
        {
            if (id is not null) Post(new { id, ok = false, result = (object?)null, error = error.Message });
        }
    }

    private void EnableFileDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) =>
        {
            e.Effect = e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Any(IsSupportedDropPath)
                ? DragDropEffects.Copy : DragDropEffects.None;
        };
        control.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths) return;
            foreach (var path in paths) EnqueueSupportedPath(path);
            FlushPaths();
        };
    }

    private void EnqueueSupportedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var full = Path.GetFullPath(path);
        if (IsCadPath(full))
        {
            _pendingPaths.Enqueue(full);
            return;
        }
        if (IsTileManifestPath(full))
        {
            _pendingTilePaths.Enqueue(full);
            return;
        }
        if (Directory.Exists(full))
        {
            var manifest = Path.Combine(full, "tilemap.json");
            if (File.Exists(manifest)) _pendingTilePaths.Enqueue(manifest);
        }
    }

    private void FlushPaths()
    {
        while (_ready && _pendingPaths.TryDequeue(out string? path))
            Post(new { @event = "openFileRequested", payload = new { path } });
        while (_ready && _pendingTilePaths.TryDequeue(out string? tilePath))
            Post(new { @event = "openTilePackageRequested", payload = new { path = tilePath } });
    }

    private void Post(object message)
    {
        if (!IsDisposed && _web.CoreWebView2 is { } core)
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private static bool IsAppSource(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && uri.Host == AppHost && uri.IsDefaultPort;

    private static bool IsCadPath(string path) => Path.GetExtension(path).ToLowerInvariant() is ".dwg" or ".dxf";

    private static bool IsTileManifestPath(string path) =>
        Path.GetFileName(path).Equals("tilemap.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedDropPath(string path) =>
        IsCadPath(path) || IsTileManifestPath(path) || (Directory.Exists(path) && File.Exists(Path.Combine(path, "tilemap.json")));
}
