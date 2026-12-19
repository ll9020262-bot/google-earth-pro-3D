(async function () {
  if (typeof Cesium === 'undefined') {
    document.getElementById('missingCesium').style.display = 'block';
    return;
  }

  // Disable Cesium Ion cloud pings so offline startup is instant and clean
  Cesium.Ion.defaultAccessToken = '';

  const creditDiv = document.createElement('div');
  const viewer = new Cesium.Viewer('cesiumContainer', {
    baseLayer: false,
    baseLayerPicker: false,
    geocoder: false,
    homeButton: true,
    sceneModePicker: true,
    navigationHelpButton: false,
    animation: false,
    timeline: false,
    fullscreenButton: false,
    infoBox: true,
    selectionIndicator: true,
    creditContainer: creditDiv
  });

  // High-DPI crisp rendering
  viewer.resolutionScale = window.devicePixelRatio || 1.0;
  viewer.scene.globe.maximumScreenSpaceError = 1.5;
  viewer.scene.globe.enableLighting = false;

  // Load bundled offline NaturalEarthII base globe so oceans/continents always appear offline
  let offlineBaseLayer = null;
  try {
    const neProvider = await Cesium.TileMapServiceImageryProvider.fromUrl(
      Cesium.buildModuleUrl('Assets/Textures/NaturalEarthII')
    );
    offlineBaseLayer = viewer.imageryLayers.addImageryProvider(neProvider);
  } catch (e) {
    console.warn('NaturalEarthII offline texture not loaded:', e);
  }

  // Initial camera view centered on Yemen & Arabian Peninsula
  viewer.camera.setView({
    destination: Cesium.Cartesian3.fromDegrees(44.2, 15.4, 2200000)
  });

  let mainLayer = null;
  let labelsLayer = null;
  let coverageLayer = null;

  function removeLayerSafe(layer) {
    if (layer && viewer.imageryLayers.contains(layer)) {
      viewer.imageryLayers.remove(layer, true);
    }
  }

  function configureLayers(cfg) {
    removeLayerSafe(coverageLayer);
    removeLayerSafe(labelsLayer);
    removeLayerSafe(mainLayer);
    coverageLayer = null;
    labelsLayer = null;
    mainLayer = null;

    const rev = cfg.revision || Date.now();

    const mainProvider = new Cesium.UrlTemplateImageryProvider({
      url: `${cfg.baseUrl}/tiles/${cfg.source}/{z}/{x}/{y}?v=${rev}`,
      maximumLevel: 20,
      minimumLevel: 0,
      tilingScheme: new Cesium.WebMercatorTilingScheme()
    });
    mainLayer = viewer.imageryLayers.addImageryProvider(mainProvider);

    if (cfg.showLabels) {
      const labelsProvider = new Cesium.UrlTemplateImageryProvider({
        url: `${cfg.baseUrl}/tiles/google_labels/{z}/{x}/{y}?v=${rev}`,
        maximumLevel: 20,
        minimumLevel: 0,
        tilingScheme: new Cesium.WebMercatorTilingScheme()
      });
      labelsLayer = viewer.imageryLayers.addImageryProvider(labelsProvider);
    }

    if (cfg.showCoverage) {
      const covProvider = new Cesium.UrlTemplateImageryProvider({
        url: `${cfg.baseUrl}/coverage/${cfg.source}/{z}/{x}/{y}?v=${rev}`,
        maximumLevel: 20,
        minimumLevel: 0,
        tilingScheme: new Cesium.WebMercatorTilingScheme()
      });
      coverageLayer = viewer.imageryLayers.addImageryProvider(covProvider);
    }
  }

  // Telemetry (Lat, Lon, Camera Alt) sent back to WinForms StatusBar
  const handler = new Cesium.ScreenSpaceEventHandler(viewer.scene.canvas);
  let lastTelemetry = 0;

  handler.setInputAction(function (movement) {
    const now = Date.now();
    if (now - lastTelemetry < 80) return;
    lastTelemetry = now;

    const cartesian = viewer.camera.pickEllipsoid(movement.endPosition, viewer.scene.globe.ellipsoid);
    if (!cartesian) return;

    const carto = Cesium.Cartographic.fromCartesian(cartesian);
    const lat = Cesium.Math.toDegrees(carto.latitude).toFixed(6);
    const lon = Cesium.Math.toDegrees(carto.longitude).toFixed(6);
    const camAltMeters = viewer.camera.positionCartographic.height;
    const altStr = camAltMeters >= 1000
      ? `${(camAltMeters / 1000).toFixed(2)} km`
      : `${Math.round(camAltMeters)} m`;

    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage({
        type: 'telemetry',
        text: `Lat: ${lat}  |  Lon: ${lon}  |  Eye Alt: ${altStr}`
      });
    }
  }, Cesium.ScreenSpaceEventType.MOUSE_MOVE);

  // Distance Ruler Tool
  let rulerActive = false;
  let rulerPoints = [];
  let rulerEntities = [];

  function setRulerMode(active) {
    rulerActive = !!active;
    document.getElementById('rulerHud').style.display = rulerActive ? 'block' : 'none';
    if (!rulerActive) {
      clearRuler();
    }
  }

  function clearRuler() {
    rulerPoints = [];
    for (const ent of rulerEntities) {
      viewer.entities.remove(ent);
    }
    rulerEntities = [];
    document.getElementById('rulerText').textContent = 'انقر على الخريطة لإضافة نقاط القياس';
  }

  handler.setInputAction(function (click) {
    if (!rulerActive) return;
    const cartesian = viewer.camera.pickEllipsoid(click.position, viewer.scene.globe.ellipsoid);
    if (!cartesian) return;

    rulerPoints.push(cartesian);
    const ptEntity = viewer.entities.add({
      position: cartesian,
      point: {
        pixelSize: 8,
        color: Cesium.Color.YELLOW,
        outlineColor: Cesium.Color.BLACK,
        outlineWidth: 2
      }
    });
    rulerEntities.push(ptEntity);

    if (rulerPoints.length >= 2) {
      const prev = rulerPoints[rulerPoints.length - 2];
      const lineEntity = viewer.entities.add({
        polyline: {
          positions: [prev, cartesian],
          width: 3,
          material: Cesium.Color.CYAN,
          clampToGround: false
        }
      });
      rulerEntities.push(lineEntity);

      let totalMeters = 0;
      for (let i = 1; i < rulerPoints.length; i++) {
        const c1 = Cesium.Cartographic.fromCartesian(rulerPoints[i - 1]);
        const c2 = Cesium.Cartographic.fromCartesian(rulerPoints[i]);
        const geodesic = new Cesium.EllipsoidGeodesic(c1, c2);
        totalMeters += geodesic.surfaceDistance;
      }

      const display = totalMeters >= 1000
        ? `${(totalMeters / 1000).toFixed(3)} كم (${Math.round(totalMeters)} متر)`
        : `${totalMeters.toFixed(1)} متر`;
      document.getElementById('rulerText').textContent = `إجمالي المسافة: ${display}`;
    }
  }, Cesium.ScreenSpaceEventType.LEFT_CLICK);

  function flyTo(lat, lon, height) {
    viewer.camera.flyTo({
      destination: Cesium.Cartesian3.fromDegrees(lon, lat, height || 15000),
      duration: 1.8
    });
  }

  async function loadKmlBase64(base64, fileName) {
    try {
      const binary = atob(base64);
      const len = binary.length;
      const bytes = new Uint8Array(len);
      for (let i = 0; i < len; i++) {
        bytes[i] = binary.charCodeAt(i);
      }
      const isKmz = fileName.toLowerCase().endsWith('.kmz');
      const blob = new Blob([bytes], {
        type: isKmz ? 'application/vnd.google-earth.kmz' : 'application/vnd.google-earth.kml+xml'
      });

      const ds = await Cesium.KmlDataSource.load(blob, {
        camera: viewer.scene.camera,
        canvas: viewer.scene.canvas,
        clampToGround: false
      });
      await viewer.dataSources.add(ds);
      viewer.flyTo(ds);
    } catch (err) {
      alert('تعذر قراءة ملف KML/KMZ: ' + err);
    }
  }

  window.geoApp = {
    configureLayers,
    flyTo,
    setRulerMode,
    clearRuler,
    loadKmlBase64
  };
})();
