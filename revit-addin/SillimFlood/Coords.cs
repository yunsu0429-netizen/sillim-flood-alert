using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>건물 기준 좌표(m) ↔ Revit 내부 단위(피트). src/revit/coords.py와 같은 식:
/// local_m = 실제(EPSG:5186) − 원점(건물 외곽 중심, 지면 0) / Revit = local_m ÷ 0.3048.
/// 실제 좌표를 그대로 쓰면 원점에서 수십만 m 떨어져 요소가 만들어져도 화면에 안 보이므로 건물 기준으로만 배치한다.</summary>
public static class Coords
{
    public static double M(double meters) => UnitUtils.ConvertToInternalUnits(meters, UnitTypeId.Meters);

    public static double ToM(double feet) => UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

    public static double M2(double sqm) => UnitUtils.ConvertToInternalUnits(sqm, UnitTypeId.SquareMeters);

    public static double ToM2(double sqft) => UnitUtils.ConvertFromInternalUnits(sqft, UnitTypeId.SquareMeters);

    public static XYZ Local(double xM, double yM, double zM = 0) => new(M(xM), M(yM), M(zM));

    /// <summary>왕복 검사: m → ft → m 이 원래 값과 같은지 (명령 시작 때 한 번, 다르면 중단).</summary>
    public static void SelfTest()
    {
        foreach (var v in new[] { 0.0, 0.3048, -1.2, 12.345, 123.456 })
        {
            var back = ToM(M(v));
            if (Math.Abs(back - v) > 1e-9) throw new InvalidOperationException($"단위 변환 왕복 실패: {v} → {back}");
        }
        if (Math.Abs(M(0.3048) - 1.0) > 1e-12) throw new InvalidOperationException("0.3048 m ≠ 1 ft");
    }
}
