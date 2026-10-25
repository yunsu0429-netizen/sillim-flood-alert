// 공개 웹 static-adapter.js를 Node에서 그대로 돌려, 내보낸 site/data로 건물 상세 판정 근거를 만든다.
// tests/test_static_parity.py가 엔진(forecast.reasons) 결과(site/data/replay/parity.json)와 비교한다.
//   node tests/static_parity.js site
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const site = path.resolve(process.argv[2] || 'site');
const ctx = {
  console, URL, Math, Date, JSON, Promise, Number, String, Array, Object, Map, Set, Error,
  location: {href: 'http://local/'},
  fetch: async url => {
    const u = new URL(url, 'http://local/');
    const file = path.join(site, decodeURIComponent(u.pathname));
    const ok = fs.existsSync(file);
    return {ok, status: ok ? 200 : 404, json: async () => JSON.parse(fs.readFileSync(file, 'utf8'))};
  },
};
ctx.window = ctx;
vm.createContext(ctx);
vm.runInContext(fs.readFileSync(path.join(site, 'static-adapter.js'), 'utf8'), ctx);

(async () => {
  const cases = JSON.parse(fs.readFileSync(path.join(site, 'data', 'replay', 'parity.json'), 'utf8')).cases;
  const out = [];
  for (const c of cases) {
    const d = await ctx.STATIC_API(`/api/building/${c.bid}?mode=replay&step=${c.step}`);
    out.push({bid: c.bid, step: c.step, reasons: d.reasons, indoor: d.indoor ? d.indoor.depth_m : null});
  }
  process.stdout.write(JSON.stringify(out));
})().catch(e => { console.error(e); process.exit(1); });
