"""실제 좌표(EPSG:5186, m, 표고는 해발 m) ↔ Revit 좌표(피트, Z-up, 건물 기준 원점) 변환.

Revit 문서 원점 = 건물 외곽 중심(평면) · 지면(표고 0). 실제 좌표를 그대로 쓰면 원점에서 수십만 m 떨어져
요소가 만들어져도 화면에 안 보이므로, 건물마다 이 기준으로 옮겨 놓는다. revit-addin/SillimFlood/Coords.cs와 같은 식.
  local_m = (x − x0, y − y0, z − gl)          (m)
  revit_ft = local_m / 0.3048                  (국제 피트, 정확히 0.3048 m)
"""
FT = 0.3048


def to_local(x, y, origin: dict, z=None):
    """실제 좌표 → 건물 기준 m. z(해발 m)를 주면 지면 기준 높이로."""
    lx, ly = x - origin["x"], y - origin["y"]
    return (lx, ly) if z is None else (lx, ly, z - origin["gl_m"])


def to_world(lx, ly, origin: dict, lz=None):
    x, y = lx + origin["x"], ly + origin["y"]
    return (x, y) if lz is None else (x, y, lz + origin["gl_m"])


def m_to_ft(v):
    return v / FT


def ft_to_m(v):
    return v * FT
