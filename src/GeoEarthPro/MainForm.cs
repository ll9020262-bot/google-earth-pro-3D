using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GeoEarthPro;

public class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly TileCacheStore _cacheStore;
    private readonly LocalTileServer _tileServer;
    private readonly WebView2 _webView;

    private ToolStripComboBox _cmbMode = null!;
    private ToolStripComboBox _cmbSource = null!;
    private ToolStripComboBox _cmbStorage = null!;
    private ToolStripButton _btnLabels = null!;
    private ToolStripButton _btnCoverage = null!;
    private ToolStripButton _btnRuler = null!;
    private ToolStripTextBox _txtCoords = null!;

    private ToolStripStatusLabel _lblCacheFolder = null!;
    private ToolStripStatusLabel _lblStats = null!;
    private ToolStripStatusLabel _lblCoords = null!;

    private bool _isWebReady = false;
    private bool _isRulerActive = false;

    public MainForm()
    {
        _settings = AppSettings.Load();
        _cacheStore = new TileCacheStore(_settings.CacheDirectory, _settings.StorageFormat);

        string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _tileServer = new LocalTileServer(wwwroot, _cacheStore, _settings.OperationMode);
        _tileServer.StatsChanged += OnStatsChanged;
        _tileServer.Start();

        Text = "GeoEarth Pro - الكرة الأرضية (أونلاين / أوفلاين مع كاش تلقائي)";
        Width = 1360;
        Height = 840;
        StartPosition = FormStartPosition.CenterScreen;
        RightToLeft = RightToLeft.Yes;
        BackColor = Color.FromArgb(24, 26, 32);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(14, 16, 22)
        };

        BuildUi();
        Controls.Add(_webView);

        Load += async (_, _) => await InitializeWebViewAsync();
        FormClosing += (_, _) =>
        {
            _settings.Save();
            _tileServer.Dispose();
            _cacheStore.Dispose();
        };
    }

    private void BuildUi()
    {
        var toolStrip = new ToolStrip
        {
            Dock = DockStyle.Top,
            GripStyle = ToolStripGripStyle.Hidden,
            BackColor = Color.FromArgb(32, 36, 44),
            ForeColor = Color.White,
            Padding = new Padding(6, 4, 6, 4),
            Font = new Font("Segoe UI", 9.5f)
        };

        // 1. Operation Mode
        var lblMode = new ToolStripLabel("الوضع:") { ForeColor = Color.Gainsboro };
        _cmbMode = new ToolStripComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 190
        };
        _cmbMode.Items.AddRange(new object[]
        {
            "أونلاين + حفظ تلقائي",
            "أوفلاين بالكامل (من الكاش)",
            "أونلاين + تحديث الكاش"
        });
        _cmbMode.SelectedIndex = (int)_settings.OperationMode;
        _cmbMode.SelectedIndexChanged += async (_, _) =>
        {
            _settings.OperationMode = (CacheOperationMode)_cmbMode.SelectedIndex;
            _tileServer.Mode = _settings.OperationMode;
            _settings.Save();
            UpdateStatusLabels();
            await SyncMapLayersAsync();
        };

        // 2. Map Source
        var lblSource = new ToolStripLabel("الخريطة:") { ForeColor = Color.Gainsboro };
        _cmbSource = new ToolStripComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 155
        };
        _cmbSource.Items.AddRange(new object[]
        {
            "Google Satellite",
            "Google Hybrid",
            "Esri World Imagery",
            "OpenStreetMap"
        });
        _cmbSource.SelectedIndex = SourceIdToIndex(_settings.ActiveSource);
        _cmbSource.SelectedIndexChanged += async (_, _) =>
        {
            _settings.ActiveSource = IndexToSourceId(_cmbSource.SelectedIndex);
            _settings.Save();
            await SyncMapLayersAsync();
        };

        // 3. Cache Folder Selector
        var btnSelectCache = new ToolStripButton("📁 مجلد الكاش")
        {
            ForeColor = Color.FromArgb(120, 220, 255),
            ToolTipText = "اختيار مجلد حفظ وقراءة خرائط الأوفلاين"
        };
        btnSelectCache.Click += async (_, _) => await SelectCacheFolderAsync();

        // 4. Storage Format
        _cmbStorage = new ToolStripComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 135,
            ToolTipText = "طريقة تخزين البلاطات داخل مجلد الكاش"
        };
        _cmbStorage.Items.AddRange(new object[]
        {
            "ملفات Z/X/Y",
            "SQLite (.mbtiles)"
        });
        _cmbStorage.SelectedIndex = (int)_settings.StorageFormat;
        _cmbStorage.SelectedIndexChanged += async (_, _) =>
        {
            _settings.StorageFormat = (CacheStorageFormat)_cmbStorage.SelectedIndex;
            _cacheStore.UpdateConfiguration(_settings.CacheDirectory, _settings.StorageFormat);
            _settings.Save();
            await SyncMapLayersAsync();
        };

        // 5. Labels Overlay Toggle
        _btnLabels = new ToolStripButton("🏷️ التسميات والطرق")
        {
            CheckOnClick = true,
            Checked = _settings.ShowLabelsOverlay,
            ForeColor = Color.White
        };
        _btnLabels.CheckedChanged += async (_, _) =>
        {
            _settings.ShowLabelsOverlay = _btnLabels.Checked;
            _settings.Save();
            await SyncMapLayersAsync();
        };

        // 6. Coverage Overlay Toggle
        _btnCoverage = new ToolStripButton("🟩 التغطية المحفوظة")
        {
            CheckOnClick = true,
            Checked = _settings.ShowCoverageOverlay,
            ForeColor = Color.FromArgb(130, 255, 170),
            ToolTipText = "إظهار المناطق التي تم حفظها في الكاش باللون الأخضر"
        };
        _btnCoverage.CheckedChanged += async (_, _) =>
        {
            _settings.ShowCoverageOverlay = _btnCoverage.Checked;
            _settings.Save();
            await SyncMapLayersAsync();
        };

        // 7. Ruler Tool
        _btnRuler = new ToolStripButton("📏 قياس المسافة")
        {
            CheckOnClick = true,
            ForeColor = Color.Khaki
        };
        _btnRuler.CheckedChanged += async (_, _) =>
        {
            _isRulerActive = _btnRuler.Checked;
            await ExecuteJsAsync($"window.geoApp && window.geoApp.setRulerMode({(_isRulerActive ? "true" : "false")});");
        };

        // 8. Open KML / KMZ
        var btnKml = new ToolStripButton("📌 فتح KML/KMZ")
        {
            ForeColor = Color.White
        };
        btnKml.Click += async (_, _) => await OpenKmlFileAsync();

        // 9. Go To Coordinates
        _txtCoords = new ToolStripTextBox
        {
            Width = 140,
            Text = "15.3694, 44.1910",
            ToolTipText = "أدخل الإحداثيات: خط العرض, خط الطول"
        };
        _txtCoords.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await FlyToInputCoordinatesAsync();
            }
        };
        var btnGo = new ToolStripButton("انتقال")
        {
            ForeColor = Color.LightSkyBlue
        };
        btnGo.Click += async (_, _) => await FlyToInputCoordinatesAsync();

        toolStrip.Items.AddRange(new ToolStripItem[]
        {
            lblMode, _cmbMode,
            new ToolStripSeparator(),
            lblSource, _cmbSource,
            new ToolStripSeparator(),
            btnSelectCache, _cmbStorage,
            new ToolStripSeparator(),
            _btnLabels, _btnCoverage,
            new ToolStripSeparator(),
            _btnRuler, btnKml,
            new ToolStripSeparator(),
            _txtCoords, btnGo
        });

        // Status Strip
        var bar = new StatusStrip
        {
            Dock = DockStyle.Bottom,
            BackColor = Color.FromArgb(26, 29, 36),
            ForeColor = Color.Gainsboro,
            Font = new Font("Segoe UI", 9f)
        };

        _lblCacheFolder = new ToolStripStatusLabel
        {
            IsLink = true,
            LinkColor = Color.FromArgb(110, 210, 255),
            ToolTipText = "انقر لفتح مجلد الكاش في مستكشف ويندوز"
        };
        _lblCacheFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_settings.CacheDirectory);
                Process.Start("explorer.exe", _settings.CacheDirectory);
            }
            catch { }
        };

        _lblStats = new ToolStripStatusLabel
        {
            Spring = true,
            TextAlign = ContentAlignment.MiddleCenter
        };

        _lblCoords = new ToolStripStatusLabel
        {
            Text = "Lat: -- | Lon: -- | Alt: --",
            RightToLeft = RightToLeft.No
        };

        bar.Items.AddRange(new ToolStripItem[] { _lblCacheFolder, _lblStats, _lblCoords });

        Controls.Add(toolStrip);
        Controls.Add(bar);
        UpdateStatusLabels();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GeoEarthPro",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _webView.EnsureCoreWebView2Async(env);

            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            _webView.NavigationCompleted += async (_, e) =>
            {
                if (e.IsSuccess)
                {
                    _isWebReady = true;
                    await SyncMapLayersAsync();
                }
            };

            _webView.Source = new Uri($"{_tileServer.BaseUrl}/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"تعذر تشغيل محرك العرض WebView2:
{ex.Message}

تأكد من وجود Microsoft Edge WebView2 Runtime على الجهاز.",
                "خطأ في التشغيل",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "telemetry")
            {
                string text = root.GetProperty("text").GetString() ?? "";
                BeginInvoke(() => _lblCoords.Text = text);
            }
        }
        catch { }
    }

    private async Task SelectCacheFolderAsync()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "اختر مجلد الكاش لحفظ وقراءة خرائط الأوفلاين",
            SelectedPath = _settings.CacheDirectory,
            UseDescriptionForTitle = true
        };

        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _settings.CacheDirectory = dlg.SelectedPath;
            _cacheStore.UpdateConfiguration(_settings.CacheDirectory, _settings.StorageFormat);
            _tileServer.ResetStats();
            _settings.Save();
            UpdateStatusLabels();
            await SyncMapLayersAsync();
        }
    }

    private async Task OpenKmlFileAsync()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "اختر ملف KML أو KMZ",
            Filter = "ملفات الخرائط (*.kml;*.kmz)|*.kml;*.kmz|جميع الملفات (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(dlg.FileName);
            string base64 = Convert.ToBase64String(bytes);
            string fileName = Path.GetFileName(dlg.FileName);
            string safeName = JsonSerializer.Serialize(fileName);
            await ExecuteJsAsync($"window.geoApp && window.geoApp.loadKmlBase64('{base64}', {safeName});");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"تعذر تحميل الملف: {ex.Message}", "خطأ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task FlyToInputCoordinatesAsync()
    {
        var raw = _txtCoords.Text.Trim().Replace("،", ",");
        var parts = raw.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lat) &&
            double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lon))
        {
            await ExecuteJsAsync($"window.geoApp && window.geoApp.flyTo({lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 15000);");
        }
        else
        {
            MessageBox.Show("صيغة الإحداثيات غير صحيحة. مثال: 15.3694, 44.1910", "تنبيه", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private async Task SyncMapLayersAsync()
    {
        if (!_isWebReady) return;

        var config = new
        {
            baseUrl = _tileServer.BaseUrl,
            source = _settings.ActiveSource,
            showLabels = _settings.ShowLabelsOverlay && _settings.ActiveSource != "google_hybrid" && _settings.ActiveSource != "osm",
            showCoverage = _settings.ShowCoverageOverlay,
            revision = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        string json = JsonSerializer.Serialize(config);
        await ExecuteJsAsync($"window.geoApp && window.geoApp.configureLayers({json});");
    }

    private async Task ExecuteJsAsync(string script)
    {
        if (_isWebReady && _webView.CoreWebView2 != null)
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
    }

    private void OnStatsChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(UpdateStatusLabels);
    }

    private void UpdateStatusLabels()
    {
        _lblCacheFolder.Text = $"مجلد الكاش: {_settings.CacheDirectory}";
        string modeText = _settings.OperationMode switch
        {
            CacheOperationMode.HybridAutoCache => "أونلاين + حفظ تلقائي",
            CacheOperationMode.OfflineOnly => "أوفلاين بالكامل",
            CacheOperationMode.OnlineRefresh => "أونلاين + تحديث",
            _ => ""
        };
        _lblStats.Text = $"الوضع: {modeText}  |  محفوظة الآن: {_tileServer.SavedTiles}  |  مقروءة من الكاش: {_tileServer.CacheHits}";
    }

    private static int SourceIdToIndex(string id) => id switch
    {
        "google_sat" => 0,
        "google_hybrid" => 1,
        "esri_sat" => 2,
        "osm" => 3,
        _ => 0
    };

    private static string IndexToSourceId(int index) => index switch
    {
        0 => "google_sat",
        1 => "google_hybrid",
        2 => "esri_sat",
        3 => "osm",
        _ => "google_sat"
    };
}
