using System.Text.Json;
using System.Text.Json.Serialization;

namespace SillimFlood;

/// <summary>테스트용 반지하 배치 계획 (Revit API 없이 계산 — 같은 유형·시드·범위·외곽이면 항상 같은 결과).
/// 단위 m, 높이는 기준면(지면 = Revit 'SF 지면' 0) 기준. 유형: A 외부 지하계단 / B 지표면 공동현관 + 내부 계단 /
/// C 지표보다 높은 공동현관(바깥 오르는 단) + 내부 계단. 근거: 개발_프롬프트 Phase 2.5, 기술근거_문서 12.5절.</summary>
public sealed class GenRanges
{
    [JsonPropertyName("corridor_floor_m")] public double[] CorridorFloor { get; set; } = { -2.5, -1.0 };
    [JsonPropertyName("corridor_width_m")] public double[] CorridorWidth { get; set; } = { 1.0, 1.8 };
    [JsonPropertyName("units")] public int[] Units { get; set; } = { 1, 4 };
    [JsonPropertyName("unit_door_width_m")] public double[] DoorWidth { get; set; } = { 0.8, 0.9 };
    [JsonPropertyName("stair_width_m")] public double[] StairWidth { get; set; } = { 0.9, 1.2 };
    /// <summary>계단을 복도(띠) 폭에 꽉 맞춤 — 기본 true. false면 stair_width_m 범위에서 뽑아 복도보다 좁을 수 있다 (계단 옆 빈틈이 생김).</summary>
    [JsonPropertyName("stair_full_width")] public bool StairFullWidth { get; set; } = true;
    [JsonPropertyName("stair_run_per_rise")] public double StairRunPerRise { get; set; } = 1.45;   // 단 높이 0.18 : 너비 0.26
    [JsonPropertyName("inlet_sill_m")] public double[] InletSill { get; set; } = { 0.0, 0.15 };    // A, B
    [JsonPropertyName("entrance_floor_m")] public double[] EntranceFloor { get; set; } = { 0.3, 1.2 }; // C
    [JsonPropertyName("stair_corridor_sill_m")] public double[] StairSill { get; set; } = { 0.05, 0.15 }; // 계단 아래 턱이 생길 때의 높이
    /// <summary>계단 아래(계단 → 복도) 턱이 생길 확률. 기본 0 = 계단과 복도가 턱 없이 매끄럽게 이어짐.
    /// 턱(턱 연결) 판정을 시험하려면 generator_ranges.json에서 0~1로 올린다.</summary>
    [JsonPropertyName("stair_sill_chance")] public double StairSillChance { get; set; } = 0.0;
    [JsonPropertyName("hall_length_m")] public double HallLength { get; set; } = 2.0;
    [JsonPropertyName("outer_wall_inset_m")] public double Inset { get; set; } = 0.2;
    [JsonPropertyName("wall_thickness_m")] public double WallT { get; set; } = 0.2;
    [JsonPropertyName("max_outside_m")] public double MaxOutside { get; set; } = 3.0;   // A형 외부 계단·C형 오르는 단이 외벽 밖으로 나가는 한계
    [JsonPropertyName("min_corridor_length_m")] public double MinCorridor { get; set; } = 2.0;
    [JsonPropertyName("clear_height_m")] public double ClearHeight { get; set; } = 2.4;

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "generator_ranges.json");

    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip };

    /// <summary>범위 설정 파일 (없으면 기본값으로 만든다 — 메모장으로 고칠 수 있음).</summary>
    public static GenRanges LoadOrCreate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (!File.Exists(FilePath)) File.WriteAllText(FilePath, JsonSerializer.Serialize(new GenRanges(), Opt));
        return JsonSerializer.Deserialize<GenRanges>(File.ReadAllText(FilePath), Opt) ?? new GenRanges();
    }
}

/// <summary>평면 사각형 (건물 주축 좌표 u·v, m).</summary>
public record struct Rect(double U0, double U1, double V0, double V1);

public sealed class GenPlan
{
    public string Type = "B";
    public string Seed = "";
    public double Angle;                         // 주축 방향 (라디안, 건물 기준 x축에서)
    public double U0, U1, V0, V1;                // 외곽 최소 외접 사각형 (주축 좌표)
    public double CorridorZ, CorridorW, HallZ, InletSill, StairSill, StairW, Inset;
    public bool Canopy;
    public Rect Corridor, Hall, Stair, Steps, SillStrip;
    public bool HasHall, HasSteps, HasSillStrip;
    public double StairTopZ, StairBottomZ;
    public double StairTopU, StairBottomU;       // 계단 위·아래 끝 (u)
    public double InteriorWallV;                 // 세대 쪽 벽 중심선 v
    public double BandLo, BandHi;                // 복도 띠 (안쪽 치수, v)
    public double? OuterWallV;                   // 복도가 외벽에서 떨어져 있을 때 바깥쪽 벽 중심선 v
    public double InteriorWallU0, InteriorWallU1;
    public double EntranceU;                     // 유입구 위치 (외벽 중심선 u)
    public List<(double U, double Width, string Swing, int Side)> Doors = new();   // Side +1 = 세대 쪽 벽(InteriorWallV), −1 = 복도 바깥 벽(OuterWallV)
    // D형(시연용 복합): 복도 중간 턱 띠 — 벽·문 없이 얇은 턱만 두어 복도를 앞·안쪽 두 공간으로 (물은 턱을 넘어 안쪽 복도로)
    public bool HasPartition;
    public double PartitionU, PartitionSill;
    public Rect Corridor2, PartStrip;
    public const double PartHalf = 0.1;          // 복도 중간 턱 띠 반폭 (폭 0.2m)
    public List<string> Notes = new();

    /// <summary>주축 좌표 → 건물 기준 좌표 (m).</summary>
    public (double X, double Y) ToXY(double u, double v) =>
        (u * Math.Cos(Angle) - v * Math.Sin(Angle), u * Math.Sin(Angle) + v * Math.Cos(Angle));
}

public static class BasementGenerator
{
    /// <summary>시드 문자열 → 결정적 정수 (FNV-1a). string.GetHashCode는 실행마다 달라서 쓰지 않는다.</summary>
    public static int SeedInt(string seed)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in seed) { h ^= c; h *= 16777619; }
            return (int)(h & 0x7FFFFFFF);
        }
    }

    static double U(Random r, double[] range, double step = 0.05)
    {
        var v = range[0] + r.NextDouble() * (range[1] - range[0]);
        return Math.Round(Math.Round(v / step) * step, 3);
    }

    /// <summary>외곽(건물 기준 m, 닫힌 고리)에 맞춘 배치 계획. 주축 두 방향(입구가 u 작은 끝 / 큰 끝)과 띠 위치(긴 외벽에서
    /// 안쪽으로 0~2m)를 차례로 시도해 처음 들어맞는 배치를 쓴다 (시도 순서가 고정이라 같은 시드면 같은 결과).
    /// 모두 안 맞으면 InvalidOperationException(이유).</summary>
    public static GenPlan Plan(IList<(double X, double Y)> outline, string type, string seed, GenRanges g)
    {
        var pts = outline.Distinct().ToList();
        if (pts.Count < 3) throw new InvalidOperationException("외곽 점이 3개 미만");
        if (type == "무작위") type = new[] { "A", "B", "C" }[new Random(SeedInt(seed)).Next(3)];
        var why = new List<string>();
        // 1순위: 실제 외벽 한 변에 붙인다 (복도 방향 = 그 변 방향, 그 외벽이 곧 복도 바깥 벽).
        // 최소 외접 사각형 축을 쓰면 외곽이 반듯하지 않은 건물에서 복도가 외벽과 비스듬해지고, 띠가 떨어지면 외벽 옆에 벽이 하나 더 생긴다.
        var edges = Enumerable.Range(0, pts.Count).Select(i => (A: pts[i], B: pts[(i + 1) % pts.Count]))
            .Select(e => (e.A, e.B, L: Math.Sqrt((e.B.X - e.A.X) * (e.B.X - e.A.X) + (e.B.Y - e.A.Y) * (e.B.Y - e.A.Y))))
            .Where(e => e.L >= 3.0).OrderByDescending(e => e.L).Take(6).ToList();
        var dvs = type == "D" ? new[] { 2.4, 2.0, 1.6 } : new[] { 0.0 };   // D형: 복도 양쪽에 세대가 오도록 외벽에서 안쪽으로
        foreach (var e in edges)
        foreach (var dvE in dvs)
        {
            double ang = Math.Atan2(e.B.Y - e.A.Y, e.B.X - e.A.X);
            var (mx, my) = ((e.A.X + e.B.X) / 2, (e.A.Y + e.B.Y) / 2);
            var (nx, ny) = (-(e.B.Y - e.A.Y) / e.L, (e.B.X - e.A.X) / e.L);   // 변의 왼쪽 = +v 쪽
            if (Geometry2D.Inside(pts, mx + nx * 0.3, my + ny * 0.3)) ang += Math.PI;   // 건물 안쪽이 −v 가 되게
            double vE = Geometry2D.ToUV(e.A, ang).V;
            try { return PlanAt(pts, ang, dvE, type, seed, g, vE); }
            catch (InvalidOperationException ex) { why.Add($"[외벽 변 {e.L:0.0}m{(dvE > 0 ? $", 안쪽 {dvE}m" : "")}] {ex.Message}"); }
        }
        // 2순위 (예전 방식): 최소 외접 사각형 축, 외벽에서 안쪽으로 0~2m (떨어지면 바깥쪽 벽을 따로 만든다)
        var (ang0, _, _, _, _) = Geometry2D.MinAreaRect(pts);
        foreach (var rot in new[] { 0.0, Math.PI })
            foreach (var dv in type == "D" ? new[] { 2.4, 2.0, 1.6 } : new[] { 0.0, 0.5, 1.0, 1.5, 2.0 })
            {
                try { return PlanAt(pts, ang0 + rot, dv, type, seed, g); }
                catch (InvalidOperationException ex) { why.Add($"[방향 {(rot == 0 ? "정" : "역")}, 안쪽 {dv}m] {ex.Message}"); }
            }
        throw new InvalidOperationException("이 건물 외곽에 들어가는 배치가 없음:\n" + string.Join("\n", why.Take(4)));
    }

    /// <summary>vRef = 띠를 붙일 외벽 선의 v (없으면 외곽에서 가장 큰 v).</summary>
    static GenPlan PlanAt(List<(double X, double Y)> pts, double ang, double dv, string type, string seed, GenRanges g, double? vRef = null)
    {
        var rng = new Random(SeedInt(seed));
        rng.Next(3);                                                          // 무작위 유형 결정과 같은 난수 소비 (재현성)
        var p = new GenPlan { Type = type, Seed = seed, Angle = ang };
        var inv = pts.Select(q => Geometry2D.ToUV(q, ang)).ToList();          // 외곽을 주축 좌표로
        double v0 = inv.Min(q => q.V), v1 = inv.Max(q => q.V);
        double t = g.Inset, wt = g.WallT;
        p.Inset = t;

        p.CorridorZ = U(rng, g.CorridorFloor);
        p.CorridorW = Math.Min(U(rng, g.CorridorWidth), (v1 - v0) - 2 * t - 0.3);
        if (p.CorridorW < 0.9) throw new InvalidOperationException($"건물 폭 {v1 - v0:0.0}m — 복도(최소 0.9m)가 들어가지 않음");
        var stairW = U(rng, g.StairWidth);                                    // 난수 순서를 지키려고 항상 뽑음
        p.StairW = g.StairFullWidth ? p.CorridorW : Math.Min(stairW, p.CorridorW);
        bool raised = type is "C" or "D";                                      // 지표보다 높은 공동현관 + 바깥 오르는 단
        p.InletSill = raised ? 0 : U(rng, g.InletSill, 0.01);
        p.HallZ = raised ? U(rng, g.EntranceFloor) : p.InletSill;
        if (type == "D") p.HallZ = Math.Min(p.HallZ, 0.6);                     // 계단이 너무 길어지지 않게
        double sillDraw = rng.NextDouble();
        p.StairSill = type == "D" || sillDraw < g.StairSillChance ? U(rng, g.StairSill, 0.01) : 0.0;   // D형은 계단 아래 턱 항상
        p.Canopy = type == "A" && rng.Next(2) == 0;
        int units = rng.Next(g.Units[0], g.Units[1] + 1);
        var widths = Enumerable.Range(0, 4).Select(_ => U(rng, g.DoorWidth, 0.01)).ToList();
        var swings = Enumerable.Range(0, 4).Select(_ => rng.Next(2) == 0 ? "바깥여닫이" : "안여닫이").ToList();
        widths.AddRange(Enumerable.Range(0, 2).Select(_ => U(rng, g.DoorWidth, 0.01)));    // D형 추가분은 뒤에 뽑아 A·B·C 시드 결과가 그대로
        swings.AddRange(Enumerable.Range(0, 2).Select(_ => rng.Next(2) == 0 ? "바깥여닫이" : "안여닫이"));
        if (type == "D" && swings.Take(5).Distinct().Count() == 1) swings[1] = swings[0] == "바깥여닫이" ? "안여닫이" : "바깥여닫이";   // 섞이게
        double partSill = U(rng, g.StairSill, 0.01);                          // D형 복도 중간 턱

        double top = type == "A" ? p.InletSill : p.HallZ;
        if (type == "A" && (top - p.CorridorZ) * g.StairRunPerRise > g.MaxOutside)      // 외부 계단이 외벽 밖 한계를 넘지 않게
        {
            var z = Math.Ceiling((top - g.MaxOutside / g.StairRunPerRise) / 0.05) * 0.05;
            p.Notes.Add($"A형 외부 계단 길이 제한으로 복도 바닥 {p.CorridorZ:0.00} → {z:0.00}m");
            p.CorridorZ = z;
        }
        p.StairTopZ = top;
        p.StairBottomZ = p.CorridorZ;
        double run = (top - p.CorridorZ) * g.StairRunPerRise;
        double bandHi = (vRef ?? v1) - t - dv, bandLo = bandHi - p.CorridorW; // 외벽(vRef, 없으면 v1) 쪽 띠 — 도로 자료가 없어 긴 외벽 쪽
        double outerV = dv > 0 ? bandHi + wt / 2 : bandHi + t;               // 바닥 바깥 끝 = 벽 중심선 (벽과 겹침)
        if (dv > 0) p.OuterWallV = outerV;
        p.BandLo = bandLo; p.BandHi = bandHi;
        // 입구 외벽(u 작은 쪽)과 끝 외벽(u 큰 쪽): 띠를 가로지르는 실제 외곽선 위치
        double uE = double.MinValue, uX = double.MaxValue;
        foreach (var v in new[] { bandLo, (bandLo + bandHi) / 2, bandHi })
        {
            var xs = Geometry2D.Crossings(inv, v);
            if (xs.Count < 2) throw new InvalidOperationException($"띠 v={v:0.0}가 외곽을 가로지르지 않음");
            uE = Math.Max(uE, xs.Min());
            uX = Math.Min(uX, xs.Max());
        }
        p.U0 = uE; p.U1 = uX; p.V0 = v0; p.V1 = v1;
        double u0 = uE, u1 = uX;
        p.InteriorWallV = bandLo - wt / 2;
        double inner0 = u0 + t, inner1 = u1 - t;
        p.EntranceU = u0;

        double cur;
        if (type == "A")
        {
            p.Stair = new Rect(u0 - run, u0, bandHi - p.StairW, bandHi);          // 외벽 밖, 건물 쪽으로 내려감
            p.StairTopU = u0 - run; p.StairBottomU = u0;
            cur = u0;
        }
        else
        {
            p.HasHall = true;
            p.Hall = new Rect(u0, inner0 + g.HallLength, bandLo - wt / 2, outerV);
            cur = inner0 + g.HallLength;
            p.Stair = new Rect(cur, cur + run, bandHi - p.StairW, bandHi);
            p.StairTopU = cur; p.StairBottomU = cur + run;
            cur += run;
            if (raised)
            {
                double stepRun = p.HallZ * g.StairRunPerRise;
                if (stepRun > g.MaxOutside) throw new InvalidOperationException($"현관 높이 {p.HallZ:0.00}m의 오르는 단이 외벽 밖 {g.MaxOutside}m를 넘음");
                p.HasSteps = true;
                p.Steps = new Rect(u0 - stepRun, u0, bandHi - p.StairW, bandHi);
            }
        }
        if (p.StairSill > 0)
        {
            p.HasSillStrip = true;
            p.SillStrip = new Rect(cur, cur + 0.15, bandLo - wt / 2, outerV);
            cur += 0.15;
        }
        p.Corridor = new Rect(cur, u1, bandLo - wt / 2, outerV);
        double len = inner1 - cur;
        if (len < g.MinCorridor)
            throw new InvalidOperationException($"복도 길이 {len:0.0}m < {g.MinCorridor}m — 건물 길이 {u1 - u0:0.0}m에 들어가지 않음");
        p.InteriorWallU0 = type == "A" ? u0 : inner0;
        p.InteriorWallU1 = inner1;
        if (type == "D")
            PlanComplex(p, cur, len, partSill, widths, swings, rng);
        else
        {
            units = Math.Max(1, Math.Min(units, (int)Math.Floor(len / 2.5)));
            if (units < g.Units[0]) p.Notes.Add($"복도가 짧아 세대 {units}개");
            for (int k = 0; k < units; k++)
                p.Doors.Add((cur + len * (k + 0.5) / units, widths[k], swings[k], +1));
        }

        // 검증: 건물 안 부분(현관 홀·계단·복도)의 띠 가장자리를 0.25m 간격으로 — 외벽에서 안쪽 t 이상 (A형 외부 계단·C형 오르는 단은 예외)
        double a0 = inner0, a1 = inner1;
        for (double u = a0; u <= a1 + 1e-9; u += 0.25)
            foreach (var v in new[] { bandLo, bandHi })
                if (!Geometry2D.InsideWithMargin(inv, Math.Min(u, a1), v, t - 0.01))
                    throw new InvalidOperationException($"지하 구조 가장자리 (u {u:0.0}, v {v:0.0})가 외벽 안쪽 {t}m 영역 밖");
        if (type == "D")                                                       // 세대 쪽 벽 너머에도 세대가 들어갈 자리 (1.2m 이상)
            for (double u = a0; u <= a1 + 1e-9; u += 0.5)
                if (!Geometry2D.InsideWithMargin(inv, Math.Min(u, a1), bandLo - wt - 1.2, 0))
                    throw new InvalidOperationException("세대 쪽 벽 너머 공간이 1.2m보다 좁음 (D형은 복도 양쪽에 세대)");
        if (dv > 0 && type != "D") p.Notes.Add($"외곽이 고르지 않아 복도를 긴 외벽에서 {dv}m 안쪽에 둠");
        return p;
    }

    /// <summary>D형(시연용 복합): 복도 가운데 턱 띠(벽·문 없음)로 앞·안쪽 복도를 나누고,
    /// 세대 문 3~5개를 양쪽 벽(세대 쪽 +1 / 복도 바깥 −1)에 번갈아, 앞·안쪽 복도에 모두 오게 놓는다.</summary>
    static void PlanComplex(GenPlan p, double cur, double len, double partSill, List<double> widths, List<string> swings, Random rng)
    {
        double h = GenPlan.PartHalf;
        if (len / 2 - h < 2.0) throw new InvalidOperationException($"복도 길이 {len:0.0}m — 복도 중간 턱으로 나눈 앞·안쪽 복도가 각각 2m보다 짧음");
        p.HasPartition = true;
        p.PartitionU = Math.Round(cur + len / 2, 3);
        p.PartitionSill = partSill;
        var whole = p.Corridor;
        p.Corridor = whole with { U1 = p.PartitionU - h };
        p.PartStrip = whole with { U0 = p.PartitionU - h, U1 = p.PartitionU + h };
        p.Corridor2 = whole with { U0 = p.PartitionU + h };
        // 문 자리: 앞·안쪽 구간마다 양쪽 벽에 1.8m 간격
        var slots = new List<(double U, int Side, bool Front)>();
        foreach (var (a, b, front) in new[] { (cur + 0.6, p.PartitionU - h - 0.6, true), (p.PartitionU + h + 0.6, p.InteriorWallU1 - 0.6, false) })
        {
            int n = Math.Max(1, (int)Math.Floor((b - a) / 1.8) + 1);
            for (int i = 0; i < n; i++)
                foreach (var side in new[] { +1, -1 })
                    slots.Add((n == 1 ? (a + b) / 2 : a + (b - a) * i / (n - 1), side, front));
        }
        int units = Math.Min(3 + rng.Next(3), slots.Count);                     // 3~5개
        var pick = new List<(double U, int Side, bool Front)>
        {
            slots.First(s => s.Front && s.Side == +1), slots.First(s => !s.Front && s.Side == -1),   // 앞·안쪽, 왼쪽·오른쪽 모두 나오게
        };
        foreach (var s in slots.OrderBy(_ => rng.Next()))
        {
            if (pick.Count >= units) break;
            if (!pick.Any(q => q.Side == s.Side && Math.Abs(q.U - s.U) < 1.2)) pick.Add(s);
        }
        int k = 0;
        foreach (var s in pick.OrderBy(q => q.U).ThenBy(q => -q.Side))
            p.Doors.Add((Math.Round(s.U, 3), widths[k], swings[k++], s.Side));
        p.Notes.Add($"D형: 복도 중간 턱 u {p.PartitionU:0.00}m ({partSill:0.00}m), 세대 문 {p.Doors.Count}개 (양쪽)");
    }

    /// <summary>정답 (AI 판정 입력에 넣지 않음). scenarios.json의 scenario_b와 같은 모양 (docs/scenario_contract.md).</summary>
    public static Dictionary<string, object?> Truth(GenPlan p, string webId)
    {
        var nodes = new List<object>();
        var links = new List<object>();
        string corridorId;
        double clear0 = p.Type == "A" ? p.U0 + p.Inset : p.Corridor.U0;         // A형은 입구 외벽 두께만큼 안쪽부터
        double corridorEnd = p.HasPartition ? p.PartStrip.U0 : p.InteriorWallU1;
        double corridorArea = Math.Round((corridorEnd - clear0) * p.CorridorW, 2);
        if (p.Type == "A")
        {
            corridorId = "N01";
            nodes.Add(new { id = "N01", name = "지하 공용복도", floor_elev_m = Math.Round(p.CorridorZ, 3), area_effective_m2 = corridorArea, area_rain_exposed_m2 = 0.0 });
            double plan = Math.Round((p.Stair.U1 - p.Stair.U0) * p.StairW, 2);
            links.Add(new { id = "L01", type = "계단", from = "GROUND", to = "N01", width_m = p.StairW, crest_elev_m = p.StairTopZ,
                            top_elev_m = p.StairTopZ, bottom_elev_m = p.StairBottomZ, plan_area_m2 = plan,
                            area_rain_exposed_m2 = p.Canopy ? 0.0 : plan, inlet_door = "없음" });
        }
        else
        {
            corridorId = "N02";
            double hallArea = Math.Round((p.Stair.U0 - (p.U0 + p.Inset)) * p.CorridorW, 2);
            nodes.Add(new { id = "N01", name = "현관 홀", floor_elev_m = Math.Round(p.HallZ, 3), area_effective_m2 = hallArea, area_rain_exposed_m2 = 0.0 });
            nodes.Add(new { id = "N02", name = p.HasPartition ? "지하 복도 (앞)" : "지하 공용복도", floor_elev_m = Math.Round(p.CorridorZ, 3), area_effective_m2 = corridorArea, area_rain_exposed_m2 = 0.0 });
            if (p.HasPartition)
                nodes.Add(new { id = "N03", name = "지하 복도 (안쪽)", floor_elev_m = Math.Round(p.CorridorZ, 3),
                                area_effective_m2 = Math.Round((p.InteriorWallU1 - p.PartStrip.U1) * p.CorridorW, 2), area_rain_exposed_m2 = 0.0 });
            links.Add(new { id = "L01", type = "유입구", from = "GROUND", to = "N01", width_m = p.CorridorW, crest_elev_m = Math.Round(p.HallZ, 3), inlet_door = "없음" });
            links.Add(new { id = "L02", type = "계단", from = "N01", to = "N02", width_m = p.StairW, crest_elev_m = Math.Round(p.HallZ, 3),
                            top_elev_m = Math.Round(p.StairTopZ, 3), bottom_elev_m = Math.Round(p.StairBottomZ, 3),
                            plan_area_m2 = Math.Round((p.Stair.U1 - p.Stair.U0) * p.StairW, 2), area_rain_exposed_m2 = 0.0 });
            if (p.HasPartition)                                              // 복도 중간 턱 띠: 복도 폭 전체로 넘침
                links.Add(new { id = "L03", type = "턱", from = "N02", to = "N03", width_m = Math.Round(p.CorridorW, 3),
                                crest_elev_m = Math.Round(p.CorridorZ + p.PartitionSill, 3) });
        }
        var doors = p.Doors.Select((d, k) =>
        {
            var (x, y) = p.ToXY(d.U, d.Side > 0 ? p.InteriorWallV : p.OuterWallV ?? p.InteriorWallV);   // 채점에서 위치로 짝짓기 (판정 입력에는 넣지 않음)
            var node = p.HasPartition && d.U > p.PartitionU ? "N03" : corridorId;
            return (object)new { id = $"D{k + 1:00}", unit = $"B{k + 1:00}호", node, swing = d.Swing, width_m = d.Width, side = d.Side > 0 ? "세대 쪽 벽" : "복도 바깥 벽",
                                 xy = new[] { Math.Round(x, 3), Math.Round(y, 3) } };
        }).ToList();
        return new Dictionary<string, object?>
        {
            ["schema"] = "sillim-flood-truth/1", ["web_id"] = webId, ["type"] = p.Type, ["seed"] = p.Seed,
            ["generated_at"] = DateTime.Now.ToString("s"),
            ["params"] = new
            {
                corridor_floor_m = p.CorridorZ, corridor_width_m = p.CorridorW, hall_floor_m = p.HasHall ? p.HallZ : (double?)null,
                inlet_sill_m = p.InletSill, stair_corridor_sill_m = p.StairSill, stair_width_m = p.StairW, canopy = p.Canopy,
                outside_steps = p.HasSteps, angle_deg = Math.Round(p.Angle * 180 / Math.PI, 2),
                partition_u = p.HasPartition ? p.PartitionU : (double?)null, partition_sill_m = p.HasPartition ? p.PartitionSill : (double?)null,
            },
            ["expect"] = new
            {
                outside_steps_is_inlet_crest = p.HasSteps,     // C형: 바깥 오르는 단은 계단 연결이 아니라 유입구 턱
                floors_overlap_walls = true,                   // 바닥을 벽 중심선까지 그림 → 유효면적에서 빼야 함
            },
            ["scenario_b"] = new { nodes, links, doors },
            ["notes"] = p.Notes,
        };
    }

    public static string TruthDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "truth");
}

/// <summary>평면 기하 (m).</summary>
public static class Geometry2D
{
    /// <summary>점이 다각형(닫히지 않은 꼭짓점 목록) 안인지 (반직선 교차 수).</summary>
    public static bool Inside(IList<(double X, double Y)> poly, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            if ((poly[i].Y > y) != (poly[j].Y > y) && x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X)
                inside = !inside;
        return inside;
    }

    public static (double U, double V) ToUV((double X, double Y) q, double ang) =>
        (q.X * Math.Cos(ang) + q.Y * Math.Sin(ang), -q.X * Math.Sin(ang) + q.Y * Math.Cos(ang));

    /// <summary>최소 면적 외접 사각형 (볼록 껍질 변 방향 중). u = 긴 변 방향. 반환 (각도, u0, u1, v0, v1).</summary>
    public static (double, double, double, double, double) MinAreaRect(IList<(double X, double Y)> pts)
    {
        var hull = Hull(pts);
        (double a, double u0, double u1, double v0, double v1) best = (0, 0, 0, 0, double.MaxValue);
        double bestArea = double.MaxValue;
        for (int i = 0; i < hull.Count; i++)
        {
            var (ax, ay) = hull[i];
            var (bx, by) = hull[(i + 1) % hull.Count];
            if (Math.Abs(bx - ax) + Math.Abs(by - ay) < 1e-9) continue;
            double ang = Math.Atan2(by - ay, bx - ax);
            var uv = hull.Select(q => ToUV(q, ang)).ToList();
            double u0 = uv.Min(q => q.U), u1 = uv.Max(q => q.U), v0 = uv.Min(q => q.V), v1 = uv.Max(q => q.V);
            if (v1 - v0 > u1 - u0)                                     // 긴 변을 u로
            {
                ang += Math.PI / 2;
                uv = hull.Select(q => ToUV(q, ang)).ToList();
                u0 = uv.Min(q => q.U); u1 = uv.Max(q => q.U); v0 = uv.Min(q => q.V); v1 = uv.Max(q => q.V);
            }
            double area = (u1 - u0) * (v1 - v0);
            if (area < bestArea - 1e-9) { bestArea = area; best = (ang, u0, u1, v0, v1); }
        }
        return best;
    }

    public static List<(double X, double Y)> Hull(IList<(double X, double Y)> pts)
    {
        var p = pts.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count < 3) return p;
        double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var lo = new List<(double, double)>();
        foreach (var q in p) { while (lo.Count >= 2 && Cross(lo[^2], lo[^1], q) <= 0) lo.RemoveAt(lo.Count - 1); lo.Add(q); }
        var hi = new List<(double, double)>();
        for (int i = p.Count - 1; i >= 0; i--) { var q = p[i]; while (hi.Count >= 2 && Cross(hi[^2], hi[^1], q) <= 0) hi.RemoveAt(hi.Count - 1); hi.Add(q); }
        lo.RemoveAt(lo.Count - 1); hi.RemoveAt(hi.Count - 1);
        lo.AddRange(hi);
        return lo;
    }

    /// <summary>수평선 v와 다각형 변이 만나는 u 목록.</summary>
    public static List<double> Crossings(IList<(double U, double V)> poly, double v)
    {
        var xs = new List<double>();
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var (ui, vi) = poly[i];
            var (uj, vj) = poly[j];
            if ((vi > v) != (vj > v)) xs.Add(ui + (v - vi) * (uj - ui) / (vj - vi));
        }
        return xs;
    }

    /// <summary>점이 다각형 안에 있고 모든 변에서 margin 이상 떨어져 있는가.</summary>
    public static bool InsideWithMargin(IList<(double U, double V)> poly, double u, double v, double margin)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var (ui, vi) = poly[i];
            var (uj, vj) = poly[j];
            if ((vi > v) != (vj > v) && u < (uj - ui) * (v - vi) / (vj - vi) + ui) inside = !inside;
            if (SegDist(u, v, ui, vi, uj, vj) < margin) return false;
        }
        return inside;
    }

    static double SegDist(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        double s = l2 == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(px - (ax + s * dx), 2) + Math.Pow(py - (ay + s * dy), 2));
    }
}
