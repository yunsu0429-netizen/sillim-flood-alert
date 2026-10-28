// Revit 모델 뷰어: 건물 상세의 [Revit 모델 보기] → 판정 서버의 /api/revit/model/<gid> (Revit '내보내기'가 올린 최종 모델)를 3D로 보여 준다.
// 좌표: 모델은 건물 기준 m (x = 동, y = 북, z = 위, 지면 0) → three.js는 y가 위라서 (x, z, -y)로 바꿔 그린다.
// three.js는 처음 열 때만 불러온다 (지도 화면 로딩을 느리게 하지 않게).
// 갱신: 서버는 건물마다 최신 모델 1개만 둔다. 뷰어는 열려 있는 동안 5초마다 새로 내보낸 모델이 있는지 보고,
//      있으면 이전 모델을 지우고 새 모델로 바꿔 그린다 (겹치지 않게, 시점은 그대로).
(() => {
  const LIBS = ['https://cdn.jsdelivr.net/npm/three@0.128.0/build/three.min.js',
    'https://cdn.jsdelivr.net/npm/three@0.128.0/examples/js/controls/OrbitControls.js'];
  const POLL_MS = 5000;
  let libs = null;
  const loadLibs = () => libs || (libs = LIBS.reduce((p, src) => p.then(() => new Promise((ok, fail) => {
    const s = document.createElement('script');
    s.src = src; s.onload = ok;
    s.onerror = () => { libs = null; fail(new Error('3D 라이브러리를 불러오지 못했습니다 (인터넷 연결 확인)')); };
    document.head.appendChild(s);
  })), Promise.resolve()));

  const $ = id => document.getElementById(id);
  const esc = s => String(s).replace(/[&<>"]/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;'})[c]);

  // 요소 → 범례 항목 (색·투명도). 역할은 AI 판정·관리자 수정 결과(FL_ 매개변수)
  function styleOf(e) {
    const role = e.props['FL_객체역할'];
    switch (e.kind) {
      case 'wall': return e.source === '가져오기' ? {key: 'outer', label: '외곽 벽 (웹 외곽선)', color: 0xb9c0c9, opacity: 0.35}
        : {key: 'wall', label: '벽', color: 0xe4d9c6};
      case 'floor': return role === '저류노드' ? {key: 'node', label: '물이 고이는 바닥 (저류 노드)', color: 0x4f8fe0}
        : role === '제외' ? {key: 'excl', label: '턱·제외 바닥', color: 0xc3c8cf} : {key: 'floor', label: '바닥', color: 0xd8dde3};
      case 'ramp': case 'stair': return {key: 'stair', label: '계단 (경사 바닥)', color: 0xf0a03c};
      case 'door': return e.props['FL_문ID'] ? {key: 'target', label: '판정 대상 세대 문', color: 0xd6312b}
        : e.props['웹_유입구'] || e.source === '가져오기' ? {key: 'entry', label: '출입문 (웹 유입구)', color: 0x8a5a2b} : {key: 'door', label: '문', color: 0xa0703c};
      case 'window': return e.props['웹_유입구'] || e.source === '가져오기' ? {key: 'window', label: '창 (웹 유입구)', color: 0x5fb0ea, opacity: 0.75}
        : {key: 'window2', label: '창', color: 0xa9d6f2, opacity: 0.6};
      case 'mass': return {key: 'mass', label: '건물 (지상, 건물 정보로 만든 외형)', color: 0xaab4c0, opacity: 0.55};
      case 'massb': return {key: 'massb', label: '지하층 (깊이는 가정)', color: 0xb08d63, opacity: 0.5};
      case 'barrier': return {key: 'barrier', label: '차수판 (차수판 설계)', color: 0xf4a261};
      case 'webwin': case 'webdoor': return {key: 'webop', label: '웹에서 입력한 개구부 (위치 가정)', color: 0x2ec4b6, opacity: 0.6};
      case 'webbar': return {key: 'webbar', label: '웹 입력 차수판', color: 0xf4a261, opacity: 0.8};
      default: return {key: 'marker', label: '판정 표시 (유입구 등)', color: 0x8e44ad};
    }
  }

  // 웹 입력 개구부(위치 없음) → 외곽 벽(긴 변부터 차례로) 가운데에 놓은 표시 요소. 높이는 지면 0 기준 문턱부터
  function webElements(m, ops) {
    const ring = m.outline || [];
    if (ring.length < 3 || !ops?.openings?.length) return [];
    const edges = ring.map((a, i) => [a, ring[(i + 1) % ring.length]])
      .map(([a, b]) => ({a, b, len: Math.hypot(b[0] - a[0], b[1] - a[1])})).sort((p, q) => q.len - p.len);
    const box = (cx, cy, ux, uy, w, z0, z1, t) => {     // 벽 방향(ux,uy)으로 폭 w, 두께 t, 높이 z0~z1 상자 → 꼭짓점·삼각형
      const nx = -uy, ny = ux, v = [];
      for (const [s, n] of [[-1, -1], [1, -1], [1, 1], [-1, 1]]) for (const z of [z0, z1])
        v.push(cx + ux * s * w / 2 + nx * n * t / 2, cy + uy * s * w / 2 + ny * n * t / 2, z);
      const q = (a, b, c, d) => [a, b, c, a, c, d];      // 꼭짓점 번호: (모서리 k, 아래 0/위 1) = 2k + z
      return {v, f: [...q(0, 2, 4, 6), ...q(1, 3, 5, 7), ...q(0, 2, 3, 1), ...q(2, 4, 5, 3), ...q(4, 6, 7, 5), ...q(6, 0, 1, 7)]};
    };
    const out = [];
    ops.openings.forEach((o, k) => {
      const e = edges[k % edges.length], door = o.kind === 'door';
      const ux = (e.b[0] - e.a[0]) / e.len, uy = (e.b[1] - e.a[1]) / e.len;
      const cx = (e.a[0] + e.b[0]) / 2, cy = (e.a[1] + e.b[1]) / 2;
      const w = Math.min(o.width_m || (door ? 0.9 : 1.2), e.len), h = o.height_m || (door ? 2.0 : 1.0), s = o.sill_above_ground_m ?? 0;
      const props = {'종류': door ? '출입구' : '창문', '문턱 높이 (m, 지면 위)': s, '폭 (m)': o.width_m ?? '입력 없음',
        '차수판 높이 (m)': o.barrier_m || '없음', '출처': o.source || '', '메모': o.note || '', '입력 시각': (o.created_at || '').replace('T', ' ')};
      out.push({id: `web-${o.id}`, webId: o.id, kind: door ? 'webdoor' : 'webwin', type: '웹 입력 개구부', source: '웹 입력', z: [s, s + h], props, ...box(cx, cy, ux, uy, w, s, s + h, 0.4)});
      if (o.barrier_m > 0)
        out.push({id: `web-${o.id}-bar`, webId: o.id, kind: 'webbar', type: '웹 입력 차수판', source: '웹 입력', z: [s, s + o.barrier_m],
          props: {'차수판 높이 (m)': o.barrier_m, '윗변 (m, 지면 위)': +(s + o.barrier_m).toFixed(3)}, ...box(cx, cy, ux, uy, w, s, s + o.barrier_m, 0.5)});
    });
    return out;
  }
  const hhmm = s => String(s || '').replace('T', ' ').slice(0, 19);

  const ENGINE_Q = {spaces: 'Revit·공간망 입력', spaces_assumed: '공간망 입력(문턱 가정)', manual: '웹 입력', observed: '현장 실측',
    ai_estimate: 'AI 추정', imputed: '평균 대체값', none: '없음'};
  let st = null;     // 열린 뷰어 상태 (닫을 때 정리)
  let ticket = 0;    // 열기·닫기마다 증가 — 늦게 끝난 이전 열기가 장면을 하나 더 만들지 않게

  function dropModel() {                     // 장면에서 모델만 지우고 GPU 자원 해제 (조명·격자는 남김)
    if (!st) return;
    dropWater();
    for (const m of st.meshes) {
      st.scene.remove(m);
      m.traverse(o => { o.geometry?.dispose(); o.material?.dispose?.(); });
    }
    if (st.grid) { st.scene.remove(st.grid); st.grid.geometry.dispose(); st.grid.material.dispose(); st.grid = null; }
    st.meshes = [];
  }

  let onCloseCb = null;
  // 사용자가 닫음('지도로'·Esc): 화면을 닫고 지도로 돌아가게 알린다. 새 건물을 열 때의 정리는 reset()만
  function close() {
    reset();
    const cb = onCloseCb;
    onCloseCb = null;
    if (cb) cb();
  }

  function reset() {
    ticket++;
    $('rvModal').classList.add('hidden');
    if (!st) return;
    clearInterval(st.poll);
    clearInterval(st.play);
    cancelAnimationFrame(st.raf);
    st.ro.disconnect();
    dropModel();
    st.renderer.dispose();
    $('rvCanvas').innerHTML = '';
    st = null;
  }

  // ---------- 물 차오름: 시나리오 분석(엔진 2)의 바깥 수심·노드 수심 기록을 시각마다 3D에 ----------
  // 저류 노드 바닥 = 그 노드 수면까지, 계단 = 아래쪽 노드 수면이 잠근 만큼, 턱·제외 바닥 = 붙은 노드 수면 중 낮은 쪽(양쪽이 다 넘어야 잠김),
  // 바깥 = 건물 외곽선 밖 지면 위 바깥 수심. 물 모양 = 각 요소 윗면을 수면 높이에서 자른 부분 + 둘레 벽.
  const WATER = 0x3a88e4;
  const interp = (xs, ys, t) => {
    if (!xs?.length) return 0;
    if (t <= xs[0]) return ys[0];
    for (let k = 1; k < xs.length; k++) if (xs[k] >= t) return ys[k - 1] + (ys[k] - ys[k - 1]) * (t - xs[k - 1]) / (xs[k] - xs[k - 1]);
    return ys[ys.length - 1];
  };
  const clockAt = (origin, t) => {
    const d = new Date(new Date(origin).getTime() + t * 60000);
    return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
  };
  const cm = v => `${Math.round(v * 100)}cm`;

  function bboxXY(e) {
    let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
    for (let i = 0; i < e.v.length; i += 3) { x0 = Math.min(x0, e.v[i]); x1 = Math.max(x1, e.v[i]); y0 = Math.min(y0, e.v[i + 1]); y1 = Math.max(y1, e.v[i + 1]); }
    return [x0, y0, x1, y1];
  }

  // 턱·제외 바닥마다 맞닿은(0.3m 안) 저류 노드 id들 — 모델이 바뀔 때만 다시 셈
  function nearNodes(m) {
    const nodes = m.elements.filter(e => e.kind === 'floor' && e.props['FL_노드ID']).map(e => ({id: e.props['FL_노드ID'], b: bboxXY(e)}));
    const near = new Map();
    for (const e of m.elements) {
      if (e.kind !== 'floor' || e.props['FL_노드ID'] || !e.v) continue;
      const b = bboxXY(e);
      near.set(e, [...new Set(nodes.filter(n => n.b[0] - 0.3 < b[2] && b[0] < n.b[2] + 0.3 && n.b[1] - 0.3 < b[3] && b[1] < n.b[3] + 0.3).map(n => n.id))]);
    }
    return near;
  }

  // 시각 t(판정 시각 기준 분)의 수면 표고: 노드 id → 표고, 바깥 수심
  function levels(t) {
    const web = st.scen, b = web?.scenario_b, lv = {};
    const hOut = web?.h_ext ? Math.max(0, interp(web.h_ext.t_min, web.h_ext.depth_m, t)) : 0;
    const floor = Object.fromEntries((st.model.scenario_b?.nodes || b?.nodes || []).map(n => [n.id, n.floor_elev_m]));
    const depth = {}, unit = {};
    for (const [id, ys] of Object.entries(b?.record?.depth_m || {})) {
      depth[id] = Math.max(0, interp(b.record.t_min, ys, t));
      if (depth[id] > 0.005 && floor[id] != null) lv[id] = floor[id] + depth[id];
    }
    for (const [id, ys] of Object.entries(b?.record?.unit_depth_m || {})) unit[id] = Math.max(0, interp(b.record.t_min, ys, t));   // 세대 안 (문틈 누수)
    return {lv, hOut, depth, unit};
  }

  function levelOf(e, lv) {
    const p = e.props;
    if (e.kind === 'floor' && p['FL_노드ID']) return lv[p['FL_노드ID']];
    if (e.kind === 'ramp' || e.kind === 'stair') return lv[p['FL_하류노드ID']];
    if (e.kind === 'floor') {
      const ls = (st.near.get(e) || []).map(id => lv[id]);
      return ls.length && ls.every(x => x != null) ? Math.min(...ls) : undefined;
    }
  }

  // 요소 윗면(위를 보는 삼각형) 중 수면 L 아래 부분을 잘라 수면에 펼치고, 잘린 둘레를 아래 윗면까지 벽으로 → 물 덩어리 (모델 좌표)
  function waterTris(e, L) {
    const V = e.v, F = e.f, polys = [];
    for (let i = 0; i < F.length; i += 3) {
      const P = [F[i], F[i + 1], F[i + 2]].map(k => [V[3 * k], V[3 * k + 1], V[3 * k + 2]]);
      const u = [0, 1, 2].map(j => P[1][j] - P[0][j]), w = [0, 1, 2].map(j => P[2][j] - P[0][j]);
      const nz = u[0] * w[1] - u[1] * w[0], n = Math.hypot(u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], nz);
      if (!n || nz / n < 0.3) continue;
      const poly = [];
      for (let k = 0; k < 3; k++) {
        const a = P[k], c = P[(k + 1) % 3], ina = a[2] < L, inc = c[2] < L;
        if (ina) poly.push(a);
        if (ina !== inc) { const s = (L - a[2]) / (c[2] - a[2]); poly.push([a[0] + (c[0] - a[0]) * s, a[1] + (c[1] - a[1]) * s, L]); }
      }
      if (poly.length >= 3) polys.push(poly);
    }
    const out = [], key = p => `${p[0].toFixed(3)},${p[1].toFixed(3)}`, edges = new Map();
    for (const poly of polys) {
      for (let k = 1; k + 1 < poly.length; k++) out.push([poly[0][0], poly[0][1], L], [poly[k][0], poly[k][1], L], [poly[k + 1][0], poly[k + 1][1], L]);
      for (let k = 0; k < poly.length; k++) {
        const a = poly[k], c = poly[(k + 1) % poly.length], ka = key(a), kc = key(c), id = ka < kc ? ka + '|' + kc : kc + '|' + ka;
        edges.set(id, edges.has(id) ? null : [a, c]);           // 두 번 나오면 안쪽 변
      }
    }
    for (const ed of edges.values()) {
      if (!ed) continue;
      const [a, c] = ed;
      if (L - a[2] < 0.002 && L - c[2] < 0.002) continue;
      out.push([a[0], a[1], L], [c[0], c[1], L], [c[0], c[1], c[2]], [a[0], a[1], L], [c[0], c[1], c[2]], [a[0], a[1], a[2]]);
    }
    return out;
  }

  function dropWater() {
    for (const w of st?.water || []) { st.scene.remove(w); w.geometry.dispose(); w.material.dispose(); }
    if (st) st.water = [];
  }

  function addWater(pts, opacity = 0.5) {
    if (!pts.length) return;
    const T = window.THREE, p = new Float32Array(pts.length * 3);
    pts.forEach((q, i) => { p[3 * i] = q[0]; p[3 * i + 1] = q[2]; p[3 * i + 2] = -q[1]; });
    const g = new T.BufferGeometry();
    g.setAttribute('position', new T.BufferAttribute(p, 3));
    g.computeVertexNormals();
    const mesh = new T.Mesh(g, new T.MeshLambertMaterial({color: WATER, transparent: true, opacity, side: T.DoubleSide, depthWrite: false}));
    mesh.renderOrder = 2;
    st.scene.add(mesh);
    st.water.push(mesh);
  }

  // 바깥 물: 외곽선 둘레 바깥(격자 크기 사각형에서 외곽선을 뺀 판) 지면 0 ~ 바깥 수심
  function outsideWater(hOut) {
    const T = window.THREE, ring = st.model.outline || [];
    if (hOut < 0.005 || ring.length < 3 || !st.span) return;
    const r = st.span * 0.7, [cx, cy] = [st.mid.x, -st.mid.z];
    const sh = new T.Shape([[cx - r, cy - r], [cx + r, cy - r], [cx + r, cy + r], [cx - r, cy + r]].map(([x, y]) => new T.Vector2(x, y)));
    sh.holes.push(new T.Path(ring.map(([x, y]) => new T.Vector2(x, y))));
    const g = new T.ExtrudeGeometry(sh, {depth: hOut, bevelEnabled: false});
    g.rotateX(-Math.PI / 2);
    const mesh = new T.Mesh(g, new T.MeshLambertMaterial({color: WATER, transparent: true, opacity: 0.35, side: T.DoubleSide, depthWrite: false}));
    mesh.renderOrder = 2;
    st.scene.add(mesh);
    st.water.push(mesh);
  }

  // 시각 t의 물을 다시 그림 + 세대 문 막힘 표시 + 시계·패널 숫자
  function drawWater(t) {
    if (!st) return;
    st.t = t;
    dropWater();
    const web = st.scen, b = web?.scenario_b;
    if (!web || !b?.record) { $('rvClock').classList.add('hidden'); return; }
    const {lv, hOut, depth, unit} = levels(t);
    if (st.showWater) {
      for (const e of st.model.elements) {
        if (!e.v || !['floor', 'ramp', 'stair'].includes(e.kind)) continue;
        const L = levelOf(e, lv);
        if (L != null && L > e.z[0]) addWater(waterTris(e, L));
      }
      outsideWater(hOut);
    }
    const doors = Object.fromEntries((b.doors || []).map(d => [d.id, d]));
    for (const x of st.meshes) {                                  // 막힌 세대 문은 빨갛게 빛나게
      const d = doors[x.userData.e.props?.['FL_문ID']];
      x.material.emissive?.setHex(d && d.t_block_min != null && t >= d.t_block_min ? 0x880000 : 0x000000);
    }
    const o = web.origin_time, rel = Math.round(t);
    $('rvClock').classList.remove('hidden');
    $('rvClock').innerHTML = `<b>${clockAt(o, t)}</b> ${rel === 0 ? '판정 시각' : rel < 0 ? `${-rel}분 전` : `${rel}분 뒤 (예측)`} · 바깥 수심 ${cm(hOut)}`;
    const nodes = st.model.scenario_b?.nodes || b.nodes || [];
    $('rvWaterNow').innerHTML = `<dl class="rv-dl">
      <dt>바깥 (건물 앞)</dt><dd>${cm(hOut)}</dd>
      ${nodes.map(n => `<dt>${esc(n.id)} ${esc(n.name || '')}</dt><dd>${cm(depth[n.id] || 0)}</dd>`).join('')}
      ${(b.doors || []).map(d => `<dt>${esc(d.id)} ${esc(d.unit || '')}</dt><dd>${d.t_block_min != null && t >= d.t_block_min
        ? '<b class="scen-hit">막힘</b>' : d.t_arrive_min != null && t >= d.t_arrive_min ? '물 도달' : '안전'}` +
        `${b.door_leak && (unit[d.id] || 0) >= 0.005 ? ` · 세대 안 ${cm(unit[d.id])}` : ''}</dd>`).join('')}</dl>
      ${b.door_leak ? '<div class="muted small">세대 안 = 닫힌 현관문 틈으로 스며든 물 (문 막힘은 문 앞과 세대 안 수위차로 판정)</div>' : ''}`;
    $('rvT').value = String(t);
  }

  // 오른쪽 위 패널: 시간 막대 · 재생 · 물 보이기 (자료 = 지도 화면의 실시간 / 2022-08-08 재생 기준 시각)
  function waterPanel() {
    const web = st.scen, b = web?.scenario_b;
    if (!web || !b?.record) {
      $('rvWater').innerHTML = `<b>물 차오름</b><div class="muted small">${st.model.scenario_b
        ? '시나리오 분석 결과를 불러오지 못했습니다 — 판정 서버를 확인하세요.'
        : 'AI 판정 결과가 없어 물 흐름을 계산할 수 없습니다 — Revit에서 [AI 판정] 후 [내보내기]를 하면 보입니다.'}</div>`;
      $('rvClock').classList.add('hidden');
      return;
    }
    const T = b.record.t_min, t0 = Math.max(T[0], -180), t1 = T[T.length - 1];
    if (st.t == null || st.t < t0 || st.t > t1) st.t = 0;
    $('rvWater').innerHTML = `<b>물 차오름</b> <span class="muted small">판정 시각 ${esc(hhmm(web.origin_time).slice(0, 16))} 기준 ±</span>
      <div class="rv-tl"><button type="button" id="rvPlay" class="rv-play" aria-label="재생">▶</button>
        <input type="range" id="rvT" min="${t0}" max="${t1}" step="1" value="${st.t}" aria-label="시각 (판정 시각 기준 분)"></div>
      <div class="muted small rv-tl-lab"><span>${clockAt(web.origin_time, t0)}</span><span>판정 ${clockAt(web.origin_time, 0)}</span><span>${clockAt(web.origin_time, t1)} (예측)</span></div>
      <label class="rv-lg"><input type="checkbox" id="rvShowWater" ${st.showWater ? 'checked' : ''}><i style="background:#${WATER.toString(16)};opacity:.5"></i>물 보이기</label>
      <div id="rvWaterNow"></div>`;
    const stop = () => { clearInterval(st.play); st.play = 0; $('rvPlay').textContent = '▶'; $('rvPlay').setAttribute('aria-label', '재생'); };
    $('rvT').oninput = ev => { stop(); drawWater(Number(ev.target.value)); };
    $('rvShowWater').onchange = ev => { st.showWater = ev.target.checked; drawWater(st.t); };
    $('rvPlay').onclick = () => {
      if (st.play) return stop();
      if (st.t >= t1) st.t = t0;
      $('rvPlay').textContent = '❚❚'; $('rvPlay').setAttribute('aria-label', '멈춤');
      st.play = setInterval(() => { if (!st) return; if (st.t >= t1) return stop(); drawWater(Math.min(t1, st.t + 2)); }, 80);
    };
    drawWater(st.t);
  }

  function scenarioBox(m, web) {
    const sb = m.scenario_b;
    if (!sb) return '<div class="muted small">AI 판정 결과 없음 — Revit에서 [AI 판정] 후 다시 내보내면 보입니다.</div>';
    const t = x => x == null ? '미도달' : `${x.toFixed(1)}분`;
    const wd = Object.fromEntries((web?.scenario_b?.doors || []).map(d => [d.id, d]));
    return `<b>물 흐름 (AI 판정${m.reviewed ? ' · 관리자 검토 완료' : ''})</b>
      <ul class="reasons small">
        ${sb.nodes.map(n => `<li>${esc(n.id)} ${esc(n.name)} · 바닥 ${n.floor_elev_m} m · 유효면적 ${n.area_effective_m2} m²</li>`).join('')}
        ${sb.links.map(l => `<li>${esc(l.id)} ${esc(l.type)}: ${esc(l.from)} → ${esc(l.to)} · 폭 ${l.width_m} m · 턱 ${l.crest_elev_m} m</li>`).join('')}
      </ul>
      <b>세대 문</b>
      <ul class="reasons small">${sb.doors.map(d => `<li>${esc(d.id)} ${esc(d.unit)} (${esc(d.swing)})${wd[d.id] ? ` — 문 앞 도달 ${t(wd[d.id].t_arrive_min)}, <b>문 막힘 ${t(wd[d.id].t_block_min)}</b>` : ''}</li>`).join('')}</ul>
      ${web ? `<div class="muted small">웹 계산: 판정 시각 ${esc(web.origin_time || '')} 기준 (음수 = 이미 지남)</div>`
        : '<div class="muted small">웹 계산 결과 없음 — Revit에서 [내보내기]를 하면 보입니다 (웹 판정은 20초 안에 갱신).</div>'}`;
  }

  // 모델 → 장면 (이전 모델은 먼저 지움). first = 처음 열 때만 시점을 모델에 맞춘다
  function showModel(m, web, first, note = '') {
    const T = window.THREE;
    dropModel();
    const legend = new Map(), bb = new T.Box3();
    const webEls = webElements(m, st.webOps);
    st.model = m; st.scen = web;
    for (const e of [...m.elements, ...webEls]) {
      const s = styleOf(e);
      let g;
      if (e.poly) {                                   // 외곽선 다각형을 위로 뽑은 덩어리 (Revit 모델이 없는 건물)
        g = new T.ExtrudeGeometry(new T.Shape(e.poly.map(([x, y]) => new T.Vector2(x, y))), {depth: e.z[1] - e.z[0], bevelEnabled: false});
        g.rotateX(-Math.PI / 2);                       // (x, y, z) → (x, z, −y): 다른 요소와 같은 좌표
        g.translate(0, e.z[0], 0);
      } else {
        const p = new Float32Array(e.v.length);
        for (let i = 0; i < e.v.length; i += 3) { p[i] = e.v[i]; p[i + 1] = e.v[i + 2]; p[i + 2] = -e.v[i + 1]; }
        g = new T.BufferGeometry();
        g.setAttribute('position', new T.BufferAttribute(p, 3));
        g.setIndex(e.f);
        g.computeVertexNormals();
      }
      const mat = new T.MeshLambertMaterial({color: s.color, side: T.DoubleSide, transparent: !!s.opacity, opacity: s.opacity ?? 1,
        depthWrite: !s.opacity, polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1});
      const mesh = new T.Mesh(g, mat);
      mesh.userData = {e, s};
      mesh.add(new T.LineSegments(new T.EdgesGeometry(g, 25), new T.LineBasicMaterial({color: 0x2b3440, transparent: true, opacity: 0.45})));
      st.scene.add(mesh);
      st.meshes.push(mesh);
      bb.expandByObject(mesh);
      legend.set(s.key, s);
    }
    const size = bb.getSize(new T.Vector3()), mid = bb.getCenter(new T.Vector3());
    const span = Math.max(size.x, size.z, 4);
    st.grid = new T.GridHelper(Math.ceil(span * 1.4), Math.ceil(span * 1.4), 0x9aa3ad, 0xd0d5db);   // 1 m 격자 = 지면 0
    st.grid.position.set(mid.x, 0, mid.z);
    st.grid.material.transparent = true; st.grid.material.opacity = 0.5;
    st.scene.add(st.grid);
    st.home = () => {
      st.controls.target.copy(mid);
      st.camera.position.set(mid.x + span * 0.9, mid.y + span * 0.8, mid.z + span * 1.1);
      st.controls.update();
    };
    st.mid = mid; st.span = span;
    st.near = nearNodes(m);
    if (first) st.home();

    // 범례 = 켜고 끄기 (갱신해도 사용자가 끈 종류는 계속 끔)
    $('rvLegend').innerHTML = [...legend.values()].map(s =>
      `<label class="rv-lg"><input type="checkbox" data-k="${s.key}" ${st.hidden.has(s.key) ? '' : 'checked'}><i style="background:#${s.color.toString(16).padStart(6, '0')};opacity:${s.opacity ?? 1}"></i>${esc(s.label)}</label>`).join('');
    for (const x of st.meshes) x.visible = !st.hidden.has(x.userData.s.key);
    const c = m.counts || {};
    $('rvMeta').textContent = (m.mass ? m.mass
      : `Revit 모델 · 요소 ${m.elements.length}개 (벽 ${c.wall || 0} · 바닥 ${c.floor || 0} · 계단 ${(c.ramp || 0) + (c.stair || 0)} · 문 ${c.door || 0} · 창 ${c.window || 0})` +
        ` · 내보내기 ${hhmm(m.exported_at)}`) + (st.webOps?.openings?.length ? ` · 웹 입력 개구부 ${st.webOps.openings.length}개` : '') +
      (st.webOps?.engine ? ` · 웹 판정이 쓰는 문턱 ${st.webOps.engine.sill_m ?? '-'} m (${ENGINE_Q[st.webOps.engine.quality] || st.webOps.engine.quality})` : '') + note;
    $('rvScen').innerHTML = scenarioBox(m, web);
    waterPanel();
  }

  async function open({gid, title, fetchModel, fetchScenario, fetchStamp, fetchWebOpenings, onClose}) {
    reset();
    onCloseCb = onClose || null;
    const my = ++ticket;
    $('rvModal').classList.remove('hidden');
    $('rvTitle').textContent = title;
    $('rvMeta').textContent = '불러오는 중…';
    $('rvLegend').innerHTML = ''; $('rvScen').innerHTML = ''; $('rvWater').innerHTML = '<span class="muted small">물 흐름 계산을 불러오는 중…</span>';
    $('rvClock').classList.add('hidden');
    $('rvClose').focus();
    let m, web = null;
    try {
      [m] = await Promise.all([fetchModel(gid), loadLibs()]);
      web = await fetchScenario().catch(() => null);
      var ops = fetchWebOpenings ? await fetchWebOpenings().catch(() => null) : null;
    } catch (err) { if (my === ticket) $('rvMeta').textContent = err.message; return; }
    if (my !== ticket) return;                                     // 그사이 닫았거나 다른 건물을 열었음

    const T = window.THREE;
    const box = $('rvCanvas');
    box.innerHTML = '';
    const renderer = new T.WebGLRenderer({antialias: true, alpha: true});
    renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
    box.appendChild(renderer.domElement);
    const scene = new T.Scene();
    scene.add(new T.HemisphereLight(0xffffff, 0x8a8f99, 0.85));
    const sun = new T.DirectionalLight(0xffffff, 0.55);
    sun.position.set(8, 20, 12);
    scene.add(sun);
    const camera = new T.PerspectiveCamera(40, 1, 0.1, 500);
    const controls = new T.OrbitControls(camera, renderer.domElement);
    controls.enableDamping = true;
    const fit = () => {
      const w = box.clientWidth, h = box.clientHeight;
      if (!w || !h) return;
      renderer.setSize(w, h, false);
      camera.aspect = w / h;
      camera.updateProjectionMatrix();
    };
    const ro = new ResizeObserver(fit);
    ro.observe(box);
    st = {renderer, scene, camera, controls, ro, raf: 0, poll: 0, play: 0, meshes: [], water: [], grid: null, hidden: new Set(),
      stamp: m.received_at, webOps: ops, model: m, scen: web, t: null, showWater: true, home: () => {}};
    st.fetchScenario = fetchScenario;
    showModel(m, web, true);
    fit();

    $('rvLegend').onchange = ev => {
      const k = ev.target.dataset.k;
      if (ev.target.checked) st.hidden.delete(k); else st.hidden.add(k);
      for (const x of st.meshes) if (x.userData.s.key === k) x.visible = ev.target.checked;
    };
    $('rvHome').onclick = () => st?.home();

    // 새로 내보낸 모델이 있으면 바꿔 그림 (서버가 받은 시각으로 비교)
    // 웹에서 개구부를 입력·수정하면(거리뷰 저장) 그것도 바로 반영
    const tick = async () => {
      if (!st || my !== ticket || document.hidden) return;
      try {
        const [stamp, ops2] = await Promise.all([fetchStamp ? fetchStamp() : null, fetchWebOpenings ? fetchWebOpenings().catch(() => null) : null]);
        if (my !== ticket || !st) return;
        const newModel = stamp && stamp !== st.stamp, newOps = ops2 && JSON.stringify(ops2) !== JSON.stringify(st.webOps);
        if (!newModel && !newOps) return;
        const [m2, w2] = newModel ? await Promise.all([fetchModel(gid), fetchScenario().catch(() => null)]) : [st.model, newOps ? await fetchScenario().catch(() => st.scen) : st.scen];
        if (my !== ticket || !st) return;
        if (newModel) st.stamp = m2.received_at;
        if (ops2) st.webOps = ops2;
        const t = new Date().toLocaleTimeString('ko-KR');
        showModel(m2, w2, false, newModel ? ` · 새로 내보낸 모델로 갱신됨 (${t})` : ` · 웹 입력 개구부 갱신됨 (${t})`);
      } catch { /* 서버가 잠깐 안 되면 다음 주기에 다시 */ }
    };
    if (fetchStamp || fetchWebOpenings) { st.poll = setInterval(tick, POLL_MS); st.forcePoll = tick; }

    const loop = () => { if (!st || my !== ticket) return; controls.update(); renderer.render(scene, camera); st.raf = requestAnimationFrame(loop); };
    loop();
  }

  // 지도 화면의 기준 시각이 바뀜(실시간 갱신·재생 시점 이동) → 물 흐름 계산만 다시 받아 그 시각 기준으로 다시 그림
  async function refreshScenario() {
    if (!st?.fetchScenario) return;
    const my = ticket, web = await st.fetchScenario().catch(() => null);
    if (!st || my !== ticket || !web || web.origin_time === st.scen?.origin_time) return;
    st.scen = web;
    st.t = null;
    $('rvScen').innerHTML = scenarioBox(st.model, web);
    clearInterval(st.play); st.play = 0;
    waterPanel();
  }

  window.RevitViewer = {open, close, refreshScenario, isOpen: () => !$('rvModal').classList.contains('hidden')};
  document.addEventListener('DOMContentLoaded', () => { $('rvClose').onclick = close; });
})();
