using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>가져오기 (웹 → Revit): 교환 파일(src/revit/sync.py export)의 건물 1동을 현재 프로젝트에 만든다.
/// - 외곽 벽: 네이티브 벽 (바로 편집 가능)
/// - 공간망 노드 전체(창·출입구 입력, 계단실·세대·하수 역류 등): 형상 없이 외곽 벽의 '공간망자료' 매개변수에 보관 → 내보내기 때 돌려줌
/// - 창·문은 만들지 않는다: 관리자가 [창·문 배치](또는 아무 창·문 패밀리)로 외곽 벽에 직접 놓으면 내보낼 때 그것이 웹의 개구부가 된다 (Openings)
///   (실내 형상은 실제 모델 또는 반지하 자동 생성 + AI 판정이 맡는다)
/// - 웹_ID로 이전 가져오기 결과(Comments = WebImport)를 먼저 지우고 다시 만든다 (재실행해도 중복 없음)</summary>
[Transaction(TransactionMode.Manual)]
public class ImportCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("가져오기 시작");
        try
        {
            Coords.SelfTest();
            var (key, fromFile) = Dialogs.AskBuilding();
            ExchangeDoc x;
            if (fromFile)
            {
                var path = Dialogs.OpenJson("가져올 교환 파일 (src.revit.sync export 결과)");
                if (path == null) { Log.Info("가져오기 취소"); return Result.Cancelled; }
                x = ExchangeDoc.Load(path);
                Log.Info($"교환 파일 {path}: web_id={x.WebId} 지번={x.Jibun} 노드 {x.Nodes.Count}개");
            }
            else if (key == null) { Log.Info("가져오기 취소"); return Result.Cancelled; }
            else
            {
                x = FromServer(key);
                Log.Info($"판정 서버에서 가져옴 '{key}': web_id={x.WebId} 지번={x.Jibun} 노드 {x.Nodes.Count}개");
            }
            var doc = ProjectDocs.ActiveOrNew(data.Application);
            var summary = Run(doc, x);
            if (ModelImport.Fetch(x.WebId) is { } model)                  // 웹에 그 건물의 Revit 모델이 있으면 지하 요소까지 다시 만든다
                summary += "\n" + ModelImport.Rebuild(doc, x.WebId, model);
            Log.Info("가져오기 완료 " + summary);
            ShowIn3D(data.Application.ActiveUIDocument, x);
            TaskDialog.Show("침수위험 — 가져오기", $"신림동 {x.Jibun} (웹_ID {x.WebId})\n{summary}\n\n로그: {Log.FilePath}");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("가져오기 실패", ex);
            Dialogs.ShowException("가져오기 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    /// <summary>가져온 건물을 바로 3D로: 건물별 3D 뷰 'SF 건물 3D <지번>'(없으면 만듦)을 '일관된 색상'으로 열고 건물에 맞춰 확대.
    /// 단면 상자로 이 건물 주변(외곽 + 5m, 반지하 바닥 아래 ~ 벽 위)만 보여 관리 화면의 다른 건물 매스와 섞이지 않게 한다.</summary>
    static void ShowIn3D(UIDocument? uidoc, ExchangeDoc x)
    {
        if (uidoc == null) return;
        var doc = uidoc.Document;
        var walls = GenerateCommand.BuildingWalls(doc, x.WebId);
        var bbs = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bbs.Count == 0) return;
        double pad = Coords.M(5);
        var min = new XYZ(bbs.Min(b => b!.Min.X) - pad, bbs.Min(b => b!.Min.Y) - pad, Math.Min(bbs.Min(b => b!.Min.Z), 0) - Coords.M(4));   // 지하(최대 지면 아래 ~3.5m)가 잘리지 않게
        var max = new XYZ(bbs.Max(b => b!.Max.X) + pad, bbs.Max(b => b!.Max.Y) + pad, bbs.Max(b => b!.Max.Z) + Coords.M(1));
        var name = $"SF 건물 3D {(string.IsNullOrEmpty(x.Jibun) ? Short(x.WebId) : x.Jibun)}";
        View3D v;
        using (var t = new Transaction(doc, "침수위험: 건물 3D 뷰"))
        {
            t.Start();
            v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(q => !q.IsTemplate && q.Name == name)
                ?? CreateView(doc, name);
            v.DisplayStyle = DisplayStyle.FlatColors;                      // 그래픽 화면 표시 옵션: 일관된 색상
            v.DetailLevel = ViewDetailLevel.Fine;
            v.SetSectionBox(new BoundingBoxXYZ { Min = min, Max = max });
            v.IsSectionBoxActive = true;
            // 지표면 표시판: 반투명 흙색 — 땅속(지하)과 땅 위가 구분돼 보이게
            var solidFill = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
            var earth = new Color(176, 160, 120);
            var ogs = new OverrideGraphicSettings().SetSurfaceTransparency(65).SetSurfaceForegroundPatternColor(earth)
                .SetProjectionLineColor(new Color(150, 132, 92));
            if (solidFill != null) ogs.SetSurfaceForegroundPatternId(solidFill.Id);
            foreach (var g in new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                         .Where(e => e.Name == GroundName && SharedParams.Text(e, SharedParams.WebId) == x.WebId))
                v.SetElementOverrides(g.Id, ogs);
            t.Commit();
        }
        uidoc.ActiveView = v;
        uidoc.GetOpenUIViews().FirstOrDefault(u => u.ViewId == v.Id)?.ZoomAndCenterRectangle(min, max);
        Log.Info($"3D 뷰 '{name}' 열기 (일관된 색상)");
    }

    static View3D CreateView(Document doc, string name)
    {
        var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(t => t.ViewFamily == ViewFamily.ThreeDimensional);
        var v = View3D.CreateIsometric(doc, vft.Id);
        v.Name = name;
        return v;
    }

    /// <summary>판정 서버의 /api/revit/exchange (교환 파일과 같은 내용) — 지번 또는 gid.</summary>
    static ExchangeDoc FromServer(string key)
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        System.Net.Http.HttpResponseMessage r;
        try
        {
            r = http.GetAsync($"{AnalyzeCommand.Server}/api/revit/exchange?key={Uri.EscapeDataString(key)}").GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"판정 서버({AnalyzeCommand.Server})에 연결하지 못함 — 서버를 켜거나 '파일에서…'로 가져오세요. ({ex.Message})");
        }
        var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException($"'{key}' 건물을 찾지 못함 — 신림동 지번(예: 419-1)이나 건물 고유 ID를 확인하세요.");
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"판정 서버 오류 {(int)r.StatusCode}: {body}");
        return ExchangeDoc.Parse(body);
    }


    static string Run(Document doc, ExchangeDoc x)
    {
        int removed, walls = 0;
        Level ground;
        // 외곽 벽은 지표면(SF 지면 = 0)부터 지상 2.6m: 높이 기준이 눈에 보이고, 땅속(지하)은 실측대로 따로 모델링한다.
        // 반지하 자동 생성은 만든 지하 바닥 밑까지 벽 아래끝을 늘린다 (GenerateCommand.FitOutlineWalls). 계산 엔진은 벽 높이를 쓰지 않음
        const double wallHeight = 2.6;
        int entries = x.Nodes.Count(n => n.Entry == "surface");
        using (var t = new Transaction(doc, "침수위험: 준비"))
        {
            t.Start();
            SharedParams.Ensure(doc);
            removed = RemovePrevious(doc, x.WebId);
            ground = Levels.Ensure(doc, "SF 지면", 0);
            t.Commit();
        }
        Log.Info($"이전 가져오기 요소 삭제 {removed}개, 레벨 준비");

        var ring = x.Building.Footprint.Select(p => (p[0], p[1])).ToList();
        using (var t = new Transaction(doc, "침수위험: 외곽 벽"))
        {
            t.Start();
            var wallType = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
            var nodesJson = ExchangeDoc.NodesToJson(x.Nodes);
            for (int i = 0; i + 1 < ring.Count; i++)
            {
                var a = Coords.Local(ring[i].Item1, ring[i].Item2);
                var b = Coords.Local(ring[i + 1].Item1, ring[i + 1].Item2);
                if (a.DistanceTo(b) < Coords.M(0.05)) continue;
                var w = Wall.Create(doc, Line.CreateBound(a, b), wallType, ground.Id, Coords.M(wallHeight), 0, false, false);
                Stamp(w, x);
                SharedParams.SetText(w, SharedParams.NodesJson, nodesJson);
                SharedParams.SetText(w, SharedParams.Jibun, x.Jibun);          // 대시보드 제목 (서버가 꺼져 있을 때)
                walls++;
            }
            GroundPlate(doc, x, ring);
            t.Commit();
        }
        Log.Info($"외곽 벽 {walls}개 (높이 {wallHeight:0.00} m), 공간망 노드 {x.Nodes.Count}개는 벽 매개변수에 보관 (창·문은 만들지 않음)");
        if (walls == 0) throw new InvalidDataException("외곽선이 없어 벽을 만들지 못함");
        return $"외곽 벽 {walls}개 (이전 결과 {removed}개 정리)\n" +
               $"웹의 공간망 노드 {x.Nodes.Count}개(창·출입구 입력 {entries}개 포함)는 외곽 벽의 '{SharedParams.NodesJson}'에 그대로 보관합니다.\n" +
               "창·출입문은 [창·문 배치]로 실제 위치에 직접 놓으세요 — 내보내면 놓은 창·문이 웹의 개구부 자료를 대신합니다.";
    }

    /// <summary>벽에 호스트된 창·문의 실제 문턱 높이 (지면 0 기준 m) = 레벨 표고 + 창턱 높이. 호스트가 아니면 null.</summary>
    internal static double? HostedSillM(Element e)
    {
        if (e is not FamilyInstance { Host: Wall } fi) return null;
        var lv = e.Document.GetElement(fi.LevelId) as Level;
        var sill = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
        if (lv == null || sill == null) return null;
        return Math.Round(Coords.ToM(lv.Elevation + sill.AsDouble()), 3);
    }

    /// <summary>벽에 호스트된 창·문의 유형 폭 (m). 없으면 null.</summary>
    internal static double? HostedWidthM(Element e)
    {
        if (e is not FamilyInstance { Host: Wall } fi) return null;
        foreach (var b in new[] { BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM })
        {
            var p = fi.Symbol.get_Parameter(b) ?? fi.get_Parameter(b);
            if (p != null && p.HasValue && p.AsDouble() > 0) return Math.Round(Coords.ToM(p.AsDouble()), 3);
        }
        return null;
    }

    /// <summary>지표면(높이 0) 표시판: 외곽에서 6m 넓힌 사각형, 두께 5cm(윗면 = 0). 3D 뷰에서 반투명으로 보인다 (ShowIn3D).
    /// 바닥(Floor)이 아니라 일반 모델 DirectShape — AI 판정 사실 추출·웹 모델·면적 계산에 들어가지 않는 표시 전용.
    /// Comments = WebImport·웹_ID라 다시 가져오면 함께 지워진다.</summary>
    static void GroundPlate(Document doc, ExchangeDoc x, List<(double X, double Y)> ring)
    {
        if (ring.Count < 3) return;
        double pad = 6, x0 = ring.Min(p => p.X) - pad, x1 = ring.Max(p => p.X) + pad, y0 = ring.Min(p => p.Y) - pad, y1 = ring.Max(p => p.Y) + pad;
        var pts = new[] { Coords.Local(x0, y0, -0.05), Coords.Local(x1, y0, -0.05), Coords.Local(x1, y1, -0.05), Coords.Local(x0, y1, -0.05) };
        var loop = new CurveLoop();
        for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, Coords.M(0.05));
        var ds = DirectShape.CreateElement(doc, new ElementId(BuiltInCategory.OST_GenericModel));
        ds.SetShape(new GeometryObject[] { solid });
        ds.Name = GroundName;
        Stamp(ds, x);
        SharedParams.SetText(ds, SharedParams.Kind, "지표면 표시 (높이 0, 계산에 안 씀)");
    }

    internal const string GroundName = "SF 지표면 (0 m)";

    /// <summary>가져온 외곽 벽 표시: Comments = WebImport, 웹_ID, 원점.</summary>
    static void Stamp(Element e, ExchangeDoc x)
    {
        SharedParams.Tag(e);
        SharedParams.SetText(e, SharedParams.WebId, x.WebId);
        SharedParams.SetText(e, SharedParams.OriginP, x.Origin.Encode());
    }

    /// <summary>이 건물의 이전 가져오기 요소와, 예전 방식의 공간망 상자 패밀리(SF_웹ID끝_노드)를 지운다.</summary>
    static int RemovePrevious(Document doc, string webId)
    {
        var ids = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => SharedParams.Comments(e) == SharedParams.TagValue && SharedParams.Text(e, SharedParams.WebId) == webId)
            .Select(e => e.Id).ToList();
        if (ids.Count > 0) doc.Delete(ids);
        var prefix = $"SF_{Short(webId)}_";
        var boxes = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
            .Where(f => f.Name.StartsWith(prefix)).Select(f => f.Id).ToList();
        if (boxes.Count > 0) { doc.Delete(boxes); Log.Info($"예전 공간망 상자 패밀리 {boxes.Count}개 삭제"); }
        return ids.Count;
    }

    internal static string Short(string webId) => webId.Length > 10 ? webId[^10..] : webId;
}

static class Levels
{
    public static Level Ensure(Document doc, string name, double elevM)
    {
        var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == name);
        if (lv == null)
        {
            lv = Level.Create(doc, Coords.M(elevM));
            lv.Name = name;
        }
        else if (Math.Abs(lv.Elevation - Coords.M(elevM)) > 1e-6)
        {
            lv.Elevation = Coords.M(elevM);
        }
        return lv;
    }
}
