/* Auxiliary renderer only: feeds, credentials, annotations and persistence stay in C#. */
'use strict';
(async () => {
  const status = document.querySelector('#status');
  try {
    if (!window.Cesium) throw new Error('Cesium не загрузился. Проверьте доступ к cesium.com.');
    const C = Cesium;
    const ionTokenResponse = await fetch('/cesium-token', {cache:'no-store'});
    const ionToken = ionTokenResponse.ok ? (await ionTokenResponse.text()).trim() : '';
    C.Ion.defaultAccessToken = ionToken;
    const viewer = new C.Viewer('globe', {
      baseLayer: false, baseLayerPicker: false, geocoder: false,
      animation: false, timeline: false, homeButton: false, sceneModePicker: false,
      navigationHelpButton: false, fullscreenButton: false, selectionIndicator: true,
      infoBox: false, terrainProvider: new C.EllipsoidTerrainProvider()
    });
    const imagery = await C.ArcGisMapServerImageryProvider.fromUrl(
      'https://services.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer');
    viewer.imageryLayers.addImageryProvider(imagery);
    viewer.scene.globe.depthTestAgainstTerrain = true;
    let cesiumTileset = null, cesiumTerrain = null;
    const cesiumTilesButton = document.querySelector('#cesium-tiles');
    const cesiumTerrainButton = document.querySelector('#cesium-terrain');
    async function requireIon() {
      if (ionToken) return true;
      status.textContent='Cesium ion token не настроен';
      return false;
    }
    cesiumTilesButton.onclick = async () => {
      if (cesiumTileset) {
        cesiumTileset.show = !cesiumTileset.show;
        cesiumTilesButton.setAttribute('aria-pressed',String(cesiumTileset.show));
        return;
      }
      if (!await requireIon()) return;
      try {
        status.textContent='Загружаю Cesium OSM Buildings…';
        cesiumTileset = await C.Cesium3DTileset.fromIonAssetId(96188);
        viewer.scene.primitives.add(cesiumTileset);
        cesiumTilesButton.setAttribute('aria-pressed','true');
        status.textContent='Cesium OSM Buildings включены';
      } catch (error) {
        cesiumTileset=null;
        status.textContent=`Cesium 3D Tiles недоступны: ${error.message}`;
      }
    };
    cesiumTerrainButton.onclick = async () => {
      if (cesiumTerrain) {
        viewer.terrainProvider = cesiumTerrainButton.getAttribute('aria-pressed') === 'true'
          ? new C.EllipsoidTerrainProvider() : cesiumTerrain;
        const enabled = cesiumTerrainButton.getAttribute('aria-pressed') !== 'true';
        cesiumTerrainButton.setAttribute('aria-pressed',String(enabled));
        return;
      }
      if (!await requireIon()) return;
      try {
        status.textContent='Загружаю Cesium World Terrain…';
        cesiumTerrain = await C.createWorldTerrainAsync();
        viewer.terrainProvider = cesiumTerrain;
        cesiumTerrainButton.setAttribute('aria-pressed','true');
        status.textContent='Cesium World Terrain включён';
      } catch (error) {
        cesiumTerrain=null;
        status.textContent=`Рельеф Cesium недоступен: ${error.message}`;
      }
    };
    let hudEnabled = true, detectionEnabled = false, cockpitMode = false;
    let sensorMode = 'normal';
    const detectionLayer = document.querySelector('#detection-layer');
    const tacticalReadout = document.querySelector('#tactical-readout');
    function setSensor(mode) {
      sensorMode = mode;
      document.body.classList.remove('sensor-nvg','sensor-flir','sensor-crt','sensor-noir');
      if (mode !== 'normal') document.body.classList.add(`sensor-${mode}`);
      if (tacticalReadout) {
        tacticalReadout.hidden = !hudEnabled;
        tacticalReadout.dataset.sensor = mode;
      }
      if (typeof status !== 'undefined') status.textContent = `Сенсор: ${mode.toUpperCase()}`;
    }
    function setHud(visible) {
      hudEnabled = visible;
      if (targetHud) targetHud.hidden = !visible || !targetEntity;
      if (tacticalReadout) tacticalReadout.hidden = !visible;
      if (detectionEnabled && !visible) detectionLayer.hidden = true;
    }
    function setDetection(visible) {
      detectionEnabled = visible;
      detectionLayer.hidden = !visible;
      if (tacticalReadout) tacticalReadout.hidden = !visible && !hudEnabled;
    }
    const definitions = [
      ['aircraft','Самолёты','#00d4ff'],['military','Военные','#ffb020'],
      ['quakes','Землетрясения','#f87171'],['events','События','#fb7185'],
      ['satellites','Спутники','#fde047'],['cameras','Камеры','#b49aff'],
      ['fires','Пожары','#ff7028'], // ['buildings','3D-здания','#a6bace'], временно отключено
      ['annotations','Разметка','#7dd3fc']
    ];
    const sources = {};
    let aircraftGlobalMode = false;
    const contactLines = new C.CustomDataSource('contact-lines');
    viewer.dataSources.add(contactLines);
    contactLines.show = false;
    for (const [key,label,color] of definitions) {
      const source = new C.CustomDataSource(key);
      viewer.dataSources.add(source);
      sources[key] = source;
      const button = document.createElement('button');
      button.textContent = label;
      // 3D-глобус открывается без сетевых запросов и без визуальных слоёв.
      // Пользователь включает нужные источники вручную, чтобы не создавать
      // лишние обращения к OpenSky/ADS-B и другим live API.
      source.show = false;
      button.setAttribute('aria-pressed','false');
      button.onclick = async () => {
        source.show = !source.show;
        button.setAttribute('aria-pressed',String(source.show));
        // При включении самолётов сразу запрашиваем текущий кадр камеры,
        // а не оставляем старый снимок от другой области.
        if (key === 'aircraft' && source.show) {
          aircraftGlobalMode = true;
          const wasLive = liveAircraft;
          liveAircraft = true;
          status.textContent='Запрашиваю live-позиции самолётов…';
          try {
            await liveAircraftTick();
          } catch (error) {
            status.textContent=`Самолёты недоступны: ${error.message}`;
          }
          liveAircraft = wasLive;
          const count = state?.aircraft?.length || 0;
          status.textContent = count
            ? `Самолёты отображаются: ${count} · мировой live-кадр`
            : 'Самолёты сейчас не передаются источниками ADS-B';
        } else if (key === 'aircraft') {
          aircraftGlobalMode = false;
        }
        if (key !== 'aircraft' && key !== 'annotations' && source.show) {
          status.textContent = `Загружаю слой «${label}»…`;
          try {
            const response = await fetch(`/layer?name=${encodeURIComponent(key)}`,
              {headers:{'X-QTV':'1'},cache:'no-store'});
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            await refresh(false);
          } catch (error) {
            status.textContent = `Слой «${label}» недоступен: ${error.message}`;
          }
        }
      };
      document.querySelector('#layers').append(button);
    }
    const layerButtons = () => [...document.querySelectorAll('#layers button')];
    function setAllLayers(visible) {
      for (const source of Object.values(sources)) source.show = visible;
      if (rainLayer) rainLayer.show = visible;
      if (typeof forecastSource !== 'undefined') forecastSource.show = visible;
      for (const button of layerButtons()) button.setAttribute('aria-pressed', String(visible));
      const noaaButton = layerButtons().find(button => button.textContent === 'Осадки RainViewer');
      if (noaaButton) noaaButton.setAttribute('aria-pressed', String(visible));
      const forecastButton = layerButtons().find(button => button.textContent.startsWith('Прогноз Open‑Meteo'));
      if (forecastButton && typeof forecastSource !== 'undefined')
        forecastButton.setAttribute('aria-pressed', String(visible && forecastSource.entities.values.length > 0));
      if (!visible && liveAircraft) {
        liveAircraft = false;
        live.setAttribute('aria-pressed','false');
        live.textContent = 'В эфир';
      }
      if (!visible && forecastLegend) forecastLegend.style.display = 'none';
      if (visible && forecastSource?.show && forecastLegend) forecastLegend.style.display = 'block';
      status.textContent = visible ? 'Все слои включены' : 'Все слои выключены';
    }
    document.querySelector('#show-all-layers').onclick = () => setAllLayers(true);
    document.querySelector('#hide-all-layers').onclick = () => setAllLayers(false);
    const targetHud = document.querySelector('#target-hud');
    let targetEntity = null;
    function setTargetLock(entity) {
      targetEntity = entity;
      if (targetHud) targetHud.hidden = !entity || !hudEnabled;
      if (tacticalReadout && entity && hudEnabled) tacticalReadout.hidden = false;
    }
    function focusTarget(entity) {
      const position = entity?.position?.getValue(C.JulianDate.now());
      if (!position) return;
      viewer.trackedEntity = undefined;
      viewer.camera.flyToBoundingSphere(new C.BoundingSphere(position, 1000), {
        duration: 1.6,
        offset: new C.HeadingPitchRange(0, C.Math.toRadians(-32), 28000)
      });
    }
    viewer.scene.preRender.addEventListener(() => {
      if (targetEntity && targetHud) {
        const position = targetEntity.position?.getValue(C.JulianDate.now());
        const screen = position && viewer.scene.cartesianToCanvasCoordinates(position);
        if (!screen || !Number.isFinite(screen.x) || !Number.isFinite(screen.y)) {
          targetHud.hidden = true;
        } else {
          targetHud.hidden = !hudEnabled;
          targetHud.style.left = `${screen.x}px`;
          targetHud.style.top = `${screen.y}px`;
        }
      }
      if (tacticalReadout && selectedId && state) {
        const key = selectedId.split(':')[0], id = selectedId.split(':').slice(1).join(':');
        const item = (state[key] || []).find(p => String(p.icao || p.id) === id);
        if (item) {
          tacticalReadout.textContent =
            `TARGET ${item.callsign || item.name || id}\n` +
            `${Number(item.lat).toFixed(4)}, ${Number(item.lon).toFixed(4)}\n` +
            `ALT ${Number(item.altitudeKm || 0).toFixed(2)} km · ` +
            `SPD ${Number((item.velocity || 0) * 3.6).toFixed(0)} km/h\n` +
            `HDG ${Number(item.track || 0).toFixed(0)}° · SENSOR ${sensorMode.toUpperCase()}`;
        }
      }
      if (detectionEnabled) {
        const used = new Set();
        for (const [id, info] of metadata.entries()) {
          const p = info.entity?.position?.getValue(C.JulianDate.now());
          const point = p && viewer.scene.cartesianToCanvasCoordinates(p);
          if (!point || !Number.isFinite(point.x) || !Number.isFinite(point.y)) continue;
          let box = document.querySelector(`[data-detection-id="${CSS.escape(id)}"]`);
          if (!box) {
            box = document.createElement('div');
            box.className = 'detection-box';
            box.dataset.detectionId = id;
            detectionLayer.appendChild(box);
          }
          box.textContent = info.name || id;
          box.style.left = `${point.x}px`;
          box.style.top = `${point.y}px`;
          used.add(id);
        }
        for (const box of [...detectionLayer.children])
          if (!used.has(box.dataset.detectionId)) box.remove();
      }
      if (cameraAnchorEntity && !cameraDragged) positionCameraWindow(cameraAnchorEntity);
    });
    // Навигация и карточка объектов уже работают; здесь — точное отслеживание.
    // Когда объект выбран, «Следовать» закрепляет за камерой сущность,
    // а панель слева показывает живые координаты.
    const followPanel = document.querySelector('#follow-panel');
    const followCoord = document.querySelector('#follow-coord');
    const monitorPanel = document.querySelector('#monitor-panel');
    const monitorName = document.querySelector('#monitor-name');
    const monitorData = document.querySelector('#monitor-data');
    const monitorUpdated = document.querySelector('#monitor-updated');
    function updateMonitor() {
      if (!monitorPanel || !following || !selectedId || !state) return;
      const key = selectedId.split(':')[0];
      const id = selectedId.split(':')[1];
      const item = (state[key] || []).find(p => String(p.icao || p.id) === id);
      if (!item) return;
      monitorPanel.hidden = false;
      monitorName.textContent = item.callsign || item.name || item.title || id;
      monitorData.textContent =
        `Координаты: ${Number(item.lat).toFixed(5)}, ${Number(item.lon).toFixed(5)}\n` +
        (item.altitudeKm != null ? `Высота: ${Number(item.altitudeKm).toFixed(2)} км\n` : '') +
        (item.velocity != null ? `Скорость: ${(Number(item.velocity) * 3.6).toFixed(0)} км/ч\n` : '') +
        (item.track != null ? `Курс: ${Number(item.track).toFixed(0)}°` : '');
      monitorUpdated.textContent = `Последнее обновление: ${new Date().toLocaleTimeString('ru-RU')}`;
    }
    function updateFollowPanel() {
      if (!followPanel) return;
      if (!following || !selectedId) {
        followPanel.hidden = true;
        return;
      }
      const entry = metadata.get(selectedId);
      followPanel.hidden = false;
      if (followCoord && entry) {
        const m = entry.description.match(/(-?\d{1,3}(?:\.\d+)?),\s*(-?\d{1,3}(?:\.\d+)?)/);
        followCoord.textContent = m ? `${m[1]}, ${m[2]}` : '—';
      }
    }
    let state, first = true, tilted = true, selectedId, following = false;
    const localPoints = [], localLines = [], localAreas = [];
    let replay = false, autoRefresh = false, liveAircraft = false;
    let trackingStartedAutoRefresh = false, trackingStartedLiveAircraft = false;
    let localBuildings = null, buildingRequest = false, buildingCenter = '', buildingTimer;
    const buildingStatus = document.querySelector('#building-status');
    const history = [];
    const timeline = document.querySelector('#history');
    const live = document.querySelector('#live');
    const autoRefreshButton = document.querySelector('#auto-refresh');
    autoRefreshButton.onclick = () => {
      if (following && autoRefresh) {
        status.textContent = 'Отслеживание требует постоянного обновления данных';
        return;
      }
      autoRefresh = !autoRefresh;
      autoRefreshButton.setAttribute('aria-pressed', String(autoRefresh));
      autoRefreshButton.textContent = autoRefresh ? 'Ⅱ Пауза данных' : '▶ Обновлять данные';
      status.textContent = autoRefresh ? 'Автообновление 3D-данных включено' : 'Автообновление 3D-данных выключено';
      if (autoRefresh) refresh();
    };
    function enableTrackingLive() {
      if (!autoRefresh) {
        autoRefresh = true;
        trackingStartedAutoRefresh = true;
        autoRefreshButton.setAttribute('aria-pressed','true');
        autoRefreshButton.textContent = 'Ⅱ Пауза данных';
      }
      if (selectedId?.startsWith('aircraft:') && sources.aircraft?.show && !liveAircraft) {
        liveAircraft = true;
        trackingStartedLiveAircraft = true;
        live.setAttribute('aria-pressed','true');
        live.textContent = 'Ⅱ Остановить эфир';
        liveAircraftTick();
      }
      status.textContent = 'Отслеживание включено · данные обновляются в эфире';
      refresh();
    }
    function disableTrackingLive() {
      if (trackingStartedLiveAircraft) {
        liveAircraft = false;
        live.setAttribute('aria-pressed','false');
        live.textContent = 'В эфир';
        trackingStartedLiveAircraft = false;
      }
      if (trackingStartedAutoRefresh) {
        autoRefresh = false;
        autoRefreshButton.setAttribute('aria-pressed','false');
        autoRefreshButton.textContent = '▶ Обновлять данные';
        trackingStartedAutoRefresh = false;
      }
    }
    const historyTime = document.querySelector('#history-time');
    const metadata = new Map();
    const aircraftMotion = new Map();
    const ICONS = {
      aircraft: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32" viewBox="0 0 32 32"><path d="M16 2 L18 12 L28 14 L28 16 L18 16 L18 22 L22 24 L22 26 L16 25 L10 26 L10 24 L14 22 L14 16 L4 16 L4 14 L14 12 Z" fill="%2300d4ff" stroke="%23000" stroke-width="1"/></svg>',
      military: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32" viewBox="0 0 32 32"><path d="M16 2 L18 12 L28 14 L28 16 L18 16 L18 22 L22 24 L22 26 L16 25 L10 26 L10 24 L14 22 L14 16 L4 16 L4 14 L14 12 Z" fill="%23ffb020" stroke="%23000" stroke-width="1"/></svg>',
      quakes: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10" fill="%23f87171" stroke="%23000" stroke-width="2"/><text x="12" y="16" text-anchor="middle" font-size="10" fill="%23fff" font-weight="bold">!</text></svg>',
      events: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24"><polygon points="12,2 22,22 2,22" fill="%23fb7185" stroke="%23000" stroke-width="2"/></svg>',
      satellites: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 20 20"><rect x="7" y="7" width="6" height="6" fill="%23fde047" stroke="%23000" stroke-width="1"/><line x1="1" y1="10" x2="7" y2="10" stroke="%23fde047" stroke-width="2"/><line x1="13" y1="10" x2="19" y2="10" stroke="%23fde047" stroke-width="2"/></svg>',
      cameras: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24"><rect x="3" y="7" width="18" height="13" rx="2" fill="%23b49aff" stroke="%23000" stroke-width="1"/><circle cx="12" cy="13" r="4" fill="%23fff" stroke="%23000" stroke-width="1"/><rect x="9" y="4" width="6" height="3" fill="%23b49aff"/></svg>',
      fires: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24"><path d="M12 2 C12 2 18 8 18 14 C18 18 15 22 12 22 C9 22 6 18 6 14 C6 8 12 2 12 2 Z" fill="%23ff7028" stroke="%23000" stroke-width="1"/></svg>',
      pin: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg" width="28" height="36" viewBox="0 0 28 36"><path d="M14 0 C6 0 0 6 0 14 C0 24 14 36 14 36 C14 36 28 24 28 14 C28 6 22 0 14 0 Z" fill="%23ff3366" stroke="%23fff" stroke-width="2"/><circle cx="14" cy="14" r="5" fill="%23fff"/></svg>'
    };
    function point(source,id,lat,lon,height,name,description,color,size,track,velocity=0,onGround=false) {
      if (![lat,lon,height].every(Number.isFinite) || Math.abs(lat)>90 || Math.abs(lon)>180) return;
      const type = id.split(':')[0];
      const icon = ICONS[type];
      const isMovingAircraft = (type === 'aircraft' || type === 'military') &&
        !onGround && Number.isFinite(velocity) && velocity > 1 && Number.isFinite(track);
      let position = C.Cartesian3.fromDegrees(lon,lat,height);
      if (isMovingAircraft) {
        position = smoothAircraftPosition(id, lat, lon, height, track, velocity);
      }
      const entity = { id, name, position,
        label:{text:String(name),font:'12px sans-serif',fillColor:C.Color.WHITE,
          showBackground:true,backgroundColor:C.Color.BLACK.withAlpha(.7),
          pixelOffset:new C.Cartesian2(12,-10),
          distanceDisplayCondition:new C.DistanceDisplayCondition(0,2000000)} };
      if (icon) {
        entity.billboard = { image: icon, width: type==='aircraft'||type==='military' ? 28 : 22,
          height: type==='aircraft'||type==='military' ? 28 : 22,
          verticalOrigin: C.VerticalOrigin.CENTER, horizontalOrigin: C.HorizontalOrigin.CENTER,
          rotation: (type==='aircraft'||type==='military') && track != null ? C.Math.toRadians(-track) : 0 };
      } else {
        entity.point = { pixelSize: size || 14, color: C.Color.fromCssColorString(color),
          outlineColor: C.Color.BLACK, outlineWidth: 2 };
      }
      source.entities.add(entity);
      metadata.set(id,{name,description,source,entity});
    }
    function fly() {
      if (!state) return;
      const height = Math.max(300,40075000 / Math.pow(2,state.zoom) * 2.5);
      viewer.camera.flyTo({
        destination:C.Cartesian3.fromDegrees(state.lon,state.lat,height),
        orientation:{heading:0,pitch:C.Math.toRadians(tilted && state.zoom > 5 ? -45 : -90),roll:0},duration:1.3
      });
    }
    function deadReckonedPosition(lat, lon, height, track, velocity, seconds) {
      if (!Number.isFinite(track) || !Number.isFinite(velocity) || velocity <= 0) {
        return C.Cartesian3.fromDegrees(lon, lat, height);
      }
      const radius = 6371000, distance = velocity * seconds;
      const bearing = C.Math.toRadians(track), lat1 = C.Math.toRadians(lat);
      const lon1 = C.Math.toRadians(lon), angular = distance / radius;
      const lat2 = Math.asin(Math.sin(lat1) * Math.cos(angular) +
        Math.cos(lat1) * Math.sin(angular) * Math.cos(bearing));
      const lon2 = lon1 + Math.atan2(
        Math.sin(bearing) * Math.sin(angular) * Math.cos(lat1),
        Math.cos(angular) - Math.sin(lat1) * Math.sin(lat2));
      return C.Cartesian3.fromDegrees(
        ((C.Math.toDegrees(lon2) + 540) % 360) - 180,
        C.Math.toDegrees(lat2), height);
    }
    function normalizeLongitude(lon) {
      return ((lon + 540) % 360) - 180;
    }
    function interpolateLongitude(from, to, amount) {
      let delta = to - from;
      if (delta > 180) delta -= 360;
      if (delta < -180) delta += 360;
      return normalizeLongitude(from + delta * amount);
    }
    function smoothAircraftPosition(id, lat, lon, height, track, velocity) {
      const now = Date.now();
      const previous = aircraftMotion.get(id);
      const sameFeedFrame = previous &&
        Math.abs(previous.targetLat - lat) < 0.000001 &&
        Math.abs(previous.targetLon - lon) < 0.000001 &&
        Math.abs(previous.track - track) < 0.01 &&
        Math.abs(previous.velocity - velocity) < 0.1;
      if (sameFeedFrame) {
        return new C.CallbackProperty(() => {
          const point = previous.positionAt(Date.now());
          return C.Cartesian3.fromDegrees(point.lon, point.lat, height);
        }, false);
      }
      const previousPoint = previous ? previous.positionAt(now) : {lat, lon};
      const motion = {
        startedAt: now,
        startLat: previousPoint.lat,
        startLon: previousPoint.lon,
        targetLat: lat,
        targetLon: lon,
        track,
        velocity,
        positionAt(time) {
          const elapsed = Math.max(0, (time - this.startedAt) / 1000);
          const correctionSeconds = 5;
          if (elapsed < correctionSeconds) {
            const amount = elapsed / correctionSeconds;
            return {
              lat: this.startLat + (this.targetLat - this.startLat) * amount,
              lon: interpolateLongitude(this.startLon, this.targetLon, amount)
            };
          }
          const predicted = deadReckonedPosition(
            this.targetLat, this.targetLon, 0, this.track, this.velocity,
            elapsed - correctionSeconds);
          const cartographic = C.Cartographic.fromCartesian(predicted);
          return {
            lat: C.Math.toDegrees(cartographic.latitude),
            lon: C.Math.toDegrees(cartographic.longitude)
          };
        }
      };
      aircraftMotion.set(id, motion);
      return new C.CallbackProperty(() => {
        const point = motion.positionAt(Date.now());
        return C.Cartesian3.fromDegrees(point.lon, point.lat, height);
      }, false);
    }
    function render(s) {
      for (const source of Object.values(sources)) source.entities.removeAll();
      metadata.clear();
      for (const [key,,color] of definitions) {
        let items = s[key] || [];
        for (const [index,p] of items.entries()) {
          if (key === 'buildings' || key === 'annotations') continue;
          let name = p.callsign || p.title || p.name || p.place || p.id || 'Объект';
          if (key === 'quakes') name = `M${p.magnitude} · ${name}`;
          const height = ['aircraft','military','satellites'].includes(key) ? p.altitudeKm*1000 : 0;
          const description = `${p.lat.toFixed(5)}, ${p.lon.toFixed(5)}` +
            (height ? `\nВысота: ${(height/1000).toFixed(2)} км` : '') +
            (p.velocity != null ? `\nСкорость: ${(p.velocity*3.6).toFixed(0)} км/ч\nКурс: ${p.track.toFixed(0)}°` : '') +
            (p.date ? `\nДата источника: ${p.date}` : '');
          const size = key === 'aircraft' ? 12 : key === 'military' ? 14 : key === 'quakes' ? 16 : key === 'satellites' ? 10 : 12;
          const entityId=`${key}:${p.icao || p.id || index}`;
           point(sources[key],entityId,p.lat,p.lon,height,name,description,color,size,
             p.track,p.velocity,p.onGround);
          if (key === 'cameras') {
            const cameraEntry=metadata.get(entityId);
            if (cameraEntry) cameraEntry.camera=p;
          }
        }
      }
      for (const t of (s.trails || [])) {
        if (!t.points || t.points.length < 2) continue;
        sources.aircraft.entities.add({ id:`trail:${t.icao}`, name:`Трейл ${t.icao}`,
          polyline:{ positions: C.Cartesian3.fromDegreesArray(t.points.flatMap(p=>[p.lon,p.lat])),
            width:2, material: C.Color.fromCssColorString('#00d4ff').withAlpha(.6) } });
      }
      if (sources.buildings) {
        for (const [i,b] of (localBuildings || s.buildings).entries()) {
          if (b.footprint.length<4) continue;
          sources.buildings.entities.add({
            id:`building:${i}`,name:`Здание · ${b.heightMeters.toFixed(1)} м (OSM)`,
            polygon:{ hierarchy:C.Cartesian3.fromDegreesArray(b.footprint.flatMap(p=>[p.lon,p.lat])),
              height:0,extrudedHeight:b.heightMeters,material:C.Color.fromCssColorString('#a6bace'),
              outline:true,outlineColor:C.Color.fromCssColorString('#536479') }
          });
        }
      }
      for (const [i,p] of s.points.entries())
        point(sources.annotations,`pin:${i}`, p.lat ?? p.Lat, p.lon ?? p.Lon, 1, p.name,'Пользовательская метка','#7dd3fc');
      for (const [i,line] of s.lines.entries())
        sources.annotations.entities.add({id:`line:${i}`,name:line.name,
          polyline:{positions:C.Cartesian3.fromDegreesArray(line.points.flatMap(p=>[p.lon ?? p.Lon, p.lat ?? p.Lat])),
            width:5,material:C.Color.fromCssColorString('#00ffff')}});
      for (const [i,line] of s.lines.entries())
        if (line.points.length > 0)
          point(sources.annotations,`pin:${1000+i}`, line.points[0].lon ?? line.points[0].Lon, line.points[0].lat ?? line.points[0].Lat, 1, line.name, 'Линия', '#00ffff');
      for (const [i,area] of s.areas.entries()) {
        const pts = area.points.map(p => [p.lon ?? p.Lon, p.lat ?? p.Lat]);
        if (pts.length > 2 && (pts[0][0] !== pts[pts.length-1][0] || pts[0][1] !== pts[pts.length-1][1])) pts.push(pts[0].slice());
        sources.annotations.entities.add({id:`area:${i}`,name:area.name,
          polygon:{hierarchy:C.Cartesian3.fromDegreesArray(pts.flat()),
            material:C.Color.fromCssColorString('#00ffff').withAlpha(.25),outline:true,outlineColor:C.Color.fromCssColorString('#00ffff')}});
      }
      // Предпросмотр кликов при разметке
      for (const [i,v] of previewPoints.entries()) {
        point(sources.annotations, `preview:${i}`, v.lat, v.lon, 1, `${i+1}`, 'Точка', '#ffff00');
      }
      if (mode === 'line' && previewPoints.length > 1) {
        sources.annotations.entities.add({id:'preview-line',name:'предпросмотр',
          polyline:{positions:C.Cartesian3.fromDegreesArray(previewPoints.flatMap(p=>[p.lon,p.lat])),
            width:3,material:C.Color.YELLOW}});
      }
      if (mode === 'area' && previewPoints.length > 2) {
        const pts = previewPoints.map(p => [p.lon, p.lat]);
        pts.push(pts[0].slice());
        sources.annotations.entities.add({id:'preview-area',name:'предпросмотр',
          polygon:{hierarchy:C.Cartesian3.fromDegreesArray(pts.flat()),
            material:C.Color.YELLOW.withAlpha(.2),outline:true,outlineColor:C.Color.YELLOW}});
      }
      if (following && selectedId) {
        const entry = metadata.get(selectedId);
        viewer.trackedEntity = entry?.source.entities.getById(selectedId);
      }
      if (selectedId) {
        const entry = metadata.get(selectedId);
        const current = entry?.source.entities.getById(selectedId);
        setTargetLock(current || null);
      }
      if (nearbyPanel && !nearbyPanel.hidden) updateNearby();
      const total = Object.values(sources).reduce((n,source)=>n+source.entities.values.length,0);
      const aircraft = s.aircraft || [];
      const airborne = aircraft.filter(p => !p.onGround).length;
      const grounded = aircraft.length - airborne;
      const layerSummary = definitions
        .map(([key,label]) => `${label}: ${(s[key] || []).length}`)
        .join(' · ');
      const camera = viewer.camera.positionCartographic;
      const cameraText = camera
        ? `камера ${C.Math.toDegrees(camera.latitude).toFixed(2)},${C.Math.toDegrees(camera.longitude).toFixed(2)}`
        : 'камера —';
      status.textContent =
        `ОТЛАДКА 3D · объектов на сцене: ${total} · связь C#: ${new Date().toLocaleTimeString('ru-RU')}\n` +
        `${layerSummary}\n` +
         `Самолёты: ${aircraft.length} (в воздухе ${airborne}, на земле ${grounded}) · ` +
         `эфир: ${liveAircraft ? 'ВКЛ, 15 с' : 'выкл'} · автообновление: ${autoRefresh ? 'ВКЛ' : 'выкл'}\n` +
        `Цель: ${selectedId || 'не выбрана'} · сопровождение: ${following ? 'ВКЛ' : 'выкл'} · ` +
        `${cameraText} · разметка: ${(s.points || []).length} т. / ${(s.lines || []).length} л. / ${(s.areas || []).length} обл.`;
    }
    document.querySelector('#earth').onclick=()=>viewer.camera.flyHome(1.5);
    document.querySelector('#sync').onclick=fly;
    document.querySelector('#tilt').onclick=()=>{tilted=!tilted;fly();};
    document.querySelector('#search').onsubmit=async e=>{
      e.preventDefault();
      const raw=document.querySelector('#coordinates').value.trim();
      const values=raw.split(/[,;]\s*/).map(Number);
      if(values.length===2 && values.every(Number.isFinite) && Math.abs(values[0])<=90 && Math.abs(values[1])<=180) {
        viewer.camera.flyTo({destination:C.Cartesian3.fromDegrees(values[1],values[0],2500),
          orientation:{heading:0,pitch:C.Math.toRadians(-45),roll:0},duration:1.5});
        return;
      }
      status.textContent='Ищу место через геокодер C#…';
      try {
        const b64 = btoa(encodeURIComponent(raw).replace(/%([0-9A-F]{2})/g, (match, p1) => String.fromCharCode('0x' + p1)));
        const response = await fetch(`/geocode/${b64}`, {headers:{'X-QTV':'1'}});
        if(!response.ok) throw new Error(`HTTP ${response.status}`);
        const results=await response.json();
        if(!Array.isArray(results) || !results.length) throw new Error('Не найдено');
        const lat=Number(results[0].lat), lon=Number(results[0].lon);
        viewer.camera.flyTo({destination:C.Cartesian3.fromDegrees(lon,lat,2500),
          orientation:{heading:0,pitch:C.Math.toRadians(-45),roll:0},duration:1.5});
        status.textContent=`${results[0].display_name || raw}: ${lat.toFixed(4)}, ${lon.toFixed(4)}`;
      } catch(error){ status.textContent=`Поиск недоступен: ${error.message}. Введите координаты: 55.7528, 37.6223`; }
    };
    const follow=document.querySelector('#follow');
    const cockpit=document.querySelector('#cockpit');
    const nearby=document.querySelector('#nearby');
    const nearbyPanel=document.querySelector('#nearby-panel');
    const nearbyList=document.querySelector('#nearby-list');
    function showTargetActions(show) {
      for (const button of [follow,cockpit,nearby]) {
        if (button) button.hidden=!show;
      }
    }
    const cameraPanel=document.querySelector('#camera-panel');
    const cameraName=document.querySelector('#camera-name');
    const cameraPlace=document.querySelector('#camera-place');
    const cameraLive=document.querySelector('#camera-live');
    const cameraMedia=document.querySelector('#camera-media');
    const cameraSource=document.querySelector('#camera-source');
    const cameraClose=document.querySelector('#camera-close');
    let cameraTimer=null, activeHls=null, cameraAnchorEntity=null;
    let cameraDragged=false, cameraResizing=false, cameraDragState=null;
    function positionCameraWindow(entity) {
      if (!cameraPanel || cameraPanel.hidden || !entity) return;
      const position=entity.position?.getValue(C.JulianDate.now());
      const point=position && viewer.scene.cartesianToCanvasCoordinates(position);
      if (!point || !Number.isFinite(point.x) || !Number.isFinite(point.y)) return;
      const globeRect=document.querySelector('#globe').getBoundingClientRect();
      const gap=16, width=cameraPanel.offsetWidth || 370, height=cameraPanel.offsetHeight || 280;
      let left=globeRect.left+point.x+gap;
      let top=globeRect.top+point.y-height/2;
      if (left+width > window.innerWidth-12) left=globeRect.left+point.x-width-gap;
      left=Math.max(12,Math.min(left,window.innerWidth-width-12));
      top=Math.max(12,Math.min(top,window.innerHeight-height-12));
      cameraPanel.style.left=`${left}px`;
      cameraPanel.style.top=`${top}px`;
    }
    function closeCameraPanel() {
      if (cameraTimer) clearInterval(cameraTimer);
      cameraTimer=null;
      if (activeHls) { activeHls.destroy(); activeHls=null; }
      if (cameraMedia) cameraMedia.replaceChildren();
      if (cameraPanel) cameraPanel.hidden=true;
      cameraAnchorEntity=null;
      cameraDragged=false;
    }
    function showCamera(camera, entity) {
      closeCameraPanel();
      if (!cameraPanel || !camera) return;
      cameraAnchorEntity=entity || null;
      cameraDragged=false;
      cameraPanel.hidden=false;
      cameraName.textContent=camera.name || 'Публичная камера';
      cameraPlace.textContent=camera.city || camera.country
        ? [camera.source,camera.city,camera.country].filter(Boolean).join(' · ')
        : 'Положение камеры на карте';
      const image=camera.imageUrl || '';
      const embed=camera.embedUrl || '';
      let stream=camera.streamUrl || '';
      if (!stream && embed) {
        try {
          const embeddedUrl = new URL(embed, window.location.href);
          const file = embeddedUrl.searchParams.get('file');
          if (file && /\.(m3u8|mp4)(?:$|[?#])/i.test(file))
            stream = file;
        } catch { /* Оставляем обычный iframe для VK/YouTube и других embed. */ }
      }
      if (stream) {
        cameraLive.textContent='LIVE';
        const video=document.createElement('video');
        video.controls=true; video.autoplay=true; video.muted=true; video.playsInline=true;
        video.setAttribute('aria-label',`Прямой эфир: ${camera.name || 'камера'}`);
        cameraMedia.append(video);
        const fallback=()=>{
          if (activeHls) { activeHls.destroy(); activeHls=null; }
          if (image) showCamera({...camera,streamUrl:'',embedUrl:''}, entity);
          else {
            cameraMedia.innerHTML='<div class="camera-unavailable">Прямой поток недоступен<br>Источник не отвечает</div>';
            cameraSource.textContent='OFFLINE · повторите выбор камеры позже';
          }
        };
        video.addEventListener('error',fallback,{once:true});
        if (video.canPlayType('application/vnd.apple.mpegurl')) {
          video.src=stream;
          video.play().catch(()=>{});
          cameraSource.textContent='LIVE · HLS через системный плеер';
        } else if (window.Hls && Hls.isSupported()) {
          activeHls=new Hls({maxBufferLength:12,liveSyncDurationCount:3,liveDurationInfinity:true});
          activeHls.loadSource(stream); activeHls.attachMedia(video);
          activeHls.on(Hls.Events.MANIFEST_PARSED,()=>video.play().catch(()=>{}));
          activeHls.on(Hls.Events.ERROR,(_e,data)=>{ if (data.fatal) fallback(); });
          cameraSource.textContent='LIVE · HLS-поток публичного источника';
        } else {
          fallback();
        }
      } else if (embed) {
        cameraLive.textContent='LIVE';
        const frame=document.createElement('iframe');
        frame.src=embed;
        frame.title=`Прямой эфир: ${camera.name || 'камера'}`;
        frame.allow='autoplay; encrypted-media; fullscreen; picture-in-picture';
        frame.allowFullscreen=true;
        frame.loading='eager';
        cameraMedia.append(frame);
        cameraSource.textContent='LIVE · официальный embed камеры · GeoCam.RU';
      } else if (image) {
        cameraLive.textContent='SNAPSHOT';
        const img=document.createElement('img');
        img.alt=camera.name||'Камера';
        cameraMedia.append(img);
        const update=()=>{img.src=`${image}${image.includes('?')?'&':'?'}_t=${Date.now()}`;};
        update(); cameraTimer=setInterval(update,5000);
        cameraSource.textContent='СНИМОК · автообновление каждые 5 секунд';
      } else {
        cameraLive.textContent='OFFLINE';
        cameraMedia.innerHTML='<div class="camera-unavailable">Поток этой камеры недоступен</div>';
        cameraSource.textContent='OFFLINE · источник не предоставил видео или снимок';
      }
      requestAnimationFrame(()=>positionCameraWindow(cameraAnchorEntity));
    }
    cameraClose.onclick=closeCameraPanel;
    cameraPanel.addEventListener('pointerdown',event=>event.stopPropagation());
    document.querySelector('#camera-head').addEventListener('pointerdown',event=>{
      if (event.target.closest('button')) return;
      cameraDragged=true;
      cameraDragState={x:event.clientX-cameraPanel.offsetLeft,y:event.clientY-cameraPanel.offsetTop};
      document.body.style.userSelect='none';
      const move=e=>{
        if (!cameraDragState) return;
        cameraPanel.style.left=`${Math.max(8,Math.min(e.clientX-cameraDragState.x,window.innerWidth-cameraPanel.offsetWidth-8))}px`;
        cameraPanel.style.top=`${Math.max(8,Math.min(e.clientY-cameraDragState.y,window.innerHeight-cameraPanel.offsetHeight-8))}px`;
      };
      const up=()=>{
        cameraDragState=null;
        document.body.style.userSelect='';
        document.removeEventListener('pointermove',move);
        document.removeEventListener('pointerup',up);
      };
      document.addEventListener('pointermove',move);
      document.addEventListener('pointerup',up,{once:true});
    });
    function distanceKm(a,b) {
      const rad=Math.PI/180, dLat=(b.lat-a.lat)*rad, dLon=(b.lon-a.lon)*rad;
      const x=Math.sin(dLat/2)**2+Math.cos(a.lat*rad)*Math.cos(b.lat*rad)*Math.sin(dLon/2)**2;
      return 6371*2*Math.atan2(Math.sqrt(x),Math.sqrt(1-x));
    }
    function updateNearby() {
      if (!selectedId || !state || !nearbyList) {
        contactLines.entities.removeAll();
        contactLines.show = false;
        return;
      }
      const key=selectedId.split(':')[0], id=selectedId.split(':').slice(1).join(':');
      const source=(state[key]||[]).find(p=>String(p.icao||p.id)===id);
      if (!source) {
        contactLines.entities.removeAll();
        contactLines.show = false;
        return;
      }
      const contacts=[];
      for (const group of ['aircraft','military','satellites']) {
        for (const p of (state[group]||[])) {
          if (String(p.icao||p.id)===id) continue;
          if (!Number.isFinite(p.lat)||!Number.isFinite(p.lon)) continue;
          const km=distanceKm(source,p);
          if (km<=500) contacts.push({p,km});
        }
      }
      contacts.sort((a,b)=>a.km-b.km);
      const visibleContacts=contacts.slice(0,8);
      nearbyList.textContent=visibleContacts.length
        ? visibleContacts.map(x=>`${x.p.callsign||x.p.name||x.p.id} · ${x.km.toFixed(0)} км`).join('\n')
        : 'Контактов в радиусе 500 км нет';
      contactLines.entities.removeAll();
      const sourceHeight = Number(source.altitudeKm || 0) * 1000;
      for (const [index, contact] of visibleContacts.entries()) {
        const contactHeight = Number(contact.p.altitudeKm || 0) * 1000;
        contactLines.entities.add({
          id:`contact-line:${selectedId}:${contact.p.icao || contact.p.id || index}`,
          name:`Контакт · ${contact.p.callsign || contact.p.name || contact.p.id || 'объект'}`,
          polyline:{
            positions:C.Cartesian3.fromDegreesArrayHeights([
              source.lon, source.lat, sourceHeight,
              contact.p.lon, contact.p.lat, contactHeight
            ]),
            width:3,
            material:C.Color.fromCssColorString(
              contact.p.icao ? '#00e5ff' : '#ffb020').withAlpha(.85)
          }
        });
      }
      contactLines.show = visibleContacts.length > 0;
      nearbyPanel.hidden=false;
    }
    function enterCockpit() {
      const entry=metadata.get(selectedId);
      if (!entry || !['aircraft','military'].includes(entry.source?.name)) return;
      cockpitMode=true; following=true;
      enableTrackingLive();
      viewer.trackedEntity=entry.entity;
      viewer.camera.flyToBoundingSphere(new C.BoundingSphere(
        entry.entity.position.getValue(C.JulianDate.now()), 1000), {
          duration:1.6,
          offset:new C.HeadingPitchRange(0, C.Math.toRadians(-8), 1800)
        });
      cockpit.textContent='Выйти из кокпита';
      follow.textContent='Остановить отслеживание';
      updateFollowPanel(); updateMonitor();
      status.textContent='COCKPIT VIEW · камера сопровождает борт';
    }
    function leaveCockpit() {
      cockpitMode=false;
      cockpit.textContent='Кокпит';
      if (following) viewer.trackedEntity=metadata.get(selectedId)?.entity;
    }
    viewer.selectedEntityChanged.addEventListener(entity=>{
      if(!entity){
        if (cameraPanel && !cameraPanel.hidden && cameraAnchorEntity &&
            selectedId?.startsWith('cameras:')) {
          // При flyTo Cesium может кратко сбросить selection. Камера уже
          // открыта, поэтому не закрываем её до явного нажатия «×».
          return;
        }
        // Cesium может на мгновение сбросить selectedEntity при включении
        // trackedEntity. Не прячем кнопку, иначе сопровождение нельзя будет
        // отменить повторным нажатием.
        if (following && selectedId) {
          const entry = metadata.get(selectedId);
          follow.disabled = false;
          cockpit.disabled = !(entry && ['aircraft','military'].includes(selectedId.split(':')[0]));
          nearby.disabled = false;
          showTargetActions(true);
          updateFollowPanel();
          updateMonitor();
          return;
        }
        setTargetLock(null);
        selectedId = null;
        contactLines.entities.removeAll();
        contactLines.show = false;
        follow.disabled=true; cockpit.disabled=true; nearby.disabled=true;
        showTargetActions(false);
        if (nearbyPanel) nearbyPanel.hidden=true;
        contactLines.entities.removeAll();
        contactLines.show=false;
        closeCameraPanel();
        return;
      }
      // Прицел — только визуальный индикатор, он не должен становиться целью.
      if (entity.id === 'target-lock') {
        viewer.selectedEntity = selectedId ? metadata.get(selectedId)?.source.entities.getById(selectedId) : undefined;
        return;
      }
      selectedId=entity.id;
      const entry=metadata.get(selectedId);
      document.querySelector('#details').textContent=entry ?
        `${entry.name}\n${entry.description}` : entity.name || 'Объект';
      const renameInput = document.querySelector('#rename');
      renameInput.value = entry ? entry.name : (entity.name || '');
      renameInput.oninput = () => {
        if (!entry) return;
        entry.name = renameInput.value;
        entity.name = renameInput.value;
        const e = metadata.get(selectedId);
        if (e) e.name = renameInput.value;
        // Обновляем имя в локальных данных
        const idx = selectedId.startsWith('pin:') ? Number(selectedId.split(':')[1]) : -1;
        if (idx >= 0 && localPoints[idx]) localPoints[idx].name = renameInput.value;
      };
      const selectedType=selectedId.split(':')[0];
      const trackable = entry && ['aircraft','military','satellites'].includes(selectedType);
      follow.disabled=!trackable;
      cockpit.disabled=!(entry && ['aircraft','military'].includes(selectedType));
      nearby.disabled=!trackable;
      showTargetActions(trackable);
      if (entry?.camera) {
        showCamera(entry.camera, entity);
        viewer.camera.flyTo({
          destination:C.Cartesian3.fromDegrees(entry.camera.lon,entry.camera.lat,12000),
          orientation:{heading:0,pitch:C.Math.toRadians(-55),roll:0},duration:1.2
        });
      } else closeCameraPanel();
      follow.textContent = following ? 'Остановить отслеживание' : 'Запросить отслеживание';
      setTargetLock(entity);
      if (trackable && !following) focusTarget(entity);
      if (nearbyPanel) nearbyPanel.hidden=true;
      contactLines.entities.removeAll();
      contactLines.show=false;
      updateFollowPanel();
      if (!following && monitorPanel) monitorPanel.hidden = true;
    });
    cockpit.onclick=()=>cockpitMode ? leaveCockpit() : enterCockpit();
    nearby.onclick=()=> {
      if (!selectedId) return;
      nearbyPanel.hidden=false;
      updateNearby();
    };
    let placing = false;
    const placeBtn = document.querySelector('#place-pin');
    placeBtn.onclick = () => { placing = !placing; placeBtn.classList.toggle('active', placing); placeBtn.textContent = placing ? 'Кликните по глобусу' : 'Поставить метку'; };

    // Линия и область: многоугольник по кликам, двойной клик завершает.
    let mode = null; // 'line' | 'area' | null
    let vertices = [];
    let previewPoints = [];
    const lineBtn = document.querySelector('#place-line');
    const areaBtn = document.querySelector('#place-area');
    const finishBtn = document.querySelector('#finish-shape');
    function setMode(m) {
      mode = m; vertices = []; previewPoints = [];
      sources.annotations.show = true;
      lineBtn.classList.toggle('active', m === 'line');
      areaBtn.classList.toggle('active', m === 'area');
      finishBtn.style.display = m ? 'inline-block' : 'none';
      lineBtn.textContent = m === 'line' ? 'Линия (активна)' : 'Линия';
      areaBtn.textContent = m === 'area' ? 'Область (активна)' : 'Область';
      status.textContent = m ? `${m === 'line' ? 'Линия' : 'Область'}: кликайте по глобусу, затем нажмите «Завершить»` : 'Режим разметки выключен';
    }
    lineBtn.onclick = () => setMode(mode === 'line' ? null : 'line');
    areaBtn.onclick = () => setMode(mode === 'area' ? null : 'area');

    viewer.screenSpaceEventHandler.setInputAction((click) => {
      if (!placing && !mode) {
        const picked=viewer.scene.pick(click.position);
        const pickedEntity=picked?.id;
        if (pickedEntity && metadata.has(pickedEntity.id)) {
          const pickedEntry=metadata.get(pickedEntity.id);
          viewer.selectedEntity=pickedEntity;
          focusTarget(pickedEntity);
          if (pickedEntry?.camera) showCamera(pickedEntry.camera, pickedEntity);
          return;
        }
      }
      if (placing) {
        const ray = viewer.camera.getPickRay(click.position);
        let pos = viewer.scene.globe.pick(ray, viewer.scene);
        if (!pos) pos = viewer.scene.globe.ellipsoid.intersectRay(ray);
        if (!pos) return;
        const carto = C.Cartographic.fromCartesian(pos);
        const lat = C.Math.toDegrees(carto.latitude);
        const lon = C.Math.toDegrees(carto.longitude);
        const name = 'Метка ' + ((state.points || []).length + 1);
        const pt = { name, lat, lon };
        localPoints.push(pt);
        state.points = (state.points || []).concat([pt]);
        sources.annotations.show = true;
        const annBtn = [...document.querySelectorAll('#layers button')].find(b => b.textContent.includes('Разметка'));
        if (annBtn) annBtn.setAttribute('aria-pressed','true');
        render(state);
        placing = false; placeBtn.classList.remove('active'); placeBtn.textContent = 'Поставить метку';
        return;
      }
      if (!mode) return;
      const ray = viewer.camera.getPickRay(click.position);
      let pos = viewer.scene.globe.pick(ray, viewer.scene);
      if (!pos) pos = viewer.scene.globe.ellipsoid.intersectRay(ray);
      if (!pos) return;
      const carto = C.Cartographic.fromCartesian(pos);
      const v = { lat: C.Math.toDegrees(carto.latitude), lon: C.Math.toDegrees(carto.longitude) };
      vertices.push(v);
      previewPoints = vertices.slice();
      render(state);
    }, C.ScreenSpaceEventType.LEFT_CLICK);

    finishBtn.onclick = async () => {
      if (!mode || vertices.length < 2) return;
      const name = (mode === 'line' ? 'Линия ' : 'Область ') + ((mode === 'line' ? (state.lines||[]).length : (state.areas||[]).length) + 1);
      let routed = vertices.slice();
      if (mode === 'line' && vertices.length === 2) {
        try {
          const url = `https://router.project-osrm.org/route/v1/driving/${vertices[0].lon},${vertices[0].lat};${vertices[1].lon},${vertices[1].lat}?overview=full&geometries=geojson`;
          const r = await fetch(url);
          if (r.ok) {
            const j = await r.json();
            const coords = j.routes?.[0]?.geometry?.coordinates;
            if (coords && coords.length > 1) routed = coords.map(c => ({ lon: c[0], lat: c[1] }));
          }
        } catch(e) { console.warn('OSRM failed', e); }
      }
      if (mode === 'line') {
        const ln = { name, points: routed };
        localLines.push(ln);
        state.lines = (state.lines || []).concat([ln]);
      } else {
        if (vertices.length < 3) { setMode(null); return; }
        const ar = { name, points: vertices.slice() };
        localAreas.push(ar);
        state.areas = (state.areas || []).concat([ar]);
      }
      sources.annotations.show = true;
      const annBtn = [...document.querySelectorAll('#layers button')].find(b => b.textContent.includes('Разметка'));
      if (annBtn) annBtn.setAttribute('aria-pressed','true');
      previewPoints = [];
      render(state);
      setMode(null);
    };
    document.querySelector('#clear-annotations').onclick = async () => {
      if (!confirm('Удалить все пользовательские метки, линии и области?')) return;
      try {
        const response = await fetch('/annotations/clear', {
          headers:{'X-QTV':'1'}, cache:'no-store'
        });
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        localPoints.length = 0;
        localLines.length = 0;
        localAreas.length = 0;
        vertices = [];
        previewPoints = [];
        setMode(null);
        if (state) {
          state.points = [];
          state.lines = [];
          state.areas = [];
          render(state);
        }
        status.textContent = 'Пользовательская разметка очищена';
      } catch (error) {
        status.textContent = `Не удалось очистить разметку: ${error.message}`;
      }
    };
    document.querySelector('#follow').onclick=()=>{
      following=!following;
      const entry=metadata.get(selectedId);
      viewer.trackedEntity=following ? entry?.source.entities.getById(selectedId) : undefined;
      if (following) enableTrackingLive();
      else disableTrackingLive();
      cockpitMode=false;
      cockpit.textContent='Кокпит';
      follow.textContent=following?'Остановить отслеживание':'Запросить отслеживание';
      updateFollowPanel();
      if (monitorPanel) monitorPanel.hidden = !following;
      updateMonitor();
    };
    function encodeScene() {
      const camera=viewer.camera.positionCartographic;
      const scene={
        lat:C.Math.toDegrees(camera.latitude), lon:C.Math.toDegrees(camera.longitude),
        height:camera.height, heading:viewer.camera.heading, pitch:viewer.camera.pitch,
        layers:Object.entries(sources).filter(([,source])=>source.show).map(([key])=>key),
        target:selectedId||null, sensor:sensorMode, hud:hudEnabled, detection:detectionEnabled
      };
      return btoa(unescape(encodeURIComponent(JSON.stringify(scene))));
    }
    function shareScene() {
      const url=`${location.origin}${location.pathname}#scene=${encodeScene()}`;
      if (navigator.clipboard) navigator.clipboard.writeText(url).catch(()=>{});
      window.history.replaceState(null,'',`#scene=${encodeScene()}`);
      status.textContent='Сцена сохранена в ссылке и скопирована в буфер обмена';
    }
    document.querySelector('#share-scene').onclick=shareScene;
    function restoreScene() {
      const raw=new URLSearchParams(location.hash.slice(1)).get('scene');
      if (!raw) return;
      try {
        const scene=JSON.parse(decodeURIComponent(escape(atob(raw))));
        if (Number.isFinite(scene.lat)&&Number.isFinite(scene.lon)&&Number.isFinite(scene.height))
          viewer.camera.flyTo({destination:C.Cartesian3.fromDegrees(scene.lon,scene.lat,scene.height),
            orientation:{heading:scene.heading||0,pitch:scene.pitch||-0.7,roll:0},duration:1.2});
        for (const [key,source] of Object.entries(sources)) {
          source.show=scene.layers?.includes(key)||false;
          const button=layerButtons().find(b=>b.textContent===definitions.find(d=>d[0]===key)?.[1]);
          if(button)button.setAttribute('aria-pressed',String(source.show));
        }
        if (scene.sensor) setSensor(scene.sensor);
        if (scene.hud===false) setHud(false);
        if (scene.detection) setDetection(true);
      } catch(error) { console.warn('Scene restore failed',error); }
    }
    document.addEventListener('keydown',event=>{
      if (event.target instanceof HTMLInputElement || event.target instanceof HTMLTextAreaElement) return;
      const key=event.key.toLowerCase();
      if (key==='1') setSensor('normal');
      if (key==='2') setSensor('nvg');
      if (key==='3') setSensor('flir');
      if (key==='4') setSensor('crt');
      if (key==='5') setSensor('noir');
      if (key==='6') setSensor('normal');
      if (key==='h') setHud(!hudEnabled);
      if (key==='d') setDetection(!detectionEnabled);
      if (key==='c' && !cockpit.disabled) (cockpitMode ? leaveCockpit : enterCockpit)();
      if (key==='escape') {
        cockpitMode=false; viewer.trackedEntity=undefined; setTargetLock(null);
        if (nearbyPanel) nearbyPanel.hidden=true;
      }
    });
    timeline.oninput=()=>{
      const frame=history[Number(timeline.value)];
      if(!frame || !state)return;
      replay=true;
      live.setAttribute('aria-pressed','false');
      render({...state,...frame.data});
      historyTime.textContent=`Запись сеанса: ${new Date(frame.time).toLocaleTimeString('ru-RU')}`;
      status.textContent='ВОСПРОИЗВЕДЕНИЕ: ранее загруженные позиции этого сеанса. Это не архив провайдеров; карта и здания показаны текущие.';
    };
    live.onclick=()=>{
      if (following && liveAircraft) {
        status.textContent = 'Отслеживание самолёта требует постоянного эфира';
        return;
      }
      replay=false; liveAircraft=!liveAircraft;
      live.setAttribute('aria-pressed',String(liveAircraft));
      live.textContent=liveAircraft?'Ⅱ Остановить эфир':'В эфир';
      timeline.value=timeline.max;historyTime.textContent='Текущие загруженные данные';
      if(state)render(state);
      if (liveAircraft) liveAircraftTick();
    };
    async function liveAircraftTick() {
      if (!liveAircraft) return;
      try {
        const response=await fetch(
          aircraftGlobalMode ? '/aircraft-global' : '/aircraft',
          {headers:{'X-QTV':'1'},cache:'no-store'});
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        await refresh(false);
      } catch(e) { console.warn('Live aircraft refresh failed',e); }
      if (liveAircraft) setTimeout(liveAircraftTick,15000);
    }
    async function loadBuildings(force=false) {
      if(buildingRequest || !state)return;
      if(viewer.camera.positionCartographic.height>25000) {
        buildingStatus.textContent='Приблизьте город для загрузки зданий (высота камеры до 25 км).';return;
      }
      const picked=viewer.camera.pickEllipsoid(
        new C.Cartesian2(viewer.canvas.clientWidth/2,viewer.canvas.clientHeight/2),viewer.scene.globe.ellipsoid);
      if(!picked)return;
      const center=C.Cartographic.fromCartesian(picked);
      const lat=C.Math.toDegrees(center.latitude),lon=C.Math.toDegrees(center.longitude);
      const key=`${lat.toFixed(3)},${lon.toFixed(3)}`;
      if(!force && key===buildingCenter)return;
      buildingRequest=true;
      buildingStatus.textContent='Загружаю 3D-здания OSM через C#…';
      try {
        const response=await fetch(`/buildings?lat=${lat.toFixed(5)}&lon=${lon.toFixed(5)}`,{headers:{'X-QTV':'1'}});
        if(!response.ok)throw new Error(`HTTP ${response.status}`);
        const buildings=await response.json();
        if(!Array.isArray(buildings))throw new Error('Неверные данные');
        localBuildings=buildings;buildingCenter=key;render(state);
        buildingStatus.textContent=`Зданий: ${buildings.length} · OpenStreetMap · часть высот оценочная.`;
      }catch(error){buildingStatus.textContent=`Здания недоступны: ${error.message}. Нажмите «Загрузить дома здесь» для повтора.`;}
      finally{buildingRequest=false;}
    }
    let viewTimer;
    viewer.camera.moveEnd.addEventListener(()=>{
      clearTimeout(buildingTimer);
      buildingTimer=setTimeout(()=>loadBuildings(),1200);
      clearTimeout(viewTimer);
      viewTimer=setTimeout(async ()=>{
        const rect = viewer.camera.computeViewRectangle(viewer.scene.globe.ellipsoid);
        if (!rect) return;
        const lat = C.Math.toDegrees((rect.south + rect.north) / 2);
        const lon = C.Math.toDegrees((rect.west + rect.east) / 2);
        try {
          // Перемещение камеры не фильтрует уже выбранный глобальный список.
          const rectMinLat=C.Math.toDegrees(rect.south);
          const rectMaxLat=C.Math.toDegrees(rect.north);
          const rectMinLon=C.Math.toDegrees(rect.west);
          const rectMaxLon=C.Math.toDegrees(rect.east);
          await fetch(`/view?lat=${lat.toFixed(4)}&lon=${lon.toFixed(4)}` +
            `&minLat=${rectMinLat.toFixed(4)}&minLon=${rectMinLon.toFixed(4)}` +
            `&maxLat=${rectMaxLat.toFixed(4)}&maxLon=${rectMaxLon.toFixed(4)}`,
            {headers:{'X-QTV':'1'}});
          if (sources.aircraft?.show && !aircraftGlobalMode) {
            await fetch('/aircraft',{headers:{'X-QTV':'1'},cache:'no-store'});
            await refresh(false);
          }
        } catch(e){}
      },2000);
    });
    document.querySelector('#reload-buildings')?.addEventListener('click',()=>loadBuildings(true));
    async function refresh(schedule=true) {
      try {
        let response;
        for (let attempt = 0; attempt < 2; attempt++) {
          try { response = await fetch('/state',{headers:{'X-QTV':'1'},cache:'no-store'}); break; }
          catch (e) { if (attempt === 1) throw e; await new Promise(r=>setTimeout(r,800)); }
        }
        if(!response.ok)throw new Error('Нет связи с приложением C#');
        state=await response.json();
        // Локальная разметка пользователя не должна пропадать при обновлении.
        state.points = (state.points || []).concat(localPoints);
        state.lines = (state.lines || []).concat(localLines);
        state.areas = (state.areas || []).concat(localAreas);
        const {aircraft,military,quakes,events,satellites,cameras,fires}=state;
        history.push({time:Date.now(),data:{aircraft,military,quakes,events,satellites,cameras,fires}});
        if(history.length>60)history.shift();
        timeline.max=String(history.length-1);
        if(!replay) {timeline.value=timeline.max;render(state);
          if (following && selectedId) {
            const entry = metadata.get(selectedId);
            viewer.trackedEntity = entry?.source.entities.getById(selectedId);
            updateMonitor();
          }
        }
        if(first){first=false;fly();}
      } catch(error) {status.textContent=`Нет связи с C#-приложением. Откройте глобус кнопкой «Открыть 3D-глобус» в основном окне — адрес меняется при каждом запуске. ${error.message}`;}
      if (schedule && autoRefresh) setTimeout(refresh, following ? 1000 : 3000);
    }
    await refresh();
    restoreScene();
    if (new URLSearchParams(location.hash.slice(1)).get('scene')) {
      try {
        const scene=JSON.parse(decodeURIComponent(escape(atob(new URLSearchParams(location.hash.slice(1)).get('scene')))));
        if (scene.target) {
          const entry=metadata.get(scene.target);
          if (entry) viewer.selectedEntity=entry.entity;
        }
      } catch(error) {}
    }
  // Глобальный радар RainViewer: работает без ключа и не ограничен США.
  let rainLayer = null;
  const weatherLegend = document.querySelector('#weather-legend');
  async function getWeatherStatus() {
    const camera = viewer.camera.positionCartographic;
    if (!camera) return '';
    const lat = C.Math.toDegrees(camera.latitude);
    const lon = C.Math.toDegrees(camera.longitude);
    const response = await fetch(
      `/weather?lat=${lat.toFixed(4)}&lon=${lon.toFixed(4)}`,
      {cache:'no-store',headers:{'X-QTV':'1'}});
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const weather = await response.json();
    const code = Number(weather.weatherCode);
    const type = (code >= 71 && code <= 86) ? 'СНЕГ' :
      ((code >= 51 && code <= 67) || (code >= 80 && code <= 82)) ? 'ДОЖДЬ' :
      code >= 95 ? 'ГРОЗА/ГРАД' : 'БЕЗ ОСАДКОВ';
    return `T ${Number(weather.temperature).toFixed(1)}°C · ` +
      `ощущается ${Number(weather.feelsLike).toFixed(1)}°C · ` +
      `${type} · ` +
      `дождь ${Number(weather.rain).toFixed(1)} мм · ` +
      `снег ${Number(weather.snowfall).toFixed(1)} см · ` +
      `осадки ${Number(weather.precipitation).toFixed(1)} мм · ` +
      `ветер ${Number(weather.windSpeed).toFixed(0)} км/ч ` +
      `${Number(weather.windDirection).toFixed(0)}°`;
  }
  const rainButton = document.createElement('button');
  rainButton.textContent = 'Осадки RainViewer';
  rainButton.setAttribute('aria-pressed','false');
  rainButton.title = 'Глобальный метеорадар RainViewer; покрытие зависит от региона';
  rainButton.onclick = async () => {
    if (rainLayer) {
      rainLayer.show = !rainLayer.show;
      rainButton.setAttribute('aria-pressed', String(rainLayer.show));
      if (weatherLegend) weatherLegend.style.display = rainLayer.show ? 'block' : 'none';
      return;
    }
    rainButton.disabled = true;
    status.textContent = 'Загружаю карту осадков RainViewer…';
    try {
      const response = await fetch('/weather-radar',{cache:'no-store',headers:{'X-QTV':'1'}});
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      const frame = await response.json();
      if (!frame?.host || !frame?.path ||
          frame.host !== 'https://tilecache.rainviewer.com' ||
          !frame.path.startsWith('/v2/radar/')) {
        throw new Error('RainViewer не вернул безопасный кадр радара');
      }
      const provider = new C.UrlTemplateImageryProvider({
        url: `${frame.host}${frame.path}/256/{z}/{x}/{y}/2/1_1.png`,
        maximumLevel: 7,
        credit: 'RainViewer'
      });
      rainLayer = viewer.imageryLayers.addImageryProvider(provider, 1);
      rainLayer.show = true;
      rainButton.setAttribute('aria-pressed','true');
      if (weatherLegend) weatherLegend.style.display = 'block';
      let weatherText = '';
      try { weatherText = ` · ${await getWeatherStatus()}`; }
      catch { /* Радар остаётся рабочим, даже если прогноз временно недоступен. */ }
      status.textContent = `Осадки RainViewer включены · кадр ${new Date(frame.time * 1000).toLocaleTimeString('ru-RU')} · прозрачное = нет осадков или покрытия${weatherText}`;
    } catch (error) {
      status.textContent = `Осадки RainViewer недоступны: ${error.message}`;
    } finally {
      rainButton.disabled = false;
    }
  };
  document.querySelector('#layers').append(rainButton);
  const forecastSource = new C.CustomDataSource('weather-forecast');
  viewer.dataSources.add(forecastSource);
  forecastSource.show = false;
  const forecastLegend = document.querySelector('#forecast-legend');
  const forecastButton = document.createElement('button');
  forecastButton.textContent = 'Прогноз Open‑Meteo · планета';
  forecastButton.setAttribute('aria-pressed','false');
  forecastButton.title = 'Температура, дождь, снег и ветер по всей планете';
  function forecastColor(point) {
    const snow = point.snowfall > 0 || (point.weatherCode >= 71 && point.weatherCode <= 86);
    const rain = point.rain > 0 || point.precipitation > 0 ||
      (point.weatherCode >= 51 && point.weatherCode <= 67) ||
      (point.weatherCode >= 80 && point.weatherCode <= 82);
    if (point.weatherCode >= 95) return C.Color.fromCssColorString('#d946ef').withAlpha(.52);
    if (snow) return C.Color.fromCssColorString('#d9f3ff').withAlpha(.62);
    if (rain) return C.Color.fromCssColorString('#3285ff').withAlpha(.52);
    const temperature = Math.max(-30, Math.min(35, point.temperature));
    const amount = (temperature + 30) / 65;
    return C.Color.fromHsl((0.62 - amount * 0.62), .78, .5, .25);
  }
  forecastButton.onclick = async () => {
    if (forecastSource.entities.values.length > 0) {
      forecastSource.show = !forecastSource.show;
      forecastButton.setAttribute('aria-pressed',String(forecastSource.show));
      if (forecastLegend) forecastLegend.style.display = forecastSource.show ? 'block' : 'none';
      return;
    }
    forecastButton.disabled = true;
    status.textContent = 'Загружаю прогноз Open‑Meteo по России…';
    try {
      const response = await fetch('/weather-forecast',
        {cache:'no-store',headers:{'X-QTV':'1'}});
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      const points = await response.json();
      for (const point of points) {
        const lat = Number(point.lat), lon = Number(point.lon);
        if (!Number.isFinite(lat) || !Number.isFinite(lon)) continue;
        const west = Math.max(-180, lon - 5);
        const east = Math.min(180, lon + 5);
        const south = Math.max(-90, lat - 2.5);
        const north = Math.min(90, lat + 2.5);
        if (east <= west || north <= south) continue;
        const cell = C.Rectangle.fromDegrees(west, south, east, north);
        const snow = point.snowfall > 0 ||
          (point.weatherCode >= 71 && point.weatherCode <= 86);
        const rain = point.rain > 0 || point.precipitation > 0;
        forecastSource.entities.add({
          id:`forecast:${lat}:${lon}`,
          name:snow ? 'Снег' : rain ? 'Дождь' : `Температура ${Number(point.temperature).toFixed(0)}°C`,
          rectangle:{
            coordinates:cell,
            material:forecastColor(point),
            outline:true,
            outlineColor:C.Color.WHITE.withAlpha(.16)
          },
          label:{
            text:`${Number(point.temperature).toFixed(0)}°`,
            font:'12px sans-serif',
            fillColor:C.Color.WHITE,
            showBackground:true,
            backgroundColor:C.Color.BLACK.withAlpha(.55),
            distanceDisplayCondition:new C.DistanceDisplayCondition(0, 1800000)
          }
        });
      }
      forecastSource.show = true;
      forecastButton.setAttribute('aria-pressed','true');
      if (forecastLegend) forecastLegend.style.display = 'block';
      status.textContent = `Прогноз Open‑Meteo включён · планета · ячейки: ${forecastSource.entities.values.length} · цветом показаны температура, дождь и снег`;
    } catch (error) {
      status.textContent = `Прогноз Open‑Meteo недоступен: ${error.message}`;
    } finally {
      forecastButton.disabled = false;
    }
  };
  document.querySelector('#layers').append(forecastButton);
  } catch(error) {status.textContent=`Ошибка 3D: ${error.message}`;}
})();
