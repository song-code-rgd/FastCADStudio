# FastCADStudio

FastCADStudio is a portable CAD viewer and converter for 64-bit Windows. It opens DWG and DXF drawings, compiles them into its GPU-ready `.fcad` format, and renders them with WebGL 2. Use it to inspect drawings, keep project notes, and share an interactive browser viewer.

## Download and run

1. Download `FastCADStudio-win-x64.zip` from [GitHub Releases](https://github.com/song-code-rgd/FastCADStudio/releases).
2. Extract the entire ZIP to a writable folder. Keep the executable and its companion files together.
3. Run `FastCADStudio.exe` and open or drop a DWG or DXF file.

The Windows build requires the x64 .NET 10 Desktop Runtime and the Microsoft Edge WebView2 Runtime.

## What you can do

- Pan and zoom, fit the drawing to the window, toggle layers, and measure distances with endpoint snapping.
- Reopen drawings from a searchable local history with titles, tags, remarks, and pinned entries. Drawings with identical contents reuse the same compiled model.
- Export an interactive viewer as a self-contained HTML file or as a web package. Anyone with a WebGL 2 browser can open the self-contained HTML without installing FastCADStudio.

FastCADStudio stores its history, compiled drawings, thumbnails, and caches in a `data/` folder next to the executable. The release ZIP contains the application and its dependencies.

## Build from source

Install the .NET 10 SDK, Node.js 22.12 or later, and npm. From the repository root, run the following in PowerShell.

```powershell
Push-Location src-web
npm ci
npm run build
Pop-Location

dotnet test src-desktop/FastCADStudio.sln
dotnet publish src-desktop/FastCADStudio/FastCADStudio.csproj -c Release -r win-x64 --self-contained false -o dist/FastCADStudio
```

See [SPEC.md](SPEC.md) for the FCAD binary format and desktop viewer integration.
