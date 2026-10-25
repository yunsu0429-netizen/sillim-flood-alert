"""공개 웹(정적, static-adapter.js)과 서버 엔진의 판정 근거 문구가 같은지 — 같은 판정 로직이 두 곳에서 조금씩 달라지는 것 방지.

site/data를 내보낸 뒤(python -m src.site.export static site/data)에만 의미가 있다. Node가 없거나 내보낸 자료가 없으면 건너뜀.
"""
import json
import shutil
import subprocess

import pytest

from src.config import ROOT

SITE = ROOT / "site"
PARITY = SITE / "data" / "replay" / "parity.json"


@pytest.mark.skipif(shutil.which("node") is None or not PARITY.exists(), reason="node 또는 내보낸 site/data 없음")
def test_static_site_reasons_match_engine():
    adapter_web = (ROOT / "web" / "static-adapter.js").read_text(encoding="utf-8")
    adapter_site = (SITE / "static-adapter.js").read_text(encoding="utf-8")
    assert adapter_web == adapter_site, "site/static-adapter.js가 web/과 다름 → python -m src.site.build_site"
    res = subprocess.run(["node", str(ROOT / "tests" / "static_parity.js"), str(SITE)], capture_output=True, timeout=120)
    assert res.returncode == 0, res.stderr.decode("utf-8", "replace")
    js = {(r["bid"], r["step"]): r for r in json.loads(res.stdout.decode("utf-8"))}
    cases = json.loads(PARITY.read_text(encoding="utf-8"))["cases"]
    assert cases
    diffs = [(c["bid"], c["step"], c["reasons"], js[(c["bid"], c["step"])]["reasons"]) for c in cases
             if c["reasons"] != js[(c["bid"], c["step"])]["reasons"]]
    assert not diffs, "\n\n".join(f"bid {b} step {k}\n엔진: {p}\n웹:   {w}" for b, k, p, w in diffs[:3])
