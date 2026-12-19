using System;
using System.IO;
using System.Text.Json;

namespace GeoEarthPro;

public enum CacheOperationMode
{
    HybridAutoCache = 0, // Online + auto-save viewed tiles (Cache-First)
    OfflineOnly = 1,     // 100% offline from selected cache folder
    OnlineRefresh = 2    // Download fresh tiles and update cache
}

public enum CacheStorageFormat
{
    FolderZXY = 0,       // Standard Z/X/Y image files (SAS.Planet compatible)
    SqliteMbtiles = 1    // Single .mbtiles SQLite database per source
}

public class AppSettings
{
    public string CacheDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "GeoEarthPro_Cache");

    public CacheOperationMode OperationMode { get; set; } = CacheOperationMode.HybridAutoCache;
    public CacheStorageFormat StorageFormat { get; set; } = CacheStorageFormat.FolderZXY;
    public string ActiveSource { get; set; } = "google_sat";
    public bool ShowLabelsOverlay { get; set; } = true;
    public bool ShowCoverageOverlay { get; set; } = false;

    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null && !string.IsNullOrWhiteSpace(loaded.CacheDirectory))
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to default settings
        }

        var defaults = new AppSettings();
        Directory.CreateDirectory(defaults.CacheDirectory);
        return defaults;
    }

    public void Save()
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(this, options);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors on read-only folders
        }
    }
}
