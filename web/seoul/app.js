const $ = id => document.getElementById(id);
const KO = ['판정 불가', '낮음', '주의', '경고', '위험'];
const RGB = [[150, 150, 150], [107, 142, 161], [240, 190, 40], [235, 120, 30], [200, 40, 55]];
const css = i => `rgb(${RGB[i].join(',')})`;
let M = null, pos = null, lv = null, sum = null, mode = '20220808', step = 0, sel = null, tab = 'S', timer = null, chart = null;
let frameNo = 0, placeNo = 0, hi = null, view = { longitude: 126.99, latitude: 37.545, zoom: 10.7 };

async function get(u, o) {
  const r = await fetch(u, o);
  if (!r.ok) {
    let d = ''; try { d = (await r.json()).detail; } catch { /* 본문 없음 */ }
    throw new Error(typeof d === 'string' && d ? d : `요청 실패 (${r.status})`);
  }
  return r;
}
let msgT;
function msg(t, ms = 4000) { $('msg').textContent = t; $('msg').hidden = !t; clearTimeout(msgT); if (t && ms) msgT = setTimeout(() => { $('msg').hidden = true; }, ms); }

const dk = new deck.Deck({
  parent: $('map'), initialViewState: view, controller: true, pickingRadius: 5,
  getCursor: ({ isHovering, isDragging }) => isDragging ? 'grabbing' : isHovering ? 'pointer' : 'grab',
  onViewStateChange: ({ viewState }) => { const z = Math.floor(view.zoom); view = viewState; if (z !== Math.floor(viewState.zoom)) draw(); },
  onClick: i => pick(i),
  getTooltip: ({ layer, object }) => layer && layer.id === 'spots' && object ? { text: `${object.name}
참고 등급 ${KO[object.lv + 1]}` } : null,
});
function fly(lng, lat, zoom = 16) {
  view = { longitude: lng, latitude: lat, zoom };
  dk.setProps({ initialViewState: { ...view, transitionDuration: 700, transitionInterpolator: new deck.FlyToInterpolator() } });
}

function subset(minLv, maxLv) {
  const ix = []; for (let i = 0; i < lv.length; i++) if (lv[i] >= minLv && lv[i] <= maxLv) ix.push(i);
  const p = new Float32Array(ix.length * 2), c = new Uint8Array(ix.length * 4);
  ix.forEach((i, k) => {
    p[2 * k] = pos[2 * i]; p[2 * k + 1] = pos[2 * i + 1];
    const r = RGB[lv[i]]; c[4 * k] = r[0]; c[4 * k + 1] = r[1]; c[4 * k + 2] = r[2]; c[4 * k + 3] = lv[i] <= 1 ? 90 : 220;
  });
  return { ix, data: { length: ix.length, attributes: { getPosition: { value: p, size: 2 }, getFillColor: { value: c, size: 4 } } } };
}
let parts = [];
function rebuild() { parts = lv && pos ? [subset(0, 1), subset(2, 2), subset(3, 3), subset(4, 4)] : []; }
function draw() {
  const L = [new deck.TileLayer({
    id: 'base', data: 'https://tile.openstreetmap.org/{z}/{x}/{y}.png', maxZoom: 19, tileSize: 256,
    renderSubLayers: p => { const { west, south, east, north } = p.tile.bbox; return new deck.BitmapLayer(p, { data: null, image: p.data, bounds: [west, south, east, north], desaturate: 0.75, opacity: 0.75 }); },
  })];
  const r = view.zoom < 11.5 ? 0.8 : view.zoom < 13.5 ? 1.8 : 3;
  parts.forEach((s, k) => {
    L.push(new deck.ScatterplotLayer({
      id: 'b' + k, data: s.data, visible: $('showB').checked && !(k === 0 && $('hideLow').checked), pickable: true,
      getRadius: 5, radiusUnits: 'meters', radiusMinPixels: r * (k ? 1.15 : 1), radiusMaxPixels: 12, parameters: { depthCompare: 'always' },
      updateTriggers: { getPosition: frameNo, getFillColor: frameNo },
    }));
  });
  if (M && sum) {
    const d = M.spots.map(s => ({ ...s, lv: sum.spots[s.id].level, cm: sum.spots[s.id].depth_cm })).sort((a, b) => a.lv - b.lv);
    L.push(new deck.ScatterplotLayer({
      id: 'spots', data: d, visible: $('showS').checked, pickable: true, getPosition: s => [s.lng, s.lat], getFillColor: s => [...RGB[s.lv + 1], 235],
      getLineColor: [255, 255, 255], stroked: true, lineWidthMinPixels: 2, getRadius: 9, radiusUnits: 'pixels', parameters: { depthCompare: 'always' },
    }));
    L.push(new deck.TextLayer({
      id: 'names', data: d.filter(s => s.source !== 'record'), visible: $('showS').checked && view.zoom >= 11.5, characterSet: 'auto', fontFamily: 'Malgun Gothic, sans-serif',
      getPosition: s => [s.lng, s.lat], getText: s => s.name, getSize: 13, getColor: [41, 59, 70], getPixelOffset: [0, -19], fontWeight: 700,
      background: true, getBackgroundColor: [255, 255, 255, 215], backgroundPadding: [4, 1], parameters: { depthCompare: 'always' },
    }));
  }
  if (hi) L.push(new deck.ScatterplotLayer({ id: 'hi', data: [hi], getPosition: d => d, filled: false, stroked: true, getLineColor: [0, 110, 110], lineWidthMinPixels: 3, getRadius: 14, radiusUnits: 'pixels', parameters: { depthCompare: 'always' } }));
  dk.setProps({ layers: L });
}

function pick(i) {
  if (!i.layer) return;
  if (i.layer.id === 'spots') open_('spot', i.object.id);
  else if (/^b\d$/.test(i.layer.id) && i.index >= 0) open_('building', parts[+i.layer.id[1]].ix[i.index]);
}
const times = () => mode === 'live' ? M.live.times : M.events[mode].times;

async function load() {
  const no = ++frameNo, m = mode, s = step;
  if (!times().length) { msg(M.error || (m === 'live' ? (M.live.errors[0] || '실시간 자료를 준비하고 있습니다') : '과거 호우를 계산하고 있습니다 (처음 한 번만 3~4분)'), 0); return; }
  try {
    const [f, j] = await Promise.all([get(`api/frame/${m}/${s}`).then(r => r.arrayBuffer()), get(`api/summary/${m}/${s}`).then(r => r.json())]);
    if (no !== frameNo) return;
    lv = new Uint8Array(f); sum = j; msg('');
    rebuild(); draw(); side();
  } catch (e) { if (no === frameNo) msg(e.message); }
}
function side() {
  const t = new Date(sum.time), h = mode === 'live' ? (step ? ` (${step * 10}분 뒤 예상)` : ' (지금)') : '';
  $('time').textContent = `${t.getMonth() + 1}월 ${t.getDate()}일 ${sum.time.slice(11)}${h}`;
  $('note').textContent = mode === 'live'
    ? `강우계 ${M.live.gauges ?? 0}곳 · 예보 ${M.live.forecast ?? 0}개 구${M.live.errors.length ? ' · ' + M.live.errors.join(', ') : ''}` : M.events[mode].note;
  $('cnt').innerHTML = [4, 3, 2, 1].map(i => `<div style="border-color:${css(i)}">${KO[i]}<b>${sum.counts[i].toLocaleString()}</b></div>`).join('');
  list();
}
function list() {
  if (!sum) return;
  $('tS').className = tab === 'S' ? 'on' : ''; $('tG').className = tab === 'G' ? 'on' : '';
  const box = $('list'); box.replaceChildren();
  const add = (color, name, right, fn) => {
    const b = document.createElement('button'); b.type = 'button';
    const l = document.createElement('span'), d = document.createElement('span'), r = document.createElement('span');
    d.className = 'dot'; d.style.background = color; l.append(d, name); r.textContent = right; b.append(l, r); b.onclick = fn; box.append(b);
  };
  if (tab === 'S') {
    const src = { named: 0, official: 1, user: 1, record: 2 };
    [...M.spots].sort((a, b) => sum.spots[b.id].level - sum.spots[a.id].level || sum.spots[b.id].depth_cm - sum.spots[a.id].depth_cm || src[a.source] - src[b.source])
      .forEach(s => add(css(sum.spots[s.id].level + 1), s.name, KO[sum.spots[s.id].level + 1], () => { fly(s.lng, s.lat); open_('spot', s.id); }));
  } else {
    [...sum.gus].sort((a, b) => b.counts[4] - a.counts[4] || b.counts[3] - a.counts[3]).forEach(g => {
      const top = g.counts[4] ? 4 : g.counts[3] ? 3 : g.counts[2] ? 2 : 1;
      add(css(top), g.name + (g.gate ? ' · 침수예보 기준' : ''), `위험 ${g.counts[4].toLocaleString()} · 경고 ${g.counts[3].toLocaleString()}`, () => guFly(g.name));
    });
  }
}
function guFly(name) { const r = M.gu_centers[name]; if (r) fly(r[0], r[1], 13); }

async function open_(kind, id) { sel = { kind, id }; $('panel').hidden = false; $('panel').scrollTop = 0; await place(true); }
async function place(ask) {
  if (!sel) return;
  const no = ++placeNo, s = { ...sel, mode, step };
  $('ai').className = ''; $('as').textContent = '작성 중'; $('asum').textContent = ''; $('ars').replaceChildren(); $('aac').replaceChildren(); $('aca').textContent = '';
  let d;
  try { d = await (await get(`api/place/${s.kind}/${s.mode}/${s.step}/${s.id}`)).json(); } catch (e) { msg(e.message); return; }
  if (no !== placeNo) return;
  hi = [d.lng, d.lat]; draw();
  $('pk').textContent = s.kind === 'spot' ? '주요 침수 위험 지대' : '반지하 후보 건물';
  $('pt').textContent = d.title;
  $('al').textContent = s.mode === 'live' ? '지금 할 일' : '이런 상황일 때 할 일';
  $('pg').textContent = d.grade; $('pg').style.background = css(d.level + 1); $('pg').style.color = [1, 2].includes(d.level) ? '#293b46' : '#fff';
  $('pc').textContent = `신뢰도 ${d.confidence} · ${d.confidence_note}`;
  const box = $('vals'); box.replaceChildren();
  Object.entries(d.values).filter(([k]) => k !== 'grade' && k !== 'place').forEach(([k, v]) => { const e = document.createElement('div'), b = document.createElement('b'); b.textContent = v; e.append(d.labels[k], b); box.append(e); });
  const dl = $('info'); dl.replaceChildren();
  const inf = { ...d.info, '하수관 수위계': d.sewer.station ? `${d.sewer.station} (${d.sewer.dist_m}m)` : '1km 안에 없음' };
  Object.entries(inf).forEach(([k, v]) => { const a = document.createElement('dt'), b = document.createElement('dd'); a.textContent = k; b.textContent = v; dl.append(a, b); });
  plot(d.series);
  if (s.kind === 'building') get('api/address/' + s.id).then(r => r.json()).then(a => { if (no === placeNo && a.address) $('pt').textContent = a.address; }).catch(() => {});
  if (!ask) { $('as').textContent = '시각을 멈추면 설명을 새로 만듭니다'; return; }
  try {
    const a = await (await get('api/explain', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(s) })).json();
    if (no !== placeNo) return;
    $('ai').className = a.source === 'ai' ? '' : 'bad';
    $('as').textContent = a.source === 'ai' ? '숫자 검사 통과' : `기본 문장 · ${a.reason}`;
    $('asum').textContent = a.summary; $('aca').textContent = a.caution;
    const li = (el, xs) => xs.forEach(x => { const l = document.createElement('li'); l.textContent = x; el.append(l); });
    li($('ars'), a.reasons); li($('aac'), a.actions);
  } catch (e) { if (no === placeNo) { $('ai').className = 'bad'; $('as').textContent = e.message; } }
}
function plot(s) {
  if (chart) chart.destroy();
  if (!window.Chart) return;
  chart = new Chart($('chart'), {
    data: {
      labels: s.times, datasets: [
        { type: 'line', label: '수심 (cm)', data: s.depth_cm, borderColor: '#007c7c', backgroundColor: '#007c7c', pointRadius: s.times.map((_, i) => i === s.now ? 5 : 0), borderWidth: 2, yAxisID: 'y' },
        { type: 'bar', label: '1시간 강우 (mm)', data: s.rain60, backgroundColor: '#b9cad3', yAxisID: 'y2' }],
    },
    options: {
      animation: false, maintainAspectRatio: false, interaction: { mode: 'index', intersect: false }, plugins: { legend: { labels: { boxWidth: 12, font: { size: 12 } } } },
      scales: { x: { ticks: { maxTicksLimit: 7 }, grid: { display: false } }, y: { beginAtZero: true, suggestedMax: 10, title: { display: true, text: 'cm' } }, y2: { position: 'right', beginAtZero: true, suggestedMax: 10, grid: { display: false }, title: { display: true, text: 'mm' } } },
    },
  });
}

let settle;
function setStep(v, quick) { step = v; $('step').value = v; load(); if (sel) { clearTimeout(settle); if (!quick) settle = setTimeout(() => place(true), 500); else place(false); } }
function setMode(m) {
  stop(); mode = m; const t = times(); $('step').max = Math.max(0, t.length - 1);
  const peak = { 20220808: '2022-08-08T21:00', 20250813: '2025-08-13T12:00' }[m];
  step = peak ? Math.max(0, t.indexOf(peak)) : 0; $('step').value = step;
  if (!t.length) { lv = null; sum = null; rebuild(); draw(); $('time').textContent = '준비 중'; $('cnt').replaceChildren(); $('list').replaceChildren(); $('note').textContent = ''; }
  load(); if (sel && t.length) place(true);
}
function stop() { if (timer) { clearInterval(timer); timer = null; $('play').textContent = '재생'; if (sel) place(true); } }
$('play').onclick = () => {
  if (timer) return stop();
  if (!times().length) return;
  $('play').textContent = '멈춤';
  timer = setInterval(() => { if (step >= times().length - 1) return stop(); setStep(step + 1, true); }, 900);
};
$('step').oninput = e => { if (timer) stop(); setStep(+e.target.value); };
$('mode').onchange = e => setMode(e.target.value);
['showB', 'showS', 'hideLow'].forEach(i => { $(i).onchange = draw; });
$('tS').onclick = () => { tab = 'S'; list(); }; $('tG').onclick = () => { tab = 'G'; list(); };
$('close').onclick = () => { sel = null; hi = null; placeNo++; $('panel').hidden = true; draw(); };
$('sf').onsubmit = async e => {
  e.preventDefault(); const q = $('q').value.trim(); $('sr').replaceChildren();
  if (!q) return msg('주소나 장소를 입력하세요');
  try {
    const r = await (await get('api/search?q=' + encodeURIComponent(q))).json();
    if (!r.length) return msg('찾지 못했습니다. 구 이름이나 지번을 함께 입력해 보세요');
    const go = x => { fly(x.lng, x.lat, 17); $('sr').replaceChildren(); if (x.type === 'spot') open_('spot', x.id); else if (x.building != null) open_('building', x.building); else msg('이 주소 25m 안에는 반지하 후보가 없습니다'); };
    if (r.length === 1) return go(r[0]);
    r.forEach(x => { const b = document.createElement('button'); b.type = 'button'; b.textContent = x.name; b.onclick = () => go(x); $('sr').append(b); });
  } catch (x) { msg(x.message); }
};

async function refresh(first) {
  const m = await (await get('api/meta')).json(); const old = M; M = m;
  const changed = old && JSON.stringify(old.live.times) !== JSON.stringify(m.live.times), ready = old && m.events[mode] && !old.events[mode].ready && m.events[mode].ready;
  if (first) {
    $('n').textContent = m.n.toLocaleString(); $('ns').textContent = m.spots.length;
    Object.entries(m.events).forEach(([k, e]) => $('mode').add(new Option(e.name, k))); $('mode').add(new Option('실시간', 'live'));
  }
  if (ready || (mode === 'live' && changed)) { if (ready || !old.live.ready) setMode(mode); else { load(); if (sel) place(true); } }
}
(async () => {
  try {
    await refresh(true);
    pos = new Float32Array(await (await get('api/points')).arrayBuffer());
    const u = new URLSearchParams(location.search);
    if (u.get('mode') === 'live' || M.events[u.get('mode')]) { mode = u.get('mode'); $('mode').value = mode; }
    setMode(mode); draw();
    if (u.get('spot') && M.spots[+u.get('spot')]) { const s = M.spots[+u.get('spot')]; fly(s.lng, s.lat, +u.get('zoom') || 15); open_('spot', s.id); }
    setInterval(() => refresh(false).catch(() => {}), 30000);
  } catch (e) { msg(e.message, 0); }
})();
