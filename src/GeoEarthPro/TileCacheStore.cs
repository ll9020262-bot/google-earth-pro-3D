using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace GeoEarthPro;

public sealed class TileCacheStore : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _dbLocks = new();
    private readonly ConcurrentDictionary<string, bool> _initializedDbs = new();

    private string _cacheRoot;
    private CacheStorageFormat _storageFormat;

    public TileCacheStore(string cacheRoot, CacheStorageFormat storageFormat)
    {
        _cacheRoot = cacheRoot;
        _storageFormat = storageFormat;
        EnsureRootExists();
    }

    public void UpdateConfiguration(string cacheRoot, CacheStorageFormat storageFormat)
    {
        _cacheRoot = cacheRoot;
        _storageFormat = storageFormat;
        _initializedDbs.Clear();
        EnsureRootExists();
    }

    private void EnsureRootExists()
    {
        if (!string.IsNullOrWhiteSpace(_cacheRoot))
        {
            Directory.CreateDirectory(_cacheRoot);
        }
    }

    public async Task<byte[]?> GetTileAsync(string sourceId, int z, int x, int y)
    {
        if (_storageFormat == CacheStorageFormat.FolderZXY)
        {
            return await GetFromFolderAsync(sourceId, z, x, y);
        }
        return await GetFromSqliteAsync(sourceId, z, x, y);
    }

    public async Task<bool> TileExistsAsync(string sourceId, int z, int x, int y)
    {
        if (_storageFormat == CacheStorageFormat.FolderZXY)
        {
            var path = GetTileFilePath(sourceId, z, x, y, out var altPath);
            return File.Exists(path) || File.Exists(altPath);
        }

        var dbPath = GetSqlitePath(sourceId);
        if (!File.Exists(dbPath))
        {
            return false;
        }

        try
        {
            EnsureSqliteInitialized(dbPath, sourceId);
            int tmsY = (1 << z) - 1 - y;
            await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM tiles WHERE zoom_level = $z AND tile_column = $x AND tile_row = $y LIMIT 1;";
            cmd.Parameters.AddWithValue("$z", z);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", tmsY);
            var res = await cmd.ExecuteScalarAsync();
            return res != null;
        }
        catch
        {
            return false;
        }
    }

    public async Task SaveTileAsync(string sourceId, int z, int x, int y, byte[] data, string contentType)
    {
        if (data == null || data.Length == 0) return;

        if (_storageFormat == CacheStorageFormat.FolderZXY)
        {
            await SaveToFolderAsync(sourceId, z, x, y, data, contentType);
        }
        else
        {
            await SaveToSqliteAsync(sourceId, z, x, y, data);
        }
    }

    private string GetTileFilePath(string sourceId, int z, int x, int y, out string altPath)
    {
        string dir = Path.Combine(_cacheRoot, sourceId, z.ToString(), x.ToString());
        string jpgPath = Path.Combine(dir, $"{y}.jpg");
        string pngPath = Path.Combine(dir, $"{y}.png");
        altPath = pngPath;
        return jpgPath;
    }

    private async Task<byte[]?> GetFromFolderAsync(string sourceId, int z, int x, int y)
    {
        var jpgPath = GetTileFilePath(sourceId, z, x, y, out var pngPath);
        try
        {
            if (File.Exists(jpgPath))
                return await File.ReadAllBytesAsync(jpgPath);
            if (File.Exists(pngPath))
                return await File.ReadAllBytesAsync(pngPath);
        }
        catch
        {
            // Ignore transient read race
        }
        return null;
    }

    private async Task SaveToFolderAsync(string sourceId, int z, int x, int y, byte[] data, string contentType)
    {
        try
        {
            string ext = contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpg";
            string dir = Path.Combine(_cacheRoot, sourceId, z.ToString(), x.ToString());
            Directory.CreateDirectory(dir);
            string finalPath = Path.Combine(dir, $"{y}.{ext}");
            string tempPath = Path.Combine(dir, $"{y}.{ext}.{Guid.NewGuid():N}.tmp");

            await File.WriteAllBytesAsync(tempPath, data);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            // Ignore concurrent write collision
        }
    }

    private string GetSqlitePath(string sourceId)
    {
        Directory.CreateDirectory(_cacheRoot);
        return Path.Combine(_cacheRoot, $"{sourceId}.mbtiles");
    }

    private void EnsureSqliteInitialized(string dbPath, string sourceId)
    {
        if (_initializedDbs.ContainsKey(dbPath)) return;

        var dbLock = _dbLocks.GetOrAdd(dbPath, _ => new SemaphoreSlim(1, 1));
        dbLock.Wait();
        try
        {
            if (_initializedDbs.ContainsKey(dbPath)) return;

            using var conn = new SqliteConnection($"Data Source={dbPath};Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS metadata (name TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE IF NOT EXISTS tiles (
                    zoom_level INTEGER,
                    tile_column INTEGER,
                    tile_row INTEGER,
                    tile_data BLOB,
                    PRIMARY KEY (zoom_level, tile_column, tile_row)
                );
                INSERT OR IGNORE INTO metadata (name, value) VALUES ('name', $name);
                INSERT OR IGNORE INTO metadata (name, value) VALUES ('format', 'jpg');
                INSERT OR IGNORE INTO metadata (name, value) VALUES ('type', 'baselayer');
                INSERT OR IGNORE INTO metadata (name, value) VALUES ('version', '1.3');
            ";
            cmd.Parameters.AddWithValue("$name", sourceId);
            cmd.ExecuteNonQuery();

            _initializedDbs[dbPath] = true;
        }
        finally
        {
            dbLock.Release();
        }
    }

    private async Task<byte[]?> GetFromSqliteAsync(string sourceId, int z, int x, int y)
    {
        var dbPath = GetSqlitePath(sourceId);
        if (!File.Exists(dbPath)) return null;

        try
        {
            EnsureSqliteInitialized(dbPath, sourceId);
            int tmsY = (1 << z) - 1 - y;

            await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT tile_data FROM tiles WHERE zoom_level = $z AND tile_column = $x AND tile_row = $y LIMIT 1;";
            cmd.Parameters.AddWithValue("$z", z);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", tmsY);

            var result = await cmd.ExecuteScalarAsync();
            return result as byte[];
        }
        catch
        {
            return null;
        }
    }

    private async Task SaveToSqliteAsync(string sourceId, int z, int x, int y, byte[] data)
    {
        var dbPath = GetSqlitePath(sourceId);
        EnsureSqliteInitialized(dbPath, sourceId);

        var dbLock = _dbLocks.GetOrAdd(dbPath, _ => new SemaphoreSlim(1, 1));
        await dbLock.WaitAsync();
        try
        {
            int tmsY = (1 << z) - 1 - y;
            await using var conn = new SqliteConnection($"Data Source={dbPath};Cache=Shared");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO tiles (zoom_level, tile_column, tile_row, tile_data)
                VALUES ($z, $x, $y, $data);";
            cmd.Parameters.AddWithValue("$z", z);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", tmsY);
            cmd.Parameters.AddWithValue("$data", data);
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Ignore write errors
        }
        finally
        {
            dbLock.Release();
        }
    }

    public void Dispose()
    {
        foreach (var sem in _dbLocks.Values)
        {
            sem.Dispose();
        }
        _dbLocks.Clear();
    }
}
