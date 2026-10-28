const {Deck, TerrainLayer, SolidPolygonLayer, PathLayer, FlyToInterpolator} = deck;

const COLORS = [[46, 158, 91], [242, 194, 48], [240, 124, 30], [214, 49, 43]];
const NONE = [154, 154, 154];
const GRADE_KO = ['낮음', '주의', '경고', '위험'];
const hex = c => `rgb(${c.join(',')})`;
const gradeColor = g => (g >= 0 ? COLORS[g] : NONE);
const $ = id => document.getElementById(id);

let cfg, meta, buildings = [], grades = [], scores = [], riskVersion = -1, stateCache, selected = null;
let deckgl, chart, naverLoaded = null;
let sewerStations = [];
let vulnerable = new Set();   // 평상시 취약 건물 (정적 취약성 상위) → 등급 색과 별개로 보라 테두리
const VULN = [123, 44, 191];
let mode = 'live';   // 'live' 실시간 | 'replay' 2022-08-08 사례
// 재생 상태는 브라우저마다 따로 둔다 (다른 사람의 재생 조작과 무관)
const player = {step: 0, playing: false, speed: 60, lastTick: 0};
const q = path => path + (path.includes('?') ? '&' : '?') + `mode=${mode}` + (mode === 'replay' ? `&step=${player.step}` : '');
const adminToken = (() => {
  try {
    const t = new URLSearchParams(location.search).get('admin');
    if (t) localStorage.setItem('adminToken', t);
    return localStorage.getItem('adminToken');
  } catch { return null; }
})();
const banjiha = [], others = [];

async function api(path, opts) {
  if (window.STATIC_API) return window.STATIC_API(path, opts);   // 공개 웹(정적 호스팅): static-adapter.js
  const r = await fetch(path, opts);
  const body = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(body.detail || `HTTP ${r.status}`);
  return body;
}

// ---------- 3D 장면 ----------
function ring3d(b, dz) {
  return b.p.map(([x, y]) => [x, y, dz]);
}

let terrainLayer = null;

// 지형은 한 번만 만든다. 매번 새 extent 배열로 만들면 타일을 다시 받아 지형이 깜박인다.
function getTerrain() {
  if (terrainLayer) return terrainLayer;
  const [w, s, e, n] = meta.bounds;
  const pad = 0.012;
  terrainLayer = new TerrainLayer({
    id: 'terrain',
    minZoom: 12, maxZoom: window.STATIC_API ? 16 : 17, strategy: 'no-overlap',
    elevationDecoder: {rScaler: 6553.6, gScaler: 25.6, bScaler: 0.1, offset: -10000},
    elevationData: window.STATIC_API ? 'data/terrain/{z}/{x}/{y}.png' : '/api/terrain/{z}/{x}/{y}.png',
    texture: 'https://tile.openstreetmap.org/{z}/{x}/{y}.png',
    extent: [w - pad, s - pad, e + pad, n + pad],
    meshMaxError: 1,
    opacity: 0.8,
    color: [210, 214, 205],
  });
  return terrainLayer;
}

function layers() {
  const terrain = getTerrain();
  const ctx = new SolidPolygonLayer({
    id: 'others', data: others, extruded: true, pickable: true,
    getPolygon: b => ring3d(b, (b.z ?? 0) - 2),
    getElevation: b => b.h + 2,
    getFillColor: [170, 172, 176, 110],
    material: {ambient: 0.5, diffuse: 0.5},
  });
  const above = new SolidPolygonLayer({
    id: 'banjiha-above', data: banjiha, extruded: true, pickable: true,
    getPolygon: b => ring3d(b, (b.z ?? 0) - 2),
    getElevation: b => b.h + 2,
    getFillColor: b => [...gradeColor(grades[b.id]), 200],
    updateTriggers: {getFillColor: `${mode}:${riskVersion}`},
    transitions: {getFillColor: 500},
  });
  const below = new SolidPolygonLayer({
    id: 'banjiha-below', data: banjiha, extruded: true, pickable: true,
    getPolygon: b => ring3d(b, (b.z ?? 0) - b.bd - 2),
    getElevation: b => b.bd + 2.3,
    getFillColor: b => [...gradeColor(grades[b.id]), 255],
    updateTriggers: {getFillColor: `${mode}:${riskVersion}`},
    transitions: {getFillColor: 500},
  });
  const sel = new PathLayer({
    id: 'selected', data: selected ? [selected] : [],
    getPath: b => ring3d(b, (b.z ?? 0) + b.h + 0.5), getColor: [31, 111, 235], getWidth: 3, widthUnits: 'pixels',
  });
  const sewer = new deck.ColumnLayer({
    id: 'sewer', data: sewerStations, pickable: true, diskResolution: 12, radius: 18, extruded: true,
    getPosition: s => [s.lng, s.lat], getElevation: s => 40 + 160 * Math.min(s.util ?? 0, 1.5),
    getFillColor: s => s.util == null ? [120, 120, 120] : s.util >= 1 ? [214, 49, 43] : s.util >= 0.9 ? [240, 124, 30] : s.util >= 0.7 ? [242, 194, 48] : [47, 127, 216],
    updateTriggers: {getFillColor: `${mode}:${riskVersion}`, getElevation: `${mode}:${riskVersion}`},
  });
  const vul = new PathLayer({
    id: 'vulnerable', data: banjiha.filter(b => vulnerable.has(b.id)),
    getPath: b => [...ring3d(b, (b.z ?? 0) + b.h + 0.4), ring3d(b, (b.z ?? 0) + b.h + 0.4)[0]],
    getColor: [...VULN, 230], getWidth: 2.5, widthUnits: 'pixels', widthMinPixels: 1.5,
    updateTriggers: {data: vulnerable.size},
  });
  return [terrain, ctx, below, above, vul, sewer, sel];
}

function initDeck() {
  const [w, s, e, n] = meta.bounds;
  deckgl = new Deck({
    parent: $('scene'),
    initialViewState: {longitude: (w + e) / 2, latitude: (s + n) / 2, zoom: 14.2, pitch: 55, bearing: -20, maxPitch: 80},
    controller: true,
    layers: layers(),
    getTooltip: ({object}) => object && (object.station ? {
      html: `하수관 수위계 ${object.station}<br>${object.query || ''}<br>수위 ${object.level_m ?? '-'}m · 용량 대비 ${object.util != null ? Math.round(object.util * 100) + '%' : '자료 없음'}<br>${object.last_ts ? object.last_ts.slice(11) + ' 측정' : ''}`,
    } : object.p && {
      html: `신림동 ${object.j}<br>${object.u || ''} · 지상 ${object.fu}층 · 지하 ${object.fd}층` +
        (object.b ? `<br>위험: ${grades[object.id] >= 0 ? GRADE_KO[grades[object.id]] : '데이터 없음'} (${scores[object.id] ?? '-'}점)` : ''),
    }),
    onClick: ({object}) => object && object.p && select(object.id, false),
  });
}

const redraw = () => {
  if (deckgl) deckgl.setProps({layers: layers()});
  recolor2d();
};

// 고른 건물로 확대: 건물 크기에 맞춰 가깝게(줌 18.3~19.5), 왼쪽 요약 패널·오른쪽 상세 패널(휴대폰은 아래 시트)에
// 가리지 않는 남은 화면의 가운데에 오도록 중심을 옮긴다.
function flyTo(b) {
  const xs = b.p.map(p => p[0]), ys = b.p.map(p => p[1]);
  const cx = (Math.min(...xs) + Math.max(...xs)) / 2, cy = (Math.min(...ys) + Math.max(...ys)) / 2;
  const v = deckgl.getViewports()[0];   // 링크로 바로 열면 첫 그리기 전이라 아직 없을 수 있음
  const W = innerWidth, H = innerHeight, phone = matchMedia('(max-width: 760px)').matches;
  const pad = phone ? {left: 0, right: 0, top: 90, bottom: Math.round(H * 0.5)}
    : {left: ($('left').getBoundingClientRect().right || 0) + 12, top: 60, bottom: 70,
       right: 24};
  const span = Math.max((Math.max(...xs) - Math.min(...xs)) * 88000, (Math.max(...ys) - Math.min(...ys)) * 111000, 8);   // m (위도 37.5°)
  const room = Math.max(160, Math.min(W - pad.left - pad.right, H - pad.top - pad.bottom));   // 남은 화면 (px)
  const cosLat = Math.cos(cy * Math.PI / 180);
  // 건물이 남은 화면의 약 45%를 차지하는 줌 (줌 z에서 화면 1px = 156543·cosφ / 2^z m).
  // 18.2 넘게는 안 됨: 지형 고도(신림동 ≈ 90m)를 올린 장면이라 카메라가 지형에 닿아 화면이 비어 버림 (18.5부터, 2026-10-26 확인)
  const zoom = Math.max(17.6, Math.min(18.2, Math.log2(156543.03 * cosLat * room * 0.45 / span)));
  const mpp = 156543.03 * cosLat / 2 ** zoom;
  // 남은 화면의 가운데(화면 중심에서 오른쪽 dx, 아래 dy px)에 건물이 오도록 카메라 중심을 반대로 옮긴다. 기울기 60°라 세로 거리는 약 1.8배
  const dx = (pad.left - pad.right) / 2, dy = (pad.top - pad.bottom) / 2;
  const th = (v ? v.bearing : last3d.bearing) * Math.PI / 180;               // 화면 오른쪽 = (cosθ, −sinθ), 위 = (sinθ, cosθ) (동, 북)
  const east = -dx * mpp * Math.cos(th) + dy * mpp * 1.8 * Math.sin(th);
  const north = dx * mpp * Math.sin(th) + dy * mpp * 1.8 * Math.cos(th);
  deckgl.setProps({initialViewState: {
    bearing: v ? v.bearing : last3d.bearing, maxPitch: 80, longitude: cx + east / 88000, latitude: cy + north / 111000,
    zoom, pitch: 60, transitionDuration: 1200, transitionInterpolator: new FlyToInterpolator(),
  }});
}

// ---------- 상태 폴링 ----------
async function refresh() {
  try {
    const st = await api(q('/api/state'));
    if (st.mode !== mode) return;   // 모드 전환 중 늦게 도착한 응답은 버림
    stateCache = st;
    renderState(st);
    if (st.version !== riskVersion) {
      const r = await api(q('/api/risk'));
      if (st.mode !== mode) return;
      grades = r.grades; scores = r.scores; riskVersion = r.version;
      redraw();
      if (selected) loadDetail(selected.id);
    }
  } catch (e) { console.warn(e); }
}

let loopTimer = 0;
function loop() {
  clearTimeout(loopTimer);
  // 재생 중이면 배속에 맞춰 한 단계(5분)씩 넘긴다 (×60이면 실제 5초 = 재생 5분)
  if (mode === 'replay' && player.playing) {
    const now = Date.now();
    if (now - player.lastTick >= stepMin() * 60000 / player.speed) {
      player.lastTick = now;
      if (player.step >= cfg.replay_times.length - 1) player.playing = false;
      else player.step += 1;
    }
  }
  const wait = mode === 'replay' ? (player.playing ? 250 : 1000) : 15000;
  refresh().finally(() => { clearTimeout(loopTimer); loopTimer = setTimeout(loop, wait); });
}

function renderState(st) {
  const t = new Date(st.sim_time);
  $('simTime').textContent = `${t.getMonth() + 1}/${t.getDate()} ${String(t.getHours()).padStart(2, '0')}:${String(t.getMinutes()).padStart(2, '0')}`;
  const c = st.current;
  $('rainNow').textContent = !c ? '강우 자료 부족' : `60분 ${c.r60}mm · 30분강도 ${c.i30}mm/h`;
  if (st.live) {
    const L = st.live, g = Object.entries(L.last_by_gauge || {}).map(([k, v]) => `${k} ${v}mm`).join(', ');
    $('liveStatus').innerHTML = `마지막 관측 ${L.last_ts ? L.last_ts.slice(11) : '-'} (${g || '자료 없음'}) · ` +
      `최근 60분 자료 ${L.steps_last_hour}/6개` +
      (L.steps_last_hour < L.min_steps ? ` <b>— ${L.min_steps}개 이상 쌓이면 판정 시작</b>` : '') +
      `<br>수신 확인 ${L.last_fetch ? L.last_fetch.slice(11) : '-'} · ${L.key}` +
      (L.error ? `<br><span style="color:#b42318">강우 수집 오류: ${L.error}</span>` : '') +
      (L.sewer_error ? `<br><span style="color:#b42318">하수관 수집 오류: ${L.sewer_error}</span>` : '');
  } else {
    $('liveStatus').innerHTML = '';
  }
  // 자료 출처 (조용히 다른 경로로 대체되지 않게 화면에 표시)
  $('dataSource').textContent = mode === 'replay' ? '' : cfg.static
    ? `자료 출처: GitHub Actions 10분 수집분${st.exported_at ? ` (${st.exported_at.slice(11, 16)} 내보냄)` : ''}`
    : '자료 출처: 이 서버가 서울시·기상청 API에서 직접 수집';
  const qc = st.qc || [];
  $('qcBox').innerHTML = qc.length ? `<details><summary>입력 자료 확인 필요 ${qc.length}건 (값은 고치지 않음)</summary><ul class="reasons">${qc.map(f =>
    `<li>${f.ts.slice(11, 16)} ${f.kind === 'rain' ? '강우계' : '하수관'} ${f.id}: ${f.value} — ${f.reason}</li>`).join('')}</ul></details>` : '';
  timelineUi(st);
  const keys = ['낮음', '주의', '경고', '위험', '데이터 없음'];
  $('counts').innerHTML = keys.map((k, i) =>
    `<div style="background:${hex(i < 4 ? COLORS[i] : NONE)}"><b>${st.counts[k]}</b>${k}</div>`).join('');
  const cf = st.confidence, op = st.openings;
  $('riskSummary').innerHTML = `60분 안 개구부 유입 예상 <b>${st.flood_soon}</b>동 · 신뢰도 높음 ${cf.HIGH} / 보통 ${cf.MEDIUM} / 낮음 ${cf.LOW}` +
    `<br>개구부 입력 ${op.buildings_with_input}동, 나머지는 평균 문턱 ${op.imputed_sill_m != null ? Math.round(op.imputed_sill_m * 100) + 'cm' : '-'}로 대체 · 모델 ${st.model_version}`;
  sewerStations = st.sewer || [];
  if (st.vulnerable && st.vulnerable.length !== vulnerable.size) { vulnerable = new Set(st.vulnerable); redraw(); }
  const f = st.forecast;
  const src = st.live ? `기상청 초단기예보 ${st.forecast_rain?.base || ''} 발표` : '재생 모드는 이후 실제값 사용';
  $('forecast').textContent = f[30]
    ? `예측(${src}) · +30분 위험 ${f[30].counts['위험']}동, 경고 ${f[30].counts['경고']}동 · +60분 위험 ${f[60].counts['위험']}동, 경고 ${f[60].counts['경고']}동`
    : (st.live ? `30·60분 예측 없음${st.forecast_rain?.error ? ' — ' + st.forecast_rain.error : ''}` : '');
  $('topList').innerHTML = st.top.map(x =>
    `<li data-bid="${x.bid}"><span class="dot" style="background:${hex(gradeColor(x.grade))}"></span>신림동 ${x.jibun} <span class="muted">${x.score}점` +
    `${x.t_flood > 0 ? ` · ${x.t_flood}분 뒤 유입` : x.t_flood === 0 ? ' · 유입 중' : ''}</span></li>`).join('');
  $('alertList').innerHTML = mode === 'replay' ? '<li class="muted">재생 모드에서는 알림을 보내지 않습니다.</li>' : st.alerts.length ? st.alerts.map(a =>
    `<li>${a.sim_time.slice(11)} 신림동 ${buildings[a.bid]?.j ?? a.bid} → ${GRADE_KO[a.grade]} (${a.channel.startsWith('gmail') ? '메일 발송' : '개발용 저장(Gmail 미설정)'}${a.channel.includes('pre') ? ' · 사전경보' : ''})</li>`).join('')
    : '<li class="muted">아직 없음</li>';
  updateChart(st);
}

function updateChart(st) {
  const cur = st.cycle_time.slice(11, 16);
  const fr = st.forecast_rain && st.forecast_rain.times ? st.forecast_rain : {times: [], mm: []};
  const labels = [...st.rain.times, ...fr.times];
  const values = [...st.rain.mm, ...fr.mm];
  const nObs = st.rain.times.length;
  if (!chart) {
    chart = new Chart($('rainChart'), {
      type: 'bar',
      data: {labels, datasets: [{data: values, backgroundColor: []}]},
      options: {
        animation: false, plugins: {legend: {display: false}, tooltip: {callbacks: {label: c => `${c.raw} mm/10분`}}},
        scales: {x: {ticks: {maxTicksLimit: 8, font: {size: 10}}}, y: {title: {display: true, text: 'mm/10분', font: {size: 10}}}},
        onClick: (_, els) => els.length && mode === 'replay' &&
          seekTo(chart.data.labels[els[0].index]),
      },
    });
  }
  chart.data.labels = labels;
  chart.data.datasets[0].data = values;
  const idx = mode === 'replay' ? st.rain.times.indexOf(cur) : nObs - 1;
  // 진한 파랑 = 관측(현재까지), 연한 파랑 = 재생 중 아직 안 온 시각, 주황 = 기상청 예보
  chart.data.datasets[0].backgroundColor = labels.map((_, i) => (i >= nObs ? '#f0a35e' : i <= idx ? '#2f7fd8' : '#bcd3ee'));
  chart.update('none');
}

// ---------- 상세 패널 ----------
// 실내 침수: 바깥 물깊이와 따로, 입구로 들어온 물을 시간에 따라 쌓아 계산한 값 (src/engine/indoor.py)
const ENTRY_KO = {surface: '지표수 입구', sewer: '하수 역류 입구', none: ''};
const ATTR_KO = {area_m2: '면적', floor_m: '바닥 높이', height_m: '넘침 높이', width_m: '입구 폭', sill_m: '문턱',
  check_valve: '체크밸브', drain_cda_m2: '배수구 크기'};
function indoorBox(d) {
  const I = d.indoor;
  if (!I || !I.depth_m) return '';
  const cm = v => (v == null ? '-' : `${Math.round(v * 100)}cm`);
  const m3 = v => (v == null ? '-' : `${v.toFixed(1)}㎥`);
  const last = I.depth_m.length - 1, out0 = d.prediction?.ground_flood_depth_m?.[0];
  const when = I.t_report_min == null ? `60분 안 실내 ${cm(I.report_depth_m)} 도달 예상 없음`
    : I.t_report_min === 0 ? `<b style="color:#b42318">지금 실내 ${cm(I.report_depth_m)} 이상</b>`
    : `<b>약 ${I.t_report_min}분 뒤 실내 ${cm(I.report_depth_m)} 도달 예상</b>`;
  const node = n => {
    const parts = [];
    if (n.entry !== 'none') parts.push(`${ENTRY_KO[n.entry]}${n.sill_m != null ? ` · 문턱 ${cm(n.sill_m)}` : ''}${n.width_m != null ? ` · 폭 ${n.width_m}m` : ''}` +
      (n.entry === 'sewer' ? ` · 체크밸브 ${n.check_valve == null ? '모름' : n.check_valve ? '있음' : '없음'}` : '') +
      (n.barrier_m ? ` · 차수판 ${cm(n.barrier_m)}` : ''));
    if (n.storage) parts.push(`물이 쌓이는 칸 · 면적 ${n.area_m2}㎡ · 바닥 지면 ${cm(n.floor_m)} · ` +
      (n.next ? `${cm(n.height_m)} 차면 다음 칸으로` : `최대 ${cm(n.height_m)} (천장)`));
    else if (n.entry === 'none') parts.push('통과 공간');
    const nx = I.nodes.find(m => m.id === n.next);
    const asm = (n.assumed || []).map(a => ATTR_KO[a] || a);
    return `<li><b>${n.kind || n.id}</b>${n.occupied ? ' (사는 곳)' : ''}: ${parts.join(' · ')}${nx ? ` → ${nx.kind || nx.id}` : ''}` +
      (asm.length ? ` <span class="tag-assumed" title="실측 자료가 없어 가정한 값">가정: ${asm.join(', ')}</span>` : '') + '</li>';
  };
  return `<div class="box"><b>실내 침수 (들어온 물 누적)</b>
    <div class="small" style="margin:4px 0">${when}</div>
    <dl>
      <dt>실내 수위</dt><dd>지금 ${cm(I.depth_m[0])} → 60분 뒤 ${cm(I.depth_m[last])} <span class="muted small">(반지하 바닥 기준)</span></dd>
      <dt>바깥 물깊이</dt><dd>지금 ${cm(out0)} <span class="muted small">(지면 기준) — 바깥은 흘러 지나가고 실내는 쌓이므로 같지 않음</span></dd>
      ${I.protected_depth_m ? `<dt>차수판 세우면</dt><dd>지금 ${cm(I.protected_depth_m[0])} → 60분 뒤 ${cm(I.protected_depth_m[last])}</dd>` : ''}
      <dt>들어온 물</dt><dd>지표수 ${m3(I.vol_surface_m3?.[0])} · 하수 역류 ${m3(I.vol_sewer_m3?.[0])} <span class="muted small">(최근 6시간 누적)</span></dd>
    </dl>
    <div class="small"><b>공간망</b> <span class="muted">${I.source}</span></div>
    <ul class="reasons">${I.nodes.map(node).join('')}</ul>
    ${I.grade ? '' : '<div class="muted small">등급은 아직 기존 방식(개구부 초과)으로 정합니다 — 실내 수위는 참고 표시.</div>'}</div>`;
}

// 과거 침수 이력(서울시 침수흔적도) · 가까운 빗물펌프장 · 건축물대장 지하층 용도 (자료가 있는 것만)
function contextBox(d) {
  const c = d.context || {}, fh = c.flood_history || [], reg = c.register, pump = c.pump;
  const regTxt = !reg ? '<span class="muted">아직 받지 않음 (건축HUB 층별개요)</span>'
    : !reg.basement.length ? '대장에 지하층 기록 없음'
    : `${reg.basement_residential === 1 ? '<b>지하 주거로 등록</b>' : reg.basement_residential === 0 ? '<b>지하 비주거로 등록</b> <span class="muted small">(지하실 등이어도 실제 거주가 흔함 — 확인 필요)</span>' : ''} · ` +
      reg.basement.map(f => `${f.dong ? f.dong + ' ' : ''}${f.name} ${f.use}${f.area_m2 ? ` ${Math.round(f.area_m2)}㎡` : ''}`).join(', ');
  return `<dl>
      <dt>과거 침수</dt><dd>${fh.length ? `<b>${fh.length}회</b> — ` + fh.map(h =>
        `${h.date}${h.depth_m ? ` (${Math.round(h.depth_m * 100)}cm)` : ''}${h.kind !== '조사' ? ' <span class="muted small">신고</span>' : ''}`).join(', ')
        : '<span class="muted">기록 없음</span>'} <span class="muted small">서울시 침수흔적도 2010~2025</span></dd>
      <dt>빗물펌프장</dt><dd>${pump ? `${pump.name} (${pump.dist_m.toLocaleString()}m)` : '-'}</dd>
      <dt>대장 지하층</dt><dd>${regTxt}</dd>
    </dl>`;
}

async function select(bid, fly = true) {
  selected = buildings[bid];
  redraw();
  if (fly) (view === '2d' ? pan2d(selected) : flyTo(selected));
  await loadDetail(bid);
}

async function loadDetail(bid) {
  const d = await api(q(`/api/building/${bid}`));
  selectedGid = d.gid;
  history.replaceState(null, '', d.gid ? `?mode=${mode}&gid=${d.gid}` : `?mode=${mode}&bid=${bid}`);
  const g = d.grade;
  const pct = v => (v == null ? '-' : `${Math.round(v * 100)}cm`);
  const bar = d.levels ? `<div class="hbar">${d.horizons.map((h, i) =>
    `<div title="+${h}분 ${d.levels[i] >= 0 ? GRADE_KO[d.levels[i]] : '판정 불가'}" style="background:${hex(gradeColor(d.levels[i]))}">${h ? '+' + h : '지금'}</div>`).join('')}</div>` : '';
  const confC = {HIGH: '#17602f', MEDIUM: '#7a5300', LOW: '#b42318'};
  const conf = d.confidence ? `<span class="conf" style="color:${confC[d.confidence.level]};border-color:${confC[d.confidence.level]}">신뢰도 ${({HIGH: '높음', MEDIUM: '보통', LOW: '낮음'})[d.confidence.level]} ${d.confidence.score}</span>` : '';
  const eta = d.estimated_flood_time_min == null ? '60분 안 개구부 유입 예상 없음'
    : d.estimated_flood_time_min === 0 ? '<b style="color:#b42318">지금 개구부 높이를 넘는 물이 예상됨</b>'
    : `<b>약 ${d.estimated_flood_time_min}분 뒤(${d.estimated_flood_clock}) 개구부 유입 예상</b>` +
      (d.estimated_protected_flood_time_min != null && d.opening?.barrier_m ? ` · 차수판 설치 시 ${d.estimated_protected_flood_time_min}분 뒤` : '');
  const pr = d.prediction;
  const opq = {manual: '사람 입력', observed: '현장 실측', spaces: '공간망 입력(Revit·직접)', spaces_assumed: '공간망 입력(문턱 가정값)',
    ai_estimate: 'AI 육안 추정(신뢰도 낮음)', imputed: `평균 대체값(입력된 ${d.opening?.imputed_from}동 평균)`};
  const sw = d.sewer;
  const tl = d.alert_timeline ? `<div class="box"><b>이 건물 알림 타임라인 (재생, 실제 발송 없음)</b><ul class="reasons">${d.alert_timeline.length ? d.alert_timeline.map(a =>
    `<li>${a.t.slice(11, 16)} ${a.kind === 'pre' ? `사전경보: ${a.minutes}분 뒤(${a.eta.slice(11, 16)}) ${GRADE_KO[a.level]} 예상${a.t_flood ? ' · 개구부 유입' : ''}` : `현재 경보: ${GRADE_KO[a.level]}`}</li>`).join('') : '<li class="muted">이 시각까지 알림 없음</li>'}</ul></div>` : '';
  const ops = d.openings.length ? d.openings.map(o =>
    `<li>${o.kind === 'door' ? '출입구' : '창문'}: 바깥 지면 위 <b>${(o.sill_above_ground_m * 100).toFixed(0)}cm</b>부터 유입 가능` +
    `${o.barrier_m ? ` (차수판 ${o.barrier_m}m)` : ''} <span class="muted small">${o.source || ''}</span>` +
    (cfg.static ? '' : ` <button type="button" class="op-del" data-oid="${o.id}" aria-label="이 개구부 삭제">삭제</button>`) + `</li>`).join('')
    : '<li class="muted">등록된 개구부 없음 — 거리뷰를 보고 입력할 수 있습니다.</li>';
  // 맨 위: 주민이 바로 알아야 할 것 (지금 등급 · 몇 분 뒤 · 할 일). 근거·수치는 아래 접기 영역
  const VERDICT = [
    ['지금은 침수 위험이 낮습니다.', '비 소식과 재난문자를 확인하세요.'],
    ['비가 오고 있어 주의가 필요합니다.', '창문·출입구 주변 배수구를 확인하고, 차수판이 있으면 준비하세요.'],
    ['곧 물이 들어올 수 있습니다.', '차수판을 설치하고 귀중품·전기제품을 높은 곳으로 옮기세요. 대피 경로를 확인하세요.'],
    ['물이 들어올 위험이 큽니다.', '반지하에 있다면 지금 지상으로 대피하세요. 문이 수압으로 안 열릴 수 있습니다.'],
  ];
  const [vMsg, vDo] = g >= 0 ? VERDICT[g] : ['판정할 자료가 부족합니다.', '공식 재난문자와 기상 특보를 확인하세요.'];
  const verdict = d.is_banjiha ? `
    <div class="verdict" style="border-color:${hex(gradeColor(g))}">
      <div class="v-top"><span class="grade" style="background:${hex(gradeColor(g))}">${g >= 0 ? GRADE_KO[g] : '판정 불가'}${d.score != null ? ` ${Math.round(d.score)}` : ''}</span>${conf}
        ${d.vulnerable ? `<span class="conf" style="color:${hex(VULN)};border-color:${hex(VULN)}">평상시 취약</span>` : ''}
        ${d.context?.flood_history?.length ? `<span class="conf" style="color:#1d5fbf;border-color:#1d5fbf" title="서울시 침수흔적도 2010~2025">과거 침수 ${d.context.flood_history.length}회</span>` : ''}</div>
      <div class="v-msg">${vMsg} ${eta}</div>
      <div class="v-do">${vDo}</div>
      ${bar}
    </div>` : '<div class="verdict" style="border-color:#9a9a9a"><div class="v-msg">반지하 후보가 아닌 건물입니다 (지하층 없음 또는 비주거).</div></div>';
  const actions = `<div class="actions">
      ${d.is_banjiha && !cfg.static ? '<button type="button" class="primary" id="btnGoSub">알림 받기</button>' : ''}
      ${d.is_banjiha ? '<button type="button" id="btnScenOne">시나리오 분석</button>' : ''}
      <button type="button" id="btnSv">거리뷰 · 개구부</button>
    </div>`;
  $('detail').innerHTML = `
    <h2 class="d-addr">${d.address}</h2>
    ${d.road && d.road.road ? `<div class="muted small d-road">도로명 ${d.road.road}${d.road.building ? ` · ${d.road.building}` : ''}</div>` : ''}
    ${verdict}
    ${actions}
    <div id="barrierCmp"></div>
    ${d.is_banjiha ? `<details class="d-sec"><summary>판정 근거 (수심·하수관·점수)</summary><div class="d-body">
      <div class="muted small">${d.index_label}</div>
      <dl>
        <dt>지표면 물깊이</dt><dd>지금 ${pct(pr.ground_flood_depth_m[0])} → 60분 뒤 ${pct(pr.ground_flood_depth_m[6])}</dd>
        <dt>개구부 초과</dt><dd>지금 ${pct(pr.opening_excess_depth_m[0])} → 60분 뒤 ${pct(pr.opening_excess_depth_m[6])}</dd>
        <dt>개구부 문턱</dt><dd>${pct(d.opening?.sill_m)} <span class="muted small">${opq[d.opening?.quality] || ''}</span></dd>
        <dt>하수관 수위계</dt><dd>${sw ? `${sw.station} (${sw.distance_m}m)<br><span class="small">수위 ${sw.level_m ?? '-'}m · ${sw.rise30_cm_min ?? '-'}cm/분 · 용량 대비 ${sw.util_now != null ? Math.round(sw.util_now * 100) + '%' : '-'}</span><br><span class="muted small">용량 기준 ${sw.h_crit_m}m (${sw.h_crit_src})</span>` : '반경 안 수위계 없음'}</dd>
        <dt>점수 구성</dt><dd class="small">개구부 ${d.components.opening[0] ?? '-'} · 하수관 ${d.components.sewer[0] ?? '-'} · 강우 ${d.components.rain[0] ?? '-'} · 지형 ${d.components.terrain[0] ?? '-'}</dd>
      </dl>
      <ul class="reasons">${d.reasons.map(r => `<li>${r}</li>`).join('')}</ul></div></details>` : `<ul class="reasons">${d.reasons.map(r => `<li>${r}</li>`).join('')}</ul>`}
    ${d.is_banjiha && indoorBox(d) ? `<details class="d-sec"><summary>실내 침수 (들어온 물 누적)</summary><div class="d-body">${indoorBox(d)}</div></details>` : ''}
    ${tl ? `<details class="d-sec"><summary>알림 타임라인 (재생)</summary><div class="d-body">${tl}</div></details>` : ''}
    <details class="d-sec"><summary>건물 정보 · 개구부</summary><div class="d-body">
    <dl>
      <dt>용도</dt><dd>${d.use || '-'} · ${d.structure || ''}</dd>
      <dt>층수</dt><dd>지상 ${d.floors_up}층 · 지하 ${d.floors_down}층</dd>
      <dt>지반고</dt><dd>${d.gl_m ?? '-'} m <span class="muted small">(수치지도 등고선 5m 격자 보간)</span></dd>
      <dt>주변 대비</dt><dd>${d.rel_elev_m ?? '-'} m</dd>
      <dt>사용승인</dt><dd>${d.approved || '-'}</dd>
    </dl>
    <b>개구부</b><ul class="reasons">${ops}</ul>
    ${contextBox(d)}
    <div class="muted small">${d.gl_note}</div>
    ${d.source ? `<div class="muted small">건물정보 출처: ${d.source}</div>` : ''}</div></details>
    ${d.is_banjiha && !cfg.static ? `<div class="box" id="subBox"><b>침수 위험 알림 받기</b>
      <div class="muted small">이 건물의 위험 등급이 올라가면 이메일로 알려드립니다. 확인 메일의 링크를 눌러야 시작됩니다.</div>
      <form id="subForm"><input id="subEmail" type="email" placeholder="이메일 주소" required><button>알림 등록</button></form>
      <div id="subMsg" class="small"></div>
      <div class="muted small">현재 이 건물 알림 구독 ${d.subscribers}명</div></div>` : ''}`;
  openPage(d);
  sheet(false);                                        // 휴대폰: 건물 상세가 위로 올라오면 요약 시트는 접는다
  if ($('btnGoSub')) $('btnGoSub').onclick = () => { $('subBox').scrollIntoView({behavior: 'smooth', block: 'center'}); $('subEmail').focus(); };  $('btnSv').onclick = () => openStreetView(d);
  if ($('btnScenOne')) $('btnScenOne').onclick = () => openScenario(bid);
  if (d.is_banjiha) barrierCompare(bid).then(c => {   // 차수판이 설치된 건물만 비교 상자를 붙인다 (공개 웹은 2022 재생의 지하 모델 건물만)
    if (c.off && selected && selected.id === bid && $('barrierCmp')) $('barrierCmp').innerHTML = barrierCmpBox(c);
  }).catch(e => console.warn(e));
  for (const b of document.querySelectorAll('#detail .op-del')) b.onclick = async () => {
    if (await deleteOpening(d.bid, Number(b.dataset.oid))) loadDetail(d.bid);
  };
  const f = $('subForm');
  if (f) f.onsubmit = async e => {
    e.preventDefault();
    const msg = $('subMsg');
    try {
      const r = await api('/api/subscribe', {method: 'POST', headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({bid: d.bid, email: $('subEmail').value})});
      msg.style.color = '#17602f'; msg.textContent = r.message;
    } catch (err) { msg.style.color = '#b42318'; msg.textContent = err.message; }
  };
}

// ---------- 건물 화면 (지도에서 건물을 고르면 지도 대신 그 건물의 3D와 정보만) ----------
// 3D: Revit '내보내기'로 올라온 모델이 있으면 그것, 없으면 건물 정보(외곽선·높이·층수)로 만든 외형.
// 화면이 열려 있는 동안 새 Revit 모델이 올라오면 뷰어가 알아서 바꿔 그린다. '지도로'·Esc = 지도로 돌아감.
let pageGid = null;

function openPage(d) {
  const key = d.gid || `bid${d.bid}`;
  if (pageGid === key && RevitViewer.isOpen()) { RevitViewer.refreshScenario(); return; }   // 주기적 새로고침·재생 시점 이동: 정보와 3D 물 흐름만 다시
  pageGid = key;
  $('bldInfo').scrollTop = 0;
  RevitViewer.open({
    gid: d.gid, title: d.address, onClose: closePage,
    fetchModel: async gid => {
      if (gid && (!cfg.static || (cfg.revit_gids || []).includes(gid))) { try { return await api(`/api/revit/model/${gid}`); } catch { /* 없음 → 외형 */ } }
      return massModel(d);
    },
    fetchStamp: cfg.static || !d.gid ? null : async () => (await api('/api/revit/models')).find(x => x.web_id === d.gid)?.received_at,
    fetchWebOpenings: cfg.static ? null : () => api(`/api/building/${d.bid}/openings`),   // 거리뷰에서 입력한 개구부 (저장하면 바로)
    fetchScenario: async () => {                                  // 시나리오 분석(모델 그대로) — 3D 물 차오름·세대 문 막힘에 씀
      const r = (await barrierCompare(d.bid)).on;
      return r.scenario_b && r.scenario_b.record ? r : null;
    },
  });
}

function closePage() {
  pageGid = null;
  selected = null;
  selectedGid = null;
  redraw();
  history.replaceState(null, '', `?mode=${mode}`);
}

// Revit 모델이 없는 건물: 외곽선을 건물 높이만큼 세우고, 지하층은 층당 2.7m로 가정해 아래로 (건물 기준 m, 다른 모델과 같은 좌표)
function massModel(d) {
  const p = buildings[d.bid].p;
  const ring = p.length > 3 && p[0][0] === p[p.length - 1][0] && p[0][1] === p[p.length - 1][1] ? p.slice(0, -1) : p;
  const lon0 = ring.reduce((a, q) => a + q[0], 0) / ring.length, lat0 = ring.reduce((a, q) => a + q[1], 0) / ring.length;
  const kx = 111320 * Math.cos(lat0 * Math.PI / 180), ky = 110950;
  const poly = ring.map(([x, y]) => [+((x - lon0) * kx).toFixed(3), +((y - lat0) * ky).toFixed(3)]);
  const h = d.height_m || Math.max(1, d.floors_up || 1) * 3, fd = d.floors_down || 0;
  const els = [{id: '지상', kind: 'mass', type: '건물 외형', source: '건물 정보', z: [0, h], poly,
    props: {'용도': d.use || '-', '구조': d.structure || '-', '지상 층수': d.floors_up ?? '-', '높이 (m)': h, '사용승인': d.approved || '-'}}];
  if (fd > 0) els.push({id: '지하', kind: 'massb', type: '지하층 (가정)', source: '건물 정보', z: [-2.7 * fd, 0], poly,
    props: {'지하 층수': fd, '깊이': '층당 2.7m로 가정'}});
  return {elements: els, outline: poly, counts: {}, received_at: null,
    mass: `Revit 모델 없음 — 건물 정보로 만든 외형 (높이 ${h.toFixed(1)}m · 지상 ${d.floors_up ?? '-'}층 · 지하 ${fd}층). ` +
      'Revit에서 [가져오기] → 모델링 → [내보내기]하면 실제 모델로 바뀝니다'};
}

// ---------- 2D 네이버 지도 ----------
// 반지하 1.1만 동을 한 번에 네이버 폴리곤으로 만들면 느리므로, 화면 안에 보이는 것만(줌 16 이상) 그린다.
const MIN_ZOOM_2D = 16, MAX_POLYS_2D = 1500;
let selectedGid = null;
let view = '3d', map2d = null, last3d = {pitch: 55, bearing: -20};
const polys2d = new Map();   // bid → naver.maps.Polygon (재사용)
const shown2d = new Set();

function bboxOf(b) {
  if (!b.bbox) {
    const xs = b.p.map(p => p[0]), ys = b.p.map(p => p[1]);
    b.bbox = [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)];
  }
  return b.bbox;
}

function style2d(b) {
  const sel = selected && selected.id === b.id;
  return {fillColor: hex(gradeColor(grades[b.id])), fillOpacity: 0.75,
          strokeColor: sel ? '#1f6feb' : vulnerable.has(b.id) ? hex(VULN) : '#333',
          strokeWeight: sel ? 4 : vulnerable.has(b.id) ? 2.5 : 0.6, strokeOpacity: sel || vulnerable.has(b.id) ? 1 : 0.5};
}

function render2d() {
  if (view !== '2d' || !map2d) return;
  const zoom = map2d.getZoom();
  const msg = $('map2dMsg');
  if (zoom < MIN_ZOOM_2D) {
    for (const id of shown2d) polys2d.get(id).setMap(null);
    shown2d.clear();
    msg.textContent = '확대하면(줌 16 이상) 반지하 건물이 위험 등급색으로 표시됩니다.';
    msg.classList.remove('hidden');
    return;
  }
  const bd = map2d.getBounds(), sw = bd.getMin(), ne = bd.getMax();
  const want = new Set();
  for (const b of banjiha) {
    const [x0, y0, x1, y1] = bboxOf(b);
    if (x1 < sw.x || x0 > ne.x || y1 < sw.y || y0 > ne.y) continue;
    want.add(b.id);
    if (want.size >= MAX_POLYS_2D) break;
  }
  for (const id of shown2d) if (!want.has(id)) { polys2d.get(id).setMap(null); shown2d.delete(id); }
  for (const id of want) {
    const b = buildings[id];
    let pg = polys2d.get(id);
    if (!pg) {
      pg = new naver.maps.Polygon({paths: [b.p.map(([x, y]) => new naver.maps.LatLng(y, x))], clickable: true, ...style2d(b)});
      naver.maps.Event.addListener(pg, 'click', () => select(id, false));
      polys2d.set(id, pg);
    } else {
      pg.setOptions(style2d(b));
    }
    if (!shown2d.has(id)) { pg.setMap(map2d); shown2d.add(id); }
  }
  msg.textContent = want.size >= MAX_POLYS_2D ? `건물이 많아 ${MAX_POLYS_2D}동까지만 표시합니다. 더 확대하세요.` : '';
  msg.classList.toggle('hidden', want.size < MAX_POLYS_2D);
}

const sewer2d = new Map();   // 수위계 → naver.maps.Circle
const sewerColor = s => s.util == null ? '#787878' : s.util >= 1 ? '#d6312b' : s.util >= 0.9 ? '#f07c1e' : s.util >= 0.7 ? '#f2c230' : '#2f7fd8';

function recolor2d() {
  if (view !== '2d' || !map2d) return;
  for (const id of shown2d) polys2d.get(id).setOptions(style2d(buildings[id]));
  const keep = new Set();
  for (const st of sewerStations) {
    keep.add(st.station);
    let c = sewer2d.get(st.station);
    if (!c) {
      c = new naver.maps.Circle({map: map2d, center: new naver.maps.LatLng(st.lat, st.lng), radius: 12, strokeWeight: 2,
                                 strokeColor: '#fff', fillOpacity: 0.95, clickable: true});
      sewer2d.set(st.station, c);
    }
    c.setOptions({fillColor: sewerColor(st)});
    c.__info = st;
  }
  for (const [id, c] of sewer2d) if (!keep.has(id)) { c.setMap(null); sewer2d.delete(id); }
}

function centerOf(b) {
  const [x0, y0, x1, y1] = bboxOf(b);
  return new naver.maps.LatLng((y0 + y1) / 2, (x0 + x1) / 2);
}

function pan2d(b) {
  if (!map2d) return;
  if (map2d.getZoom() < 18) map2d.setZoom(18, false);
  map2d.panTo(centerOf(b));
}

async function setView(v) {
  if (v === view) return;
  const btn2d = document.querySelector('#viewSwitch [data-view="2d"]');
  if (v === '2d') {
    try { await loadNaver(); } catch (e) {
      btn2d.title = e.message;
      alert(`네이버 지도를 열 수 없습니다: ${e.message}`);
      return;
    }
    const vp = deckgl.getViewports()[0];
    last3d = {pitch: vp.pitch, bearing: vp.bearing};   // 3D 화면을 숨기면 뷰포트를 읽을 수 없으므로 미리 저장
    $('map2dWrap').classList.remove('hidden');
    $('scene').classList.add('hidden');
    const center = new naver.maps.LatLng(vp.latitude, vp.longitude);
    const zoom = Math.max(MIN_ZOOM_2D, Math.round(vp.zoom + 1));
    if (!map2d) {
      // 오른쪽 상세 패널에 가리지 않게 확대 버튼을 왼쪽(왼쪽 패널 바로 옆)에 둔다
      map2d = new naver.maps.Map('map2d', {center, zoom, scaleControl: true,
                                            zoomControl: true, zoomControlOptions: {position: naver.maps.Position.LEFT_CENTER}});
      naver.maps.Event.addListener(map2d, 'idle', render2d);
    } else {
      map2d.setCenter(center);
      map2d.setZoom(zoom, false);
    }
    view = '2d';
    if (selected) pan2d(selected);
    render2d();
    recolor2d();
  } else {
    const c = map2d.getCenter();
    $('map2dWrap').classList.add('hidden');
    $('map2dMsg').classList.add('hidden');
    $('scene').classList.remove('hidden');
    view = '3d';
    deckgl.setProps({initialViewState: {longitude: c.x, latitude: c.y, zoom: map2d.getZoom() - 1,
                                        pitch: last3d.pitch, bearing: last3d.bearing, maxPitch: 80}});
    redraw();
  }
  for (const b of document.querySelectorAll('#viewSwitch button')) b.classList.toggle('on', b.dataset.view === view);
}

// ---------- 네이버 거리뷰 ----------
function loadNaver() {
  if (!cfg.naver_client_id) return Promise.reject(new Error('네이버 지도 키가 설정되지 않았습니다'));
  if (!naverLoaded) naverLoaded = new Promise((res, rej) => {
    const s = document.createElement('script');
    s.src = `https://oapi.map.naver.com/openapi/v3/maps.js?ncpKeyId=${cfg.naver_client_id}&submodules=panorama,geocoder`;
    // panorama 서브모듈은 본 스크립트 로드 후 따로 받아지므로 생성자가 생길 때까지 기다린다
    s.onload = () => {
      const t0 = Date.now();
      const wait = () => {
        if (window.naver?.maps?.Panorama && window.naver?.maps?.Service) return res();
        if (Date.now() - t0 > 8000) return rej(new Error('네이버 거리뷰 모듈을 불러오지 못했습니다 (키의 Dynamic Map 사용 설정과 등록 URL을 확인하세요)'));
        setTimeout(wait, 100);
      };
      wait();
    };
    s.onerror = () => rej(new Error('네이버 지도 스크립트 로드 실패'));
    document.head.appendChild(s);
  });
  return naverLoaded;
}

async function openStreetView(d) {
  $('svModal').classList.remove('hidden');
  $('svTitle').textContent = `거리뷰 · ${d.address}`;
  $('openingMsg').textContent = '';
  const b = buildings[d.bid];
  const lng = b.p.reduce((a, p) => a + p[0], 0) / b.p.length, lat = b.p.reduce((a, p) => a + p[1], 0) / b.p.length;
  try {
    await loadNaver();
    $('pano').innerHTML = '';
    const pano = new naver.maps.Panorama('pano', {position: new naver.maps.LatLng(lat, lng), pov: {pan: 0, tilt: -5, fov: 100}});
    // 파노라마는 건물에서 가장 가까운 도로 위 촬영점에 열리므로, 그 지점에서 건물 쪽으로 방향을 돌린다
    naver.maps.Event.once(pano, 'pano_changed', () => {
      const p = pano.getPosition();
      const dy = lat - p.y, dx = (lng - p.x) * Math.cos(p.y * Math.PI / 180);
      const pan = (Math.atan2(dx, dy) * 180 / Math.PI + 360) % 360;
      pano.setPov({pan, tilt: -5, fov: 100});
      const dist = Math.round(Math.hypot(dx, dy) * 111320);
      $('svTitle').textContent = `거리뷰 · ${d.address} · 촬영점에서 약 ${dist}m`;
      window.__pano = pano;
    });
  } catch (e) {
    $('pano').innerHTML = `<div style="padding:20px">${e.message}</div>`;
  }
  $('openingForm').classList.toggle('hidden', !!cfg.static);   // 공개 웹은 보기만 (저장은 운영 서버)
  if (cfg.static) $('svHint').textContent = '공개 웹에서는 거리뷰 보기만 가능합니다 (개구부 입력은 운영 서버). 이미지는 저장하거나 자동 분석하지 않습니다.';
  $('openingForm').onsubmit = async e => {
    e.preventDefault();
    const fd = new FormData(e.target);
    const num = k => (fd.get(k) === '' ? null : Number(fd.get(k)));
    try {
      await api(`/api/building/${d.bid}/openings`, {method: 'POST',
        headers: {'Content-Type': 'application/json', ...(adminToken ? {'X-Admin-Token': adminToken} : {})},
        body: JSON.stringify({kind: fd.get('kind'), sill_above_ground_m: num('sill'), width_m: num('width'),
          barrier_m: num('barrier'), note: fd.get('note') || null})});
      $('openingMsg').textContent = '저장했습니다.';
      loadDetail(d.bid);
    } catch (err) { $('openingMsg').textContent = err.message; }
  };
}

// 웹에서 입력한 개구부 삭제 (입력과 같은 관리자 권한). 지우면 판정을 바로 다시 계산하고, 열린 Revit 뷰어도 5초 안에 반영
async function deleteOpening(bid, oid) {
  if (!confirm('이 개구부 입력을 지울까요? 판정에서도 빠집니다.')) return false;
  try {
    await api(`/api/building/${bid}/openings/${oid}`, {method: 'DELETE', headers: adminToken ? {'X-Admin-Token': adminToken} : {}});
    return true;
  } catch (err) { alert('삭제하지 못했습니다: ' + err.message); return false; }
}

function seekTo(hhmm) {
  const i = cfg.replay_times.indexOf(hhmm);
  if (i >= 0) { player.step = i; refresh(); }
}

// ---------- 시점 막대 (2022-08-08 사례 재생 ~ 지금 실시간을 막대 하나로) ----------
// 막대 값 0 … N-1 = 재생 단계, N(맨 오른쪽) = 지금(실시간 강우). 막대를 옮기면 그 자료로 바뀐다.
const stepMin = () => cfg.replay_step_minutes || 10;
const nSteps = () => cfg.replay_times.length;
function replayLabel(i) {                                   // 단계 번호 → "8/8 21:35" (자정을 넘으면 8/9)
  const t0 = cfg.replay_start ? new Date(cfg.replay_start) : new Date(2022, 7, 8, 18, 0);
  const t = new Date(t0.getTime() + i * stepMin() * 60000);
  return `${t.getMonth() + 1}/${t.getDate()} ${String(t.getHours()).padStart(2, '0')}:${String(t.getMinutes()).padStart(2, '0')}`;
}
function timelineUi(st = stateCache) {
  const live = mode === 'live', sl = $('tlSlider');
  sl.max = String(nSteps());
  if (!sl.matches(':active')) sl.value = String(live ? nSteps() : player.step);
  $('tlStart').textContent = `2022 사례 ${replayLabel(0)}`;
  $('tlEnd').textContent = replayLabel(nSteps() - 1);
  $('tlCur').innerHTML = live ? '<b>지금</b> · 실시간 강우'
    : `<b>${replayLabel(player.step)}</b> · 2022-08-08 사례 (${stepMin()}분 간격)`;
  $('btnPlay').textContent = player.playing ? '❚❚' : '▶';
  $('btnPlay').setAttribute('aria-label', player.playing ? '재생 멈춤' : '2022-08-08 사례 재생');
  $('btnLive').classList.toggle('on', live);
  $('timeline').classList.toggle('is-live', live);
}
function seekStep(v) {                                      // 막대 위치 → 모드·단계
  if (v >= nSteps()) { setMode('live'); return; }
  player.step = v;
  if (mode !== 'replay') setMode('replay'); else { timelineUi(); refresh(); }
}

function applyModeUi() {
  const live = mode === 'live';
  const badge = $('modeBadge');
  badge.textContent = cfg.modes[mode].label;
  badge.classList.toggle('live', live);
  timelineUi();
  $('chartHint').textContent = live
    ? '최근 6시간 10분 강우량 (파랑: 신림P·관악구청 관측 평균, 주황: 기상청 예보)'
    : '막대를 클릭하면 그 시각으로 이동합니다.';
}

async function setMode(m) {
  if (m === mode) return;
  mode = m;
  riskVersion = -1;
  stateCache = null;
  player.playing = false;
  if (chart) { chart.destroy(); chart = null; }
  applyModeUi();
  history.replaceState(null, '', selected && selectedGid ? `?mode=${mode}&gid=${selectedGid}` : `?mode=${mode}`);
  await refresh();
}

// ---------- 검색·컨트롤 ----------

// ---------- 시나리오 분석 (엔진 2, 기존 등급과 별개 패널) ----------
const scen = {showTests: (() => { try { return localStorage.getItem('scenShowTests') !== '0'; } catch { return true; } })()};
const clockAt = (origin, m) => {
  const t = new Date(new Date(origin).getTime() + m * 60000);
  return `${String(t.getHours()).padStart(2, '0')}:${String(t.getMinutes()).padStart(2, '0')}`;
};
function tmin(v, origin) {
  if (v == null) return '<span class="muted">미도달</span>';
  const r = Math.round(v * 10) / 10;
  const when = r < 0 ? `${-r}분 전` : r === 0 ? '지금' : `${r}분 뒤`;
  return `${when} <span class="muted small">(${clockAt(origin, v)})</span>`;
}
const cm = v => (v == null ? '-' : `${Math.round(v * 100)}cm`);

function scenA(a, o) {
  if (!a) return '<span class="muted">-</span>';
  return `${a.flooded ? `<span class="scen-hit">침수</span> ${tmin(a.t_A_flood_min, o)}` : '침수 안 함 <span class="muted small">(계산 구간 안)</span>'}
    · 차수판 ${a.barrier_any ? '있음' : '없음'}`;
}
function scenB(b, o) {
  if (!b) return '<span class="muted">데이터 없음 (지하 모델 없음 또는 검토 전)</span>';
  if (b.errors && b.errors.length) return '<span class="scen-err">자료 오류로 계산 안 함</span>';
  return `유입 ${tmin(b.t_inflow_min, o)}<br>문 앞 도달 ${tmin(b.t_arrive_min, o)}<br>문 막힘 ${b.t_block_min == null ? tmin(null)
    : `<span class="scen-hit">${tmin(b.t_block_min, o)}</span> · ${b.first_blocked_door} (기준 ${cm(b.first_blocked_block_depth_m)})`}`;
}
const scenMsgs = b => (b ? [...(b.errors || []).map(e => `<li class="scen-err">오류: ${e}</li>`),
  ...(b.warnings || []).map(w => `<li class="scen-warn">경고: ${w}</li>`)].join('') : '');

// 차수판 비교: 차수판이 설치된 건물(Revit 모델 그대로 = as_is에 차수판이 하나라도 있음)은 '차수판 없음'도 계산해 나란히 보여 준다
const barrierList = r => Object.entries({...(r.barriers?.openings || {}), ...(r.barriers?.links || {})}).filter(([, h]) => h > 0);
const cmpCache = new Map();                            // 주기적 새로고침마다 다시 계산하지 않도록 1분 보관
async function barrierCompare(bid) {
  const url = q(`/api/scenario/${bid}`);
  const hit = cmpCache.get(url);
  if (hit && Date.now() - hit.at < 60000) return hit.v;
  const on = await api(url);
  const v = {on, off: barrierList(on).length ? await api(q(`/api/scenario/${bid}?barrier=none`)) : null};
  cmpCache.set(url, {at: Date.now(), v});
  return v;
}

function barrierCmpBox({on, off}) {
  const o = on.origin_time;
  const A = r => (r.scenario_a ? r.scenario_a.flooded ? `<span class="scen-hit">${tmin(r.scenario_a.t_A_flood_min, o)}</span>` : '넘지 않음' : '-');
  const B = (r, k, none) => (!r.scenario_b || !r.scenario_b.nodes ? '-' : r.scenario_b[k] == null ? none
    : `<span class="scen-hit">${tmin(r.scenario_b[k], o)}</span>`);
  const deep = r => { const n = r.scenario_b?.nodes; return n && n.length ? cm(Math.max(...n.map(x => x.max_depth_m || 0))) : '-'; };
  const unitDeep = r => { const d = r.scenario_b?.doors; return d && d.length ? cm(Math.max(...d.map(x => x.unit_max_depth_m || 0))) : '-'; };
  const tb = r => r.scenario_b?.t_block_min, ta = r => (r.scenario_a?.flooded ? r.scenario_a.t_A_flood_min : null);
  const msg = tb(off) != null && tb(on) == null ? `차수판 덕분에 세대 문이 막히지 않습니다 (없으면 ${clockAt(o, tb(off))} 막힘).`
    : tb(off) != null && tb(on) != null && Math.round(tb(on) - tb(off)) > 0 ? `차수판이 세대 문 막힘을 약 ${Math.round(tb(on) - tb(off))}분 늦춥니다.`
    : tb(off) != null && tb(on) != null ? '차수판이 있어도 세대 문 막힘 시각은 같습니다 (물이 들어오는 길에 차수판이 없음).'
    : ta(off) != null && ta(on) == null ? `차수판 덕분에 창·문으로 물이 넘지 않습니다 (없으면 ${clockAt(o, ta(off))} 유입).`
    : ta(off) == null && tb(off) == null ? '이 시각 기준으로는 차수판이 없어도 물이 들어오지 않습니다.'
    : '이 시각 기준으로는 차수판이 있어도 결과가 같습니다.';
  return `<div class="box bcmp"><b>차수판 있을 때 · 없을 때</b>
    <div class="small" style="margin:4px 0"><b>${msg}</b></div>
    <div class="muted small">설치된 차수판: ${barrierList(on).map(([id, h]) => `${id} ${cm(h)}`).join(' · ')}</div>
    <table><tr><th></th><th>차수판 있음</th><th>차수판 없음</th></tr>
      <tr><td>창·문으로 물이 넘음</td><td>${A(on)}</td><td>${A(off)}</td></tr>
      <tr><td>지하 유입</td><td>${B(on, 't_inflow_min', '없음')}</td><td>${B(off, 't_inflow_min', '없음')}</td></tr>
      <tr><td>세대 문 막힘</td><td>${B(on, 't_block_min', '막히지 않음')}</td><td>${B(off, 't_block_min', '막히지 않음')}</td></tr>
      <tr><td>실내 최대 수심</td><td>${deep(on)}</td><td>${deep(off)}</td></tr>
      ${on.scenario_b?.door_leak ? `<tr><td>세대 안 최대 수심</td><td>${unitDeep(on)}</td><td>${unitDeep(off)}</td></tr>` : ''}</table>
    <div class="muted small">판정 시각 ${o.replace('T', ' ')} 기준 · 시나리오 분석(엔진 2) 결과</div></div>`;
}

async function openScenario(bid = null) {
  $('scenPanel').classList.remove('hidden');
  sheet(false);
  $('scenBody').innerHTML = '<div class="muted small">계산 중… (건물마다 수 초)</div>';
  try {
    if (bid != null) { const c = await barrierCompare(bid); return renderScenBuilding(c.on, c.off); }
    renderScenSummary(await api(q('/api/scenario')));
  } catch (e) { $('scenBody').innerHTML = `<div class="scen-err small">${e.message}</div>`; }
}

function renderScenSummary(r) {
  const o = r.origin_time, a = r.scenario_a_all;
  const rows = r.buildings.filter(b => scen.showTests || !b.is_test);
  const real = r.buildings.filter(b => !b.is_test);
  $('scenBody').innerHTML = `
    <div class="small" style="margin:6px 0">판정 시각 <b>${o.replace('T', ' ')}</b></div>
    ${a ? `<div class="box"><b>시나리오 A — 반지하 전체 (테스트 건물 제외)</b>
      <div class="small">대상 ${a.buildings.toLocaleString()}동 중 개구부(차수판 윗변)를 넘는 물: <b>${a.flooded.toLocaleString()}동</b>
      (그중 지금 이후 ${a.flooded_future.toLocaleString()}동) · 차수판 입력 ${a.with_barrier.toLocaleString()}동</div>
      <div class="muted small">개구부 자료가 없는 건물은 기존 문턱 값(입력값 또는 평균 대체값)을 씁니다.</div></div>` : ''}
    <div class="row" style="margin-top:10px;gap:8px;align-items:center">
      <b style="flex:1">지하 모델이 있는 건물 ${real.length}동${r.tests ? ` + 테스트 ${r.tests}동` : ''}</b>
      <label class="small"><input type="checkbox" id="scenShowTests" ${scen.showTests ? 'checked' : ''}> 테스트 보이기</label>
    </div>
    ${rows.length ? rows.map(b => `<div class="scen-card" data-bid="${b.bid ?? ''}">
      <b>신림동 ${b.jibun || b.gid}</b>${b.is_test ? '<span class="tag-test">테스트</span>' : ''}
      ${b.error ? `<div class="scen-err small">${b.error}</div>` : `
      <div class="small"><b>A</b> ${scenA(b.scenario_a, o)}</div>
      <div class="small"><b>B</b> ${scenB(b.scenario_b, o)}</div>`}</div>`).join('')
    : '<div class="muted small" style="margin-top:6px">표시할 건물이 없습니다. Revit에서 지하 구조를 판정해 내보내면 여기에 나옵니다.</div>'}
    ${r.tests ? `<button id="scenDelTests" style="margin-top:10px">테스트 자료 일괄 삭제 (${r.tests}동)</button>` : ''}`;
  $('scenShowTests').onchange = e => {
    scen.showTests = e.target.checked;
    try { localStorage.setItem('scenShowTests', scen.showTests ? '1' : '0'); } catch {}
    renderScenSummary(r);
  };
  for (const c of document.querySelectorAll('.scen-card[data-bid]')) {
    if (c.dataset.bid === '') continue;
    c.onclick = () => { const bid = Number(c.dataset.bid); select(bid); openScenario(bid); };
  }
  const del = $('scenDelTests');
  if (del) del.onclick = async () => {
    if (!confirm(`테스트 건물 ${r.tests}동의 시나리오 자료를 지웁니다. 원본은 data/manual/backup/에 백업됩니다. 계속할까요?`)) return;
    try {
      const x = await api('/api/scenario/tests/delete', {method: 'POST', headers: adminToken ? {'X-Admin-Token': adminToken} : {}});
      alert(`삭제 ${x.deleted}동${x.backup ? ` · 백업 ${x.backup}` : ''}`);
      openScenario();
    } catch (e) { alert(e.message); }
  };
}

function interpAt(xs, ys, t) {
  if (t <= xs[0]) return ys[0];
  for (let k = 1; k < xs.length; k++) if (xs[k] >= t) return ys[k - 1] + (ys[k] - ys[k - 1]) * (t - xs[k - 1]) / (xs[k] - xs[k - 1]);
  return ys[ys.length - 1];
}

function renderScenBuilding(r, off = null) {
  const o = r.origin_time, a = r.scenario_a, b = r.scenario_b;
  const opRows = a ? a.openings.map(x => `<tr><td>${x.id}</td><td>${cm(x.sill_elev_m)}</td><td>${x.barrier_installed ? cm(x.barrier_height_m) : '없음'}</td>
    <td>${cm(x.barrier_top_elev_m)}</td><td>${tmin(x.t_A_flood_min, o)}</td></tr>`).join('') : '';
  const doorRows = b && b.doors ? b.doors.map(x => `<tr><td>${x.id} ${x.unit || ''}</td><td>${x.swing}</td><td>${cm(x.block_depth_m)}</td>
    <td>${tmin(x.t_arrive_min, o)}</td><td>${tmin(x.t_block_min, o)}</td>${b.door_leak ? `<td>${cm(x.unit_max_depth_m)}</td>` : ''}</tr>`).join('') : '';
  const nodeRows = b && b.nodes ? b.nodes.map(x => `<tr><td>${x.id}</td><td>${x.name || ''}</td><td>${cm(x.max_depth_m)}</td></tr>`).join('') : '';
  const m = scenMsgs(b);
  $('scenBody').innerHTML = `
    <button id="scenBack" class="small" style="margin:6px 0">← 목록</button>
    <div><b style="font-size:15px">신림동 ${r.jibun || ''}</b>${r.is_test ? '<span class="tag-test">테스트</span>' : ''}</div>
    <div class="muted small">판정 시각 ${o.replace('T', ' ')}${r.source ? ` · ${r.source}` : ''}</div>
    ${r.note ? `<div class="small muted" style="margin-top:4px">${r.note}</div>` : ''}
    ${off ? barrierCmpBox({on: r, off}) : ''}
    ${a ? `<div class="box"><b>시나리오 A — 개구부·차수판</b> <span class="muted small">${a.opening_source}</span>
      <div class="small">${scenA(a, o)}</div>
      <table><tr><th>개구부</th><th>하단</th><th>차수판</th><th>윗변</th><th>넘는 시각</th></tr>${opRows}</table></div>` : ''}
    <div class="box"><b>시나리오 B — 지하 유입·문 막힘</b>
      <div class="small">${scenB(b, o)}</div>
      ${doorRows ? `<table><tr><th>세대 현관문</th><th>열림</th><th>막힘 기준</th><th>문 앞 도달</th><th>막힘</th>${b.door_leak ? '<th>세대 안 최대</th>' : ''}</tr>${doorRows}</table>` : ''}
      ${nodeRows ? `<table><tr><th>노드</th><th>이름</th><th>최대 수심</th></tr>${nodeRows}</table>` : ''}
      ${b && b.mass ? `<div class="muted small">유입 누계 ${b.mass.inflow_m3}m³ · 저류 ${b.mass.stored_m3}m³${b.door_leak ? ` (그중 세대 안 ${b.mass.in_units_m3}m³)` : ''}</div>` : ''}
      ${m ? `<ul class="reasons small">${m}</ul>` : ''}
      ${b && b.record ? '<canvas id="scenChart" height="160"></canvas>' : ''}</div>
    <div class="muted small" style="margin-top:6px">유입식 Q = 1.59·B·H^1.65, 수심 h = V/As (日 국토교통성 2002 지하공간 침수대책 가이드라인).
      문 막힘 기준 바깥여닫이 26cm · 안여닫이 47cm · 미상 26cm (문 앞과 세대 안 수위차). 세대 현관문은 닫혀 있되 문틈으로 물이 스며들고(세대 25㎡ 가정), 공동현관문은 열림, 배수는 무시한다고 가정합니다.</div>`;
  $('scenBack').onclick = () => openScenario();
  if (b && b.record && window.Chart) {
    const T = b.record.t_min;
    const colors = ['#1d4ed8', '#7b2cbf', '#0f766e', '#b45309'];
    const ds = Object.entries(b.record.depth_m).map(([id, v], i) =>
      ({label: `${id} 수심`, data: v, borderColor: colors[i % colors.length], pointRadius: 0, borderWidth: 2}));
    const lim = [...new Set((b.doors || []).map(x => x.block_depth_m))].map(v =>
      ({label: `문 막힘 ${Math.round(v * 100)}cm`, data: T.map(() => v), borderColor: '#b42318', borderDash: [4, 3], pointRadius: 0, borderWidth: 1}));
    const ext = r.h_ext ? [{label: '바깥 수심', data: T.map(t => interpAt(r.h_ext.t_min, r.h_ext.depth_m, t)),
      borderColor: '#888', pointRadius: 0, borderWidth: 1}] : [];
    new Chart($('scenChart'), {type: 'line', data: {labels: T.map(t => (t % 60 === 0 ? `${t}` : '')), datasets: [...ext, ...ds, ...lim]},
      options: {animation: false, plugins: {legend: {labels: {boxWidth: 10, font: {size: 10}}}},
        scales: {x: {title: {display: true, text: '판정 시각 기준 분'}, ticks: {autoSkip: false, maxRotation: 0, font: {size: 9}}},
          y: {title: {display: true, text: '수심 (m)'}}}}});
  }
}

// ---------- 휴대폰 아래 시트 · 도움말 · 키보드 ----------
const isPhone = () => window.matchMedia('(max-width: 760px)').matches;
/** 휴대폰에서 왼쪽 요약 패널(아래 시트)을 펼치거나 접는다. 데스크톱에서는 아무 일도 안 함. */
function sheet(open) {
  if (!isPhone()) return;
  $('left').classList.toggle('collapsed', !open);
  $('sheetHandle').setAttribute('aria-expanded', String(open));
  $('sheetHandle').setAttribute('aria-label', open ? '패널 접기' : '패널 펼치기');
}

function bindUiExtras() {
  sheet(false);
  $('sheetHandle').onclick = () => sheet($('left').classList.contains('collapsed'));
  $('searchInput').addEventListener('focus', () => sheet(true));
  $('btnHelp').onclick = () => {
    const open = $('helpBox').classList.toggle('hidden') === false;
    $('btnHelp').setAttribute('aria-expanded', String(open));
  };
  document.addEventListener('keydown', e => {           // Esc: 가장 위에 열린 것부터 닫기
    if (e.key !== 'Escape') return;
    if (!$('svModal').classList.contains('hidden')) $('svModal').classList.add('hidden');
    else if (!$('scenPanel').classList.contains('hidden')) $('scenPanel').classList.add('hidden');
    else if (window.RevitViewer?.isOpen()) RevitViewer.close();
    else if (!$('helpBox').classList.contains('hidden')) $('btnHelp').click();
  });
  for (const id of ['topList', 'searchResults']) {        // 목록 항목을 키보드(Enter)로도 고를 수 있게
    $(id).addEventListener('keydown', e => { if (e.key === 'Enter' && e.target.click) e.target.click(); });
    new MutationObserver(() => {
      for (const el of $(id).querySelectorAll('li, div')) { el.tabIndex = 0; el.setAttribute('role', id === 'topList' ? 'button' : 'option'); }
    }).observe($(id), {childList: true});
  }
  window.matchMedia('(max-width: 760px)').addEventListener('change', e => { if (!e.matches) $('left').classList.remove('collapsed'); else sheet(false); });
}

function bindUi() {
  bindUiExtras();
  $('btnScenario').onclick = () => openScenario();
  $('closeScen').onclick = () => $('scenPanel').classList.add('hidden');
  for (const b of document.querySelectorAll('#viewSwitch button')) b.onclick = () => setView(b.dataset.view);
  $('btnPlay').onclick = async () => {                       // 지금(실시간)에서 누르면 2022 사례 처음부터 재생
    const wasLive = mode === 'live';
    if (wasLive || (!player.playing && player.step >= nSteps() - 1)) player.step = 0;
    if (wasLive) await setMode('replay');
    player.playing = !player.playing;
    player.lastTick = Date.now();
    timelineUi();
    loop();                                                 // 실시간의 긴 대기(15초)를 끊고 바로 재생 주기로
  };
  $('tlSlider').oninput = e => { player.playing = false; seekStep(Number(e.target.value)); };
  $('btnLive').onclick = () => setMode('live');
  $('speed').onchange = e => { player.speed = Number(e.target.value); };
  $('svClose').onclick = () => $('svModal').classList.add('hidden');
  $('topList').onclick = e => { const li = e.target.closest('li'); if (li) select(Number(li.dataset.bid)); };
  $('searchForm').onsubmit = async e => {
    e.preventDefault();
    const q = $('searchInput').value.trim();
    if (!q) return;
    const box = $('searchResults');
    try {
      const r = await api(`/api/search?q=${encodeURIComponent(q)}`);
      box.innerHTML = r.results.length
        ? r.results.map(x => `<div data-bid="${x.bid}">${x.address}</div>`).join('') + `<span class="muted small">${r.source}</span>`
        : `<span class="muted small">결과 없음 (${r.source}${r.error ? ': ' + r.error : ''})</span>`;
      if (r.results.length === 1) select(r.results[0].bid);
    } catch (err) { box.textContent = err.message; }
  };
  $('searchResults').onclick = e => { const d = e.target.closest('div[data-bid]'); if (d) select(Number(d.dataset.bid)); };
}

async function main() {
  cfg = await api('/api/config');
  const params = new URLSearchParams(location.search);
  mode = cfg.modes[params.get('mode')] ? params.get('mode') : cfg.default_mode;
  if (mode === 'replay' && params.get('step')) player.step = Math.max(0, Number(params.get('step')) || 0);   // 재생 시점 링크
  applyModeUi();
  $('notice').textContent = cfg.notice;
  if (cfg.streamlit_url) $('notice').insertAdjacentHTML('beforeend',
    ` · <a href="${cfg.streamlit_url}" target="_blank" rel="noopener">Streamlit 버전(판정 서버)</a>`);
  const data = await api('/api/buildings');
  meta = data.meta; buildings = data.buildings;
  for (const b of buildings) (b.b ? banjiha : others).push(b);
  $('banjihaCount').textContent = `${meta.banjiha.toLocaleString()}동 / 전체 ${meta.count.toLocaleString()}동`;
  grades = new Array(buildings.length).fill(-1);
  initDeck();
  bindUi();
  if (cfg.static) $('btnScenario').title = '공개 웹: 2022-08-08 사례에서 지하 모델이 있는 건물만';
  await refresh();
  loopTimer = setTimeout(loop, 1000);
  // 링크는 건물 고유 ID(gid)로 공유한다. 예전 ?bid= 링크도 열리지만 데이터 갱신 뒤에는 다른 건물일 수 있다.
  const gid = params.get('gid'), bid = params.get('bid');
  if (gid) {
    try { select((await api(`/api/lookup?gid=${encodeURIComponent(gid)}`)).bid); }
    catch (e) { alert(e.message); }
  } else if (bid) select(Number(bid));
}

main().catch(e => { document.body.insertAdjacentHTML('beforeend', `<pre style="position:absolute;top:40%;left:40%">${e.message}</pre>`); });
