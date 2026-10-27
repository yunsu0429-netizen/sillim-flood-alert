using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using WinForms = System.Windows.Forms;

namespace SillimFlood;

/// <summary>테스트용 반지하 자동 생성 (개발_프롬프트 Phase 2.5): 가져온 건물(외곽 벽, 웹_ID) 안에 지하 복도·벽·세대 현관문·
/// 경사 바닥 계단·턱을 네이티브 객체로 만든다. 테스트 전용 — 모든 객체에 FL_자동생성 표시와 Comments = SFAutoGen:웹_ID.
/// AI 판정 매개변수는 채우지 않고, 정답은 %APPDATA%\SillimFlood\truth\에 따로 둔다 (AI 판정 입력에서 제외).
/// 하나의 Transaction이라 Ctrl+Z 한 번으로 되돌린다.</summary>
[Transaction(TransactionMode.Manual)]
public class GenerateCommand : IExternalCommand
{
    /// <summary>문 열림 쪽을 평면 기호(호)로 확인하지 못할 때의 가정: 문짝이 FacingOrientation 쪽으로 열린다
    /// (Revit 2027 한국어 기본 '알루미늄 외여닫이문'에서 평면 호로 확인, 2026-10-25).</summary>
    const bool SwingTowardFacingAssumed = true;

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("반지하 자동 생성 시작");
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var doc = uidoc.Document;
            var webIds = TargetWebIds(uidoc);
            var ranges = GenRanges.LoadOrCreate();
            var (type, seed) = GenDialog.Ask(webIds);
            if (type == null) { Log.Info("자동 생성 취소"); return Result.Cancelled; }
            var lines = new List<string>();
            using var t = new Transaction(doc, "침수위험: 반지하 자동 생성(테스트)");
            t.SetFailureHandlingOptions(t.GetFailureHandlingOptions().SetFailuresPreprocessor(new AutoResolveJoins()));
            t.Start();
            SharedParams.EnsureScenario(doc);
            SharedParams.Ensure(doc);                                    // 공간유형 이름표 (바닥에도 바인딩)
            foreach (var webId in webIds)
            {
                var s = webIds.Count == 1 ? seed! : $"{seed}-{webId[^4..]}";
                lines.Add(GenerateOne(doc, webId, type, s, ranges));
            }
            t.Commit();
            TaskDialog.Show("침수위험 — 반지하 자동 생성(테스트)", string.Join("\n\n", lines) +
                $"\n\n변수 범위: {GenRanges.FilePath}\n로그: {Log.FilePath}");
            return Result.Succeeded;
        }
        catch (OperationCanceledException) { return Result.Cancelled; }
        catch (Exception ex)
        {
            Log.Error("반지하 자동 생성 실패", ex);
            Dialogs.ShowException("반지하 자동 생성 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    /// <summary>대상 건물: 선택한 외곽 벽의 웹_ID. 선택이 없고 건물이 하나면 그 건물.</summary>
    internal static List<string> TargetWebIds(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var sel = uidoc.Selection.GetElementIds().Select(doc.GetElement)
            .Where(e => e != null && SharedParams.Comments(e) == SharedParams.TagValue)
            .Select(e => SharedParams.Text(e, SharedParams.WebId)).OfType<string>().Distinct().ToList();
        if (sel.Count > 0) return sel;
        var all = BuildingWalls(doc, null).Select(w => SharedParams.Text(w, SharedParams.WebId)!).Distinct().ToList();
        if (all.Count == 1) return all;
        if (all.Count == 0) throw new InvalidOperationException("가져온 건물이 없음 — 먼저 '가져오기'로 건물을 불러오세요");
        throw new InvalidOperationException($"건물이 {all.Count}개 — 대상 건물의 외곽 벽을 선택한 뒤 다시 누르세요");
    }

    internal static List<Wall> BuildingWalls(Document doc, string? webId) =>
        new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
            .Where(w => SharedParams.Comments(w) == SharedParams.TagValue && SharedParams.Text(w, SharedParams.WebId) is string id &&
                        (webId == null || id == webId))
            .OrderBy(w => w.Id.Value).ToList();

    internal static string Tag(string webId) => $"{SharedParams.AutoTag}:{webId}";

    static string GenerateOne(Document doc, string webId, string type, string seed, GenRanges g)
    {
        var walls = BuildingWalls(doc, webId);
        var outline = walls.Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0))
            .Select(p => (Math.Round(Coords.ToM(p.X), 3), Math.Round(Coords.ToM(p.Y), 3))).ToList();
        string tag = Tag(webId);

        var old = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => SharedParams.Comments(e) == tag).Select(e => e.Id).ToList();
        if (old.Count > 0)
        {
            var r = TaskDialog.Show("침수위험 — 이미 자동 생성됨", $"건물 {webId}에 자동 생성 객체 {old.Count}개가 있습니다. 지우고 새로 만들까요?",
                TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No);
            if (r != TaskDialogResult.Yes) throw new OperationCanceledException();
            doc.Delete(old.Concat(DeleteGeneratedCommand.TrackedOpenings(doc, webId)).ToList());
        }
        var manual = ManualBasement(doc, walls);
        if (manual.Count > 0)
            throw new InvalidOperationException($"건물 {webId}에 자동 생성이 아닌 지하 객체 {manual.Count}개(바닥·벽·문, 예: {manual[0].Id})가 있어 만들지 않습니다. 관리자에게 확인하세요.");

        var p = BasementGenerator.Plan(outline, type, seed, g);
        var ground = Levels.Ensure(doc, "SF 지면", 0);
        var floorType = doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType);
        var wallType = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
        var made = new List<Element>();

        // 특성 창에서 무엇인지 알 수 있게: 계단(경사 바닥)은 유형 이름을 'SF 계단 (경사 바닥)'으로, 모든 요소에 '공간유형' 이름표
        // (AI 판정 입력에는 유형 이름·매개변수를 넣지 않으므로 판정에 답을 알려 주지 않는다 — FactExtractor)
        var stairType = StairFloorType(doc, floorType);
        made.Add(Label(FlatFloor(doc, p, p.Corridor, p.CorridorZ, floorType, ground), p.HasPartition ? "복도 바닥 (앞)" : "복도 바닥"));
        if (p.HasPartition)                                              // D형: 복도 중간 턱 띠 + 안쪽 복도
        {
            made.Add(Label(FlatFloor(doc, p, p.PartStrip, p.CorridorZ + p.PartitionSill, floorType, ground), "턱 (복도 중간)"));
            made.Add(Label(FlatFloor(doc, p, p.Corridor2, p.CorridorZ, floorType, ground), "복도 바닥 (안쪽)"));
        }
        if (p.HasHall) made.Add(Label(FlatFloor(doc, p, p.Hall, p.HallZ, floorType, ground), "입구홀 바닥"));
        if (p.HasSillStrip) made.Add(Label(FlatFloor(doc, p, p.SillStrip, p.CorridorZ + p.StairSill, floorType, ground), "턱 (계단 아래)"));
        // 계단 = 경사 바닥 (위 끝 u → 아래 끝 u)
        made.Add(Label(SlopedFloor(doc, p, p.Stair, p.StairBottomU, p.StairBottomZ, p.StairTopU, p.StairTopZ, stairType, ground),
            p.Type == "A" ? "계단 (경사 바닥) · 외부 지하계단" : "계단 (경사 바닥)"));
        if (p.HasSteps)                                                  // C형 바깥 오르는 단: 지면(0) → 현관 바닥
            made.Add(Label(SlopedFloor(doc, p, p.Steps, p.Steps.U0, 0, p.Steps.U1, p.HallZ, stairType, ground), "계단 (경사 바닥) · 바깥 오르는 단"));
        if (p.Canopy)                                                    // A형 계단 캐노피
            made.Add(Label(FlatFloor(doc, p, p.Stair, p.StairTopZ + g.ClearHeight, floorType, ground), "계단 캐노피"));

        double wallTop = Math.Max(p.HasHall ? p.HallZ : 0, 0) + g.ClearHeight;
        var (ax, ay) = p.ToXY(p.InteriorWallU0, p.InteriorWallV);
        var (bx, by) = p.ToXY(p.InteriorWallU1, p.InteriorWallV);
        var inner = Wall.Create(doc, Line.CreateBound(Coords.Local(ax, ay), Coords.Local(bx, by)), wallType, ground.Id,
            Coords.M(wallTop - p.CorridorZ), Coords.M(p.CorridorZ), false, false);
        NoAutoJoin(inner);
        made.Add(Label(inner, "세대 쪽 벽 (복도 경계)"));
        Wall? outer = null;
        if (p.OuterWallV is double ov)                                   // 복도가 외벽에서 떨어져 있으면 바깥쪽에도 벽
        {
            var (ox0, oy0) = p.ToXY(p.InteriorWallU0, ov);
            var (ox1, oy1) = p.ToXY(p.InteriorWallU1, ov);
            outer = Wall.Create(doc, Line.CreateBound(Coords.Local(ox0, oy0), Coords.Local(ox1, oy1)), wallType, ground.Id,
                Coords.M(wallTop - p.CorridorZ), Coords.M(p.CorridorZ), false, false);
            NoAutoJoin(outer);
            made.Add(Label(outer, p.HasPartition ? "복도 바깥 벽 (건너편 세대)" : "복도 바깥 벽"));
        }
        var notes = new List<string>(p.Notes);
        // 가져온 외곽 벽은 지표면(0)부터 시작 → 생성한 가장 낮은 바닥 아래면까지 아래끝을 늘린다 (윗끝은 그대로).
        // 입구 개구부(지면 아래 복도 높이)를 뚫기 전에 해야 그 높이에 벽이 있다
        doc.Regenerate();
        var lowest = made.OfType<Floor>().Select(f => f.get_BoundingBox(null)).Where(b => b != null).Select(b => b!.Min.Z).DefaultIfEmpty(double.NaN).Min();
        if (!double.IsNaN(lowest)) FitOutlineWalls(doc, walls, lowest);
        var opening = EntranceOpening(doc, walls, p, out var why);
        if (opening != null) made.Add(opening); else notes.Add("입구 외벽 개구부를 만들지 못함: " + why);

        doc.Regenerate();
        var sym = DoorSymbol(doc);
        var view = CheckView(doc, ground, p.CorridorZ);
        var swingLog = new List<string>();
        if (sym == null) notes.Add("프로젝트에 문 패밀리가 없어 세대 현관문 대신 벽 개구부만 만듦 (문 패밀리를 읽어 오면 다시 생성)");
        var (cx, cy) = (-Math.Sin(p.Angle), Math.Cos(p.Angle));          // +v = 복도 쪽
        for (int k = 0; k < p.Doors.Count; k++)
        {
            var d = p.Doors[k];
            var host = d.Side < 0 && outer != null ? outer : inner;      // −1 = 복도 건너편(바깥 벽) 세대
            double wv = host == inner ? p.InteriorWallV : p.OuterWallV!.Value;
            int toCorridor = host == inner ? +1 : -1;                    // 복도가 벽의 +v 쪽인지 −v 쪽인지
            var (dx, dy) = p.ToXY(d.U, wv);
            if (sym == null)
            {
                var (o0x, o0y) = p.ToXY(d.U - d.Width / 2, wv);
                var (o1x, o1y) = p.ToXY(d.U + d.Width / 2, wv);
                made.Add(doc.Create.NewOpening(host, Coords.Local(o0x, o0y, p.CorridorZ), Coords.Local(o1x, o1y, p.CorridorZ + 2.1)));
                continue;
            }
            var ts = SizedDoor(doc, sym, d.Width);
            if (!ts.IsActive) ts.Activate();
            var inst = doc.Create.NewFamilyInstance(Coords.Local(dx, dy), ts, host, ground, StructuralType.NonStructural);
            inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.Set(Coords.M(p.CorridorZ));
            doc.Regenerate();
            bool wantCorridor = d.Swing == "바깥여닫이";                   // 바깥여닫이 = 복도(물 차는 쪽)로 열림
            int side = SwingSide(inst, view, out bool measured);          // +1 = 문짝이 Facing 쪽으로 열림
            bool facingCorridor = (inst.FacingOrientation.X * cx + inst.FacingOrientation.Y * cy) * toCorridor > 0;
            bool opensCorridor = facingCorridor == (side > 0);
            if (opensCorridor != wantCorridor) { inst.flipFacing(); doc.Regenerate(); }
            swingLog.Add($"D{k + 1:00} {d.Swing}{(d.Side < 0 ? " · 건너편" : "")}{(measured ? "" : " (평면 기호로 확인 못 함 — 가정)")}");
            made.Add(Label(inst, "세대 현관문"));
        }
        foreach (var e in made) Stamp(e, tag, p);
        foreach (var w in walls)                                         // 건물 대표 객체에도 표시 (지우지는 않음)
        {
            SharedParams.SetBool(w, SharedParams.FlAuto, true);
            SharedParams.SetText(w, SharedParams.FlAutoType, p.Type);
            SharedParams.SetText(w, SharedParams.FlAutoSeed, p.Seed);
        }

        var truth = BasementGenerator.Truth(p, webId);
        truth["notes"] = notes;
        truth["door_swing_check"] = swingLog;
        // 외벽 개구부에는 Comments가 없어 꼬리표를 못 붙이므로 UniqueId를 정답 파일에 남겨 삭제 때 쓴다
        truth["generated_openings"] = opening != null ? new List<string> { opening.UniqueId } : new List<string>();
        if (opening is Opening op && op.IsRectBoundary && p.Type != "A")      // 정답의 유입구 폭 = 실제로 뚫린 개구부 폭
        {
            var r = op.BoundaryRect;
            var wM = Math.Round(Coords.ToM(new XYZ(r[0].X - r[1].X, r[0].Y - r[1].Y, 0).GetLength()), 3);
            var sbt = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(truth["scenario_b"]))!;
            foreach (var l in sbt["links"]!.AsArray())
                if ((string?)l!["from"] == "GROUND") l["width_m"] = wM;
            truth["scenario_b"] = sbt;
        }
        Directory.CreateDirectory(BasementGenerator.TruthDir);
        var truthPath = Path.Combine(BasementGenerator.TruthDir, $"{webId}.json");
        File.WriteAllText(truthPath, JsonSerializer.Serialize(truth, new JsonSerializerOptions
            { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) }));
        Log.Info($"자동 생성 {webId}: 유형 {p.Type} 시드 {p.Seed}, 객체 {made.Count}개, 복도 {p.CorridorZ}m × 폭 {p.CorridorW}m, 문 {p.Doors.Count}개, 정답 {truthPath}");
        return $"건물 {webId}: 유형 {p.Type} · 시드 {p.Seed}\n객체 {made.Count}개 (복도 바닥 {p.CorridorZ:0.00}m, 폭 {p.CorridorW:0.00}m, 세대 문 {p.Doors.Count}개" +
               $"{(p.HasHall ? $", 현관 홀 {p.HallZ:0.00}m" : "")}{(p.Canopy ? ", 캐노피" : "")}" +
               $"{(p.HasPartition ? $", 복도 중간 턱 {p.PartitionSill:0.00}m" : "")}{(p.HasSillStrip ? $", 계단 아래 턱 {p.StairSill:0.00}m" : "")})" +
               (notes.Count > 0 ? "\n참고: " + string.Join(" / ", notes) : "") + $"\n정답: {truthPath}";
    }

    /// <summary>생성한 벽이 가져온 외벽과 자동 결합되지 않게 (결합 유지 실패 오류 방지).</summary>
    internal static void NoAutoJoin(Wall w)
    {
        WallUtils.DisallowWallJoinAtEnd(w, 0);
        WallUtils.DisallowWallJoinAtEnd(w, 1);
    }

    /// <summary>생성 중 결합 오류('요소를 결합된 상태로 유지할 수 없습니다' 등)는 기본 해결(결합 해제)로 자동 처리, 경고는 지운다 (로그에 남김).</summary>
    internal sealed class AutoResolveJoins : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
        {
            bool resolved = false;
            foreach (var f in fa.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning) { Log.Info("생성 경고 지움: " + f.GetDescriptionText()); fa.DeleteWarning(f); continue; }
                if (f.HasResolutions())
                {
                    Log.Info($"생성 오류 자동 처리: {f.GetDescriptionText()} → {f.GetDefaultResolutionCaption()}");
                    fa.ResolveFailure(f);
                    resolved = true;
                }
            }
            return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }

    /// <summary>외곽 벽 아래끝을 bottomZ(내부 단위, 절대 높이)로 옮긴다. 윗끝 높이는 그대로 (높이를 그만큼 늘이거나 줄임).
    /// bottomZ = null → 벽의 기준 레벨(가져올 때 상태)로 되돌림.</summary>
    internal static void FitOutlineWalls(Document doc, IEnumerable<Wall> walls, double? bottomZ)
    {
        foreach (var w in walls)
        {
            var lv = doc.GetElement(w.LevelId) as Level;
            var off = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
            var h = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (lv == null || off == null || h == null || off.IsReadOnly || h.IsReadOnly) continue;
            double top = lv.Elevation + off.AsDouble() + h.AsDouble();
            double newOff = (bottomZ ?? lv.Elevation) - lv.Elevation;
            if (top - lv.Elevation - newOff < Coords.M(0.5)) continue;
            off.Set(newOff);
            h.Set(top - lv.Elevation - newOff);
        }
    }

    static T Label<T>(T e, string kind) where T : Element
    {
        SharedParams.SetText(e, SharedParams.Kind, kind);
        return e;
    }

    /// <summary>계단용 바닥 유형 'SF 계단 (경사 바닥)' (없으면 기본 바닥 유형을 복제). 특성 창 맨 위 유형 이름으로 계단임이 보인다.</summary>
    internal static ElementId StairFloorType(Document doc, ElementId baseType)
    {
        const string name = "SF 계단 (경사 바닥)";
        var hit = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(t => t.Name == name);
        if (hit != null) return hit.Id;
        return doc.GetElement(baseType) is FloorType ft ? ft.Duplicate(name).Id : baseType;
    }

    static void Stamp(Element e, string tag, GenPlan p)
    {
        SharedParams.Tag(e, tag);
        SharedParams.SetBool(e, SharedParams.FlAuto, true);
        SharedParams.SetText(e, SharedParams.FlAutoType, p.Type);
        SharedParams.SetText(e, SharedParams.FlAutoSeed, p.Seed);
    }

    /// <summary>자동 생성이 아닌 지하 객체 (기준면 아래 바닥·벽·문). 가져오기의 외곽 벽·공간 상자는 실내 모델 표현이라 제외.</summary>
    static List<Element> ManualBasement(Document doc, List<Wall> walls)
    {
        var bb = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bb.Count == 0) return new();
        double x0 = bb.Min(b => b!.Min.X), x1 = bb.Max(b => b!.Max.X), y0 = bb.Min(b => b!.Min.Y), y1 = bb.Max(b => b!.Max.Y);
        var pad = Coords.M(3.5);
        return new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => e.Category != null && (e.Category.BuiltInCategory is BuiltInCategory.OST_Floors or BuiltInCategory.OST_Walls or BuiltInCategory.OST_Doors))
            .Where(e => SharedParams.Comments(e) is not { } c || (c != SharedParams.TagValue && !c.StartsWith(SharedParams.AutoTag)))
            .Where(e => e.get_BoundingBox(null) is { } b && b.Min.Z < -Coords.M(0.05) &&
                        b.Max.X > x0 - pad && b.Min.X < x1 + pad && b.Max.Y > y0 - pad && b.Min.Y < y1 + pad)
            .ToList();
    }

    static CurveLoop Loop(GenPlan p, Rect r)
    {
        var c = new[] { (r.U0, r.V0), (r.U1, r.V0), (r.U1, r.V1), (r.U0, r.V1) }
            .Select(q => { var (x, y) = p.ToXY(q.Item1, q.Item2); return Coords.Local(x, y); }).ToList();
        var loop = new CurveLoop();
        for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(c[i], c[(i + 1) % 4]));
        return loop;
    }

    static Floor FlatFloor(Document doc, GenPlan p, Rect r, double zM, ElementId type, Level lv)
    {
        var f = Floor.Create(doc, new List<CurveLoop> { Loop(p, r) }, type, lv.Id);
        f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(Coords.M(zM));
        return f;
    }

    /// <summary>경사 바닥: 경사 화살표는 낮은 끝 → 높은 끝, 바닥 높이 = 낮은 끝 높이.</summary>
    static Floor SlopedFloor(Document doc, GenPlan p, Rect r, double uLow, double zLow, double uHigh, double zHigh, ElementId type, Level lv)
    {
        double vm = (r.V0 + r.V1) / 2;
        var (lx, ly) = p.ToXY(uLow, vm);
        var (hx, hy) = p.ToXY(uHigh, vm);
        var arrow = Line.CreateBound(Coords.Local(lx, ly), Coords.Local(hx, hy));
        double slope = (zHigh - zLow) / Math.Abs(uHigh - uLow);
        var f = Floor.Create(doc, new List<CurveLoop> { Loop(p, r) }, type, lv.Id, false, arrow, slope);
        f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(Coords.M(zLow));
        return f;
    }

    /// <summary>입구 외벽(가져온 벽)에 출입구 개구부. 유입구 바닥 높이부터 2.1m.</summary>
    static Element? EntranceOpening(Document doc, List<Wall> walls, GenPlan p, out string why)
    {
        double v0 = p.BandLo, v1 = p.BandHi;
        double z = p.Type == "A" ? p.CorridorZ : p.HallZ;
        // 복도 띠(v0~v1)가 입구 쪽에서 가로지르는 외벽: 주축 좌표로 바꿔 띠 범위와 겹치는 길이가 가장 긴 벽 (입구 u 근처)
        Wall? best = null;
        double bestLen = 0, bv0 = 0, bv1 = 0;
        foreach (var x in walls)
        {
            var c = ((LocationCurve)x.Location).Curve;
            var a = Geometry2D.ToUV((Coords.ToM(c.GetEndPoint(0).X), Coords.ToM(c.GetEndPoint(0).Y)), p.Angle);
            var b = Geometry2D.ToUV((Coords.ToM(c.GetEndPoint(1).X), Coords.ToM(c.GetEndPoint(1).Y)), p.Angle);
            if (Math.Abs(a.V - b.V) < 1e-6) continue;                    // u 방향 벽은 띠를 가로지르지 않음
            double lo = Math.Max(v0, Math.Min(a.V, b.V)), hi = Math.Min(v1, Math.Max(a.V, b.V));
            if (hi - lo <= 0.3) continue;
            double uMid = a.U + ((lo + hi) / 2 - a.V) * (b.U - a.U) / (b.V - a.V);
            if (Math.Abs(uMid - p.EntranceU) > 0.6) continue;
            if (hi - lo > bestLen) { best = x; bestLen = hi - lo; bv0 = lo; bv1 = hi; }
        }
        why = "";
        if (best == null) { why = "입구 위치에서 복도 띠를 가로지르는 외벽 없음"; return null; }
        try
        {
            var bc = ((LocationCurve)best.Location).Curve;
            (double, double) At(double v)                                // 그 벽 위에서 v인 점
            {
                var a = Geometry2D.ToUV((Coords.ToM(bc.GetEndPoint(0).X), Coords.ToM(bc.GetEndPoint(0).Y)), p.Angle);
                var b = Geometry2D.ToUV((Coords.ToM(bc.GetEndPoint(1).X), Coords.ToM(bc.GetEndPoint(1).Y)), p.Angle);
                return p.ToXY(a.U + (v - a.V) * (b.U - a.U) / (b.V - a.V), v);
            }
            var (ax, ay) = At(bv0 + 0.05);
            var (bx, by) = At(bv1 - 0.05);
            if (bestLen < v1 - v0 - 0.2) Log.Warn($"입구 외벽이 복도 폭보다 짧음: 개구부 {bestLen - 0.1:0.00}m (복도 {v1 - v0:0.00}m)");
            return doc.Create.NewOpening(best, Coords.Local(ax, ay, z), Coords.Local(bx, by, z + 2.1));
        }
        catch (Exception ex) { why = ex.Message; return null; }
    }

    /// <summary>문 열림 확인용 평면 뷰: 'SF 지면' 레벨, 절단면을 지하 문 높이(복도 바닥 + 0.9m)에 둬야 문의 열림 호가 나온다.</summary>
    internal static ViewPlan? CheckView(Document doc, Level ground, double corridorZ)
    {
        const string name = "SF 지면 (시나리오 확인)";
        var vp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.Name == name);
        if (vp == null)
        {
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan);
            if (vft == null) return null;
            vp = ViewPlan.Create(doc, vft.Id, ground.Id);
            vp.Name = name;
        }
        double low = Math.Min(corridorZ, -3.0) - 0.5;
        var vr = vp.GetViewRange();
        vr.SetOffset(PlanViewPlane.TopClipPlane, Coords.M(0));
        vr.SetOffset(PlanViewPlane.CutPlane, Coords.M(corridorZ + 0.9));
        vr.SetOffset(PlanViewPlane.BottomClipPlane, Coords.M(low));
        vr.SetOffset(PlanViewPlane.ViewDepthPlane, Coords.M(low));
        vp.SetViewRange(vr);
        vp.DetailLevel = ViewDetailLevel.Medium;
        doc.Regenerate();
        return vp;
    }

    internal static FamilySymbol? DoorSymbol(Document doc)
    {
        var syms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
        var pick = syms.FirstOrDefault(s => s.Name.StartsWith("SF 테스트")) ?? syms.FirstOrDefault();
        if (pick != null) return pick;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk",
            $"RVT {doc.Application.VersionNumber}", "Libraries");
        if (!Directory.Exists(root)) return null;
        var files = Directory.EnumerateFiles(root, "*.rfa", SearchOption.AllDirectories)
            .Where(f => f.Contains("Door", StringComparison.OrdinalIgnoreCase) || f.Contains("문"))
            .OrderBy(f => f.Contains("Single", StringComparison.OrdinalIgnoreCase) || f.Contains("외여닫이") ? 0 : 1).ToList();
        foreach (var f in files.Take(5))
        {
            if (doc.LoadFamily(f, out Family fam) && fam != null)
            {
                Log.Info("문 패밀리 읽음: " + f);
                return fam.GetFamilySymbolIds().Select(doc.GetElement).OfType<FamilySymbol>().FirstOrDefault();
            }
        }
        return null;
    }

    /// <summary>폭이 정해진 문 유형 (없으면 복제해서 폭 매개변수를 바꿈).</summary>
    internal static FamilySymbol SizedDoor(Document doc, FamilySymbol baseSym, double widthM)
    {
        var name = $"SF 테스트 {Math.Round(widthM * 1000):0}mm";
        var hit = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
            .FirstOrDefault(s => s.Family.Id == baseSym.Family.Id && s.Name == name);
        if (hit != null) return hit;
        var dup = (FamilySymbol)baseSym.Duplicate(name);
        var wp = dup.get_Parameter(BuiltInParameter.DOOR_WIDTH) ?? dup.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM);
        if (wp != null && !wp.IsReadOnly) wp.Set(Coords.M(widthM));
        else Log.Warn($"문 유형 {baseSym.Name}: 폭 매개변수를 바꿀 수 없음 → 기본 폭 사용");
        return dup;
    }

    /// <summary>문짝이 열리는 쪽: 평면 기호의 호(열림 궤적) 중점이 Facing 쪽이면 +1, 반대면 −1. 확인 못 하면 가정값.</summary>
    internal static int SwingSide(FamilyInstance inst, ViewPlan? view, out bool measured)
    {
        measured = false;
        if (view != null && inst.Location is LocationPoint lp)
        {
            var geo = inst.get_Geometry(new Options { View = view });
            var arcs = new List<Arc>();
            void Walk(GeometryElement ge)
            {
                foreach (var o in ge)
                {
                    if (o is Arc a) arcs.Add(a);
                    else if (o is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                }
            }
            if (geo != null) Walk(geo);
            if (arcs.Count > 0)
            {
                var m = arcs.OrderByDescending(a => a.Length).First().Evaluate(0.5, true) - lp.Point;
                double s = m.X * inst.FacingOrientation.X + m.Y * inst.FacingOrientation.Y;
                if (Math.Abs(s) > Coords.M(0.05)) { measured = true; return s > 0 ? 1 : -1; }
            }
        }
        return SwingTowardFacingAssumed ? 1 : -1;
    }
}

/// <summary>입력 창: 유형(A·B·C·D·무작위)과 시드. 변수 범위는 설정 파일(메모장으로 수정).</summary>
static class GenDialog
{
    public static (string? Type, string? Seed) Ask(List<string> webIds)
    {
        using var f = new WinForms.Form
        {
            Text = "반지하 자동 생성 (테스트)", Width = 460, Height = 300, FormBorderStyle = WinForms.FormBorderStyle.FixedDialog,
            StartPosition = WinForms.FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
        };
        var info = new WinForms.Label
        {
            Left = 12, Top = 10, Width = 420, Height = 40,
            Text = $"대상 건물: {string.Join(", ", webIds)}\n생성 구조는 실제 건물이 아닌 테스트 전용입니다 (웹에 '테스트'로 표시).",
        };
        var lt = new WinForms.Label { Left = 12, Top = 60, Width = 80, Text = "유형" };
        var type = new WinForms.ComboBox { Left = 100, Top = 56, Width = 320, DropDownStyle = WinForms.ComboBoxStyle.DropDownList };
        type.Items.AddRange(new object[] { "A — 외부 지하계단 직접 진입", "B — 지표면 공동현관 + 내부 계단", "C — 지표보다 높은 공동현관 + 내부 계단", "D — 시연용 복합 (계단 아래 턱·복도 중간 턱·양쪽 세대 문)", "무작위" });
        type.SelectedIndex = 4;
        var ls = new WinForms.Label { Left = 12, Top = 96, Width = 80, Text = "시드" };
        var seed = new WinForms.TextBox { Left = 100, Top = 92, Width = 320, PlaceholderText = "비우면 자동 (같은 시드·유형 = 같은 모델)" };
        var rng = new WinForms.LinkLabel { Left = 100, Top = 128, Width = 320, Text = "변수 범위 설정 파일 열기 (메모장)" };
        rng.LinkClicked += (_, _) =>
        {
            GenRanges.LoadOrCreate();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{GenRanges.FilePath}\"") { UseShellExecute = true });
        };
        var ok = new WinForms.Button { Text = "생성", Left = 236, Top = 200, Width = 90, DialogResult = WinForms.DialogResult.OK };
        var cancel = new WinForms.Button { Text = "취소", Left = 332, Top = 200, Width = 90, DialogResult = WinForms.DialogResult.Cancel };
        f.Controls.AddRange(new WinForms.Control[] { info, lt, type, ls, seed, rng, ok, cancel });
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        if (f.ShowDialog() != WinForms.DialogResult.OK) return (null, null);
        var t = type.SelectedIndex switch { 0 => "A", 1 => "B", 2 => "C", 3 => "D", _ => "무작위" };
        var s = string.IsNullOrWhiteSpace(seed.Text) ? DateTime.Now.ToString("HHmmss") + new Random().Next(100, 999) : seed.Text.Normalize(System.Text.NormalizationForm.FormKC).Trim();   // 한글 입력기 전각 숫자(８) → 8
        return (t, s);
    }
}
