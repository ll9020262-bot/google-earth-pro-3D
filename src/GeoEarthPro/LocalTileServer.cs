using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace GeoEarthPro;

public sealed class LocalTileServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly HttpClient _httpClient;
    private readonly TileCacheStore _cacheStore;
    private readonly string _wwwrootPath;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _coverageCachedPng;
    private readonly byte[] _transparentPng;

    private long _cacheHits;
    private long _savedTiles;
    private long _offlineMisses;
    private int _serverCounter;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public volatile CacheOperationMode Mode;

    public long CacheHits => Interlocked.Read(ref _cacheHits);
    public long SavedTiles => Interlocked.Read(ref _savedTiles);
    public long OfflineMisses => Interlocked.Read(ref _offlineMisses);

    public event Action? StatsChanged;

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".svg"] = "image/svg+xml",
        [".wasm"] = "application/wasm",
        [".glb"] = "model/gltf-binary",
        [".gltf"] = "model/gltf+json",
        [".xml"] = "application/xml",
        [".kml"] = "application/vnd.google-earth.kml+xml",
        [".kmz"] = "application/vnd.google-earth.kmz",
        [".txt"] = "text/plain; charset=utf-8",
        [".woff2"] = "font/woff2",
        [".woff"] = "font/woff",
        [".ttf"] = "font/ttf"
    };

    public LocalTileServer(string wwwrootPath, TileCacheStore cacheStore, CacheOperationMode initialMode)
    {
        _wwwrootPath = wwwrootPath;
        _cacheStore = cacheStore;
        Mode = initialMode;

        Port = GetFreeTcpPort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"{BaseUrl}/");

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");

        _coverageCachedPng = BuildCoverageTilePng(true);
        _transparentPng = BuildCoverageTilePng(false);
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    public void ResetStats()
    {
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _savedTiles, 0);
        Interlocked.Exchange(ref _offlineMisses, 0);
        StatsChanged?.Invoke();
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(context), ct);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Keep listening
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;

        res.Headers["Access-Control-Allow-Origin"] = "*";

        try
        {
            string rawPath = req.Url?.AbsolutePath ?? "/";

            if (rawPath.StartsWith("/tiles/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleTileRequestAsync(rawPath, res);
                return;
            }

            if (rawPath.StartsWith("/coverage/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleCoverageRequestAsync(rawPath, res);
                return;
            }

            await HandleStaticFileAsync(rawPath, res);
        }
        catch
        {
            try
            {
                res.StatusCode = 500;
            }
            catch { }
        }
        finally
        {
            try
            {
                res.OutputStream.Close();
            }
            catch { }
        }
    }

    private async Task HandleTileRequestAsync(string rawPath, HttpListenerResponse res)
    {
        // Format: /tiles/{source}/{z}/{x}/{y}
        var parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 ||
            !int.TryParse(parts[2], out int z) ||
            !int.TryParse(parts[3], out int x) ||
            !int.TryParse(parts[4], out int y))
        {
            res.StatusCode = 400;
            return;
        }

        string source = parts[1];
        var currentMode = Mode;

        // 1. Check local cache first (for Hybrid & Offline modes)
        if (currentMode != CacheOperationMode.OnlineRefresh)
        {
            var cached = await _cacheStore.GetTileAsync(source, z, x, y);
            if (cached != null && cached.Length > 0)
            {
                Interlocked.Increment(ref _cacheHits);
                StatsChanged?.Invoke();

                res.StatusCode = 200;
                res.ContentType = DetectImageContentType(cached);
                res.Headers["X-GeoCache"] = "HIT";
                res.Headers["Cache-Control"] = "no-store";
                res.ContentLength64 = cached.Length;
                await res.OutputStream.WriteAsync(cached);
                return;
            }
        }

        // 2. If strictly Offline mode, return 404 without touching the internet
        if (currentMode == CacheOperationMode.OfflineOnly)
        {
            Interlocked.Increment(ref _offlineMisses);
            StatsChanged?.Invoke();
            res.StatusCode = 404;
            res.Headers["X-GeoCache"] = "OFFLINE-MISS";
            return;
        }

        // 3. Download from upstream online source & save automatically to active cache folder
        string? upstreamUrl = BuildUpstreamUrl(source, z, x, y);
        if (string.IsNullOrEmpty(upstreamUrl))
        {
            res.StatusCode = 404;
            return;
        }

        try
        {
            using var response = await _httpClient.GetAsync(upstreamUrl, _cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                res.StatusCode = (int)response.StatusCode;
                return;
            }

            byte[] data = await response.Content.ReadAsByteArrayAsync(_cts.Token);
            if (data.Length == 0)
            {
                res.StatusCode = 404;
                return;
            }

            string contentType = response.Content.Headers.ContentType?.MediaType ?? DetectImageContentType(data);

            // Auto-cache every viewed/clarified tile to user's selected folder
            await _cacheStore.SaveTileAsync(source, z, x, y, data, contentType);
            Interlocked.Increment(ref _savedTiles);
            StatsChanged?.Invoke();

            res.StatusCode = 200;
            res.ContentType = contentType;
            res.Headers["X-GeoCache"] = "ONLINE-SAVED";
            res.Headers["Cache-Control"] = "no-store";
            res.ContentLength64 = data.Length;
            await res.OutputStream.WriteAsync(data);
        }
        catch
        {
            // Fallback to cache if OnlineRefresh failed due to network drop
            if (currentMode == CacheOperationMode.OnlineRefresh)
            {
                var fallback = await _cacheStore.GetTileAsync(source, z, x, y);
                if (fallback != null && fallback.Length > 0)
                {
                    res.StatusCode = 200;
                    res.ContentType = DetectImageContentType(fallback);
                    res.ContentLength64 = fallback.Length;
                    await res.OutputStream.WriteAsync(fallback);
                    return;
                }
            }
            res.StatusCode = 502;
        }
    }

    private async Task HandleCoverageRequestAsync(string rawPath, HttpListenerResponse res)
    {
        // Format: /coverage/{source}/{z}/{x}/{y}
        var parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 ||
            !int.TryParse(parts[2], out int z) ||
            !int.TryParse(parts[3], out int x) ||
            !int.TryParse(parts[4], out int y))
        {
            res.StatusCode = 400;
            return;
        }

        string source = parts[1];
        bool exists = await _cacheStore.TileExistsAsync(source, z, x, y);
        byte[] payload = exists ? _coverageCachedPng : _transparentPng;

        res.StatusCode = 200;
        res.ContentType = "image/png";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = payload.Length;
        await res.OutputStream.WriteAsync(payload);
    }

    private async Task HandleStaticFileAsync(string rawPath, HttpListenerResponse res)
    {
        if (rawPath == "/" || string.IsNullOrWhiteSpace(rawPath))
        {
            rawPath = "/index.html";
        }

        string relative = Uri.UnescapeDataString(rawPath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(_wwwrootPath, relative));
        string rootFull = Path.GetFullPath(_wwwrootPath);

        // Prevent directory traversal
        if (!fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            res.StatusCode = 404;
            return;
        }

        string ext = Path.GetExtension(fullPath);
        res.ContentType = MimeTypes.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";

        byte[] bytes = await File.ReadAllBytesAsync(fullPath);
        res.StatusCode = 200;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
    }

    private string? BuildUpstreamUrl(string source, int z, int x, int y)
    {
        int s = Math.Abs(Interlocked.Increment(ref _serverCounter)) % 4;
        return source.ToLowerInvariant() switch
        {
            "google_sat" => $"https://mt{s}.google.com/vt/lyrs=s&x={x}&y={y}&z={z}",
            "google_hybrid" => $"https://mt{s}.google.com/vt/lyrs=y&x={x}&y={y}&z={z}",
            "google_labels" => $"https://mt{s}.google.com/vt/lyrs=h&x={x}&y={y}&z={z}",
            "esri_sat" => $"https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
            "osm" => $"https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            _ => null
        };
    }

    private static string DetectImageContentType(byte[] data)
    {
        if (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return "image/png";
        if (data.Length >= 4 && data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46)
            return "image/webp";
        return "image/jpeg";
    }

    private static byte[] BuildCoverageTilePng(bool isCached)
    {
        using var bmp = new Bitmap(isCached ? 256 : 1, isCached ? 256 : 1, PixelFormat.Format32bppArgb);
        if (isCached)
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.FromArgb(45, 0, 230, 118));
            using var pen = new Pen(Color.FromArgb(140, 0, 255, 136), 2);
            g.DrawRectangle(pen, 1, 1, 253, 253);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static int GetFreeTcpPort()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _httpClient.Dispose();
        _cts.Dispose();
    }
}
