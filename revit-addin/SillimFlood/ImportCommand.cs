using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>가져오기 (웹 → Revit): 교환 파일(src/revit/sync.py export)의 건물 1동을 현재 프로젝트에 만든다.
/// - 외곽 벽: 네이티브 벽 (바로 편집 가능)
/// - 공간망 노드(입구·계단실·세대 등): 즉석 상자 패밀리 + 공유 매개변수 (속성 창에서 편집)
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
            var path = Dialogs.OpenJson("가져올 교환 파일 (src.revit.sync export 결과)");
            if (path == null) { Log.Info("가져오기 취소"); return Result.Cancelled; }
            var x = ExchangeDoc.Load(path);
            Log.Info($"교환 파일 {path}: web_id={x.WebId} 지번={x.Jibun} 노드 {x.Nodes.Count}개");
            var doc = ProjectDocs.ActiveOrNew(data.Application);
            var summary = Run(doc, x);
            Log.Info("가져오기 완료 " + summary);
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

    static string Run(Document doc, ExchangeDoc x)
    {
        int removed, walls = 0, placed = 0;
        Level ground, basement;
        double floorMin = x.Nodes.Where(n => n.FloorM.HasValue).Select(n => n.FloorM!.Value).DefaultIfEmpty(-1.2).Min();
        double wallH = x.Nodes.Where(n => n.IsStorage).Select(n => (n.HeightM ?? 2.4)).DefaultIfEmpty(2.4).Max();
        using (var t = new Transaction(doc, "침수위험: 준비"))
        {
            t.Start();
            SharedParams.Ensure(doc);
            removed = RemovePrevious(doc, x.WebId);
            ground = Levels.Ensure(doc, "SF 지면", 0);
            basement = Levels.Ensure(doc, "SF 반지하 바닥", floorMin);
            t.Commit();
        }
        Log.Info($"이전 가져오기 요소 삭제 {removed}개, 레벨 준비");

        using (var t = new Transaction(doc, "침수위험: 외곽 벽"))
        {
            t.Start();
            var wallType = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
            var ring = x.Building.Footprint;
            for (int i = 0; i + 1 < ring.Count; i++)
            {
                var a = Coords.Local(ring[i][0], ring[i][1]);
                var b = Coords.Local(ring[i + 1][0], ring[i + 1][1]);
                if (a.DistanceTo(b) < Coords.M(0.05)) continue;
                var w = Wall.Create(doc, Line.CreateBound(a, b), wallType, basement.Id, Coords.M(wallH), 0, false, false);
                Stamp(w, x, null);
                walls++;
            }
            t.Commit();
        }
        Log.Info($"외곽 벽 {walls}개");

        var template = FamilyFactory.FindTemplate(doc.Application);
        foreach (var n in x.Nodes)
        {
            // 1) 패밀리 파일 만들기·읽기 — 프로젝트 문서에 트랜잭션이 열려 있지 않은 시점
            var (w, d, h, zM, level) = Box(n, x, ground, basement);
            var famName = $"SF_{Short(x.WebId)}_{n.Id}";
            var fam = FamilyFactory.CreateAndLoad(doc, template, famName, w, d, h);
            // 2) 배치·속성은 짧은 트랜잭션으로 따로
            using var t = new Transaction(doc, $"침수위험: {n.Kind ?? n.Id}");
            t.Start();
            var sym = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First());
            if (!sym.IsActive) sym.Activate();
            var pos = n.Position ?? new Pos();
            var inst = doc.Create.NewFamilyInstance(Coords.Local(pos.X, pos.Y), sym, level, StructuralType.NonStructural);
            var off = inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
            if (off != null && !off.IsReadOnly) off.Set(Coords.M(zM - Coords.ToM(level.Elevation)));
            Stamp(inst, x, n);
            t.Commit();
            placed++;
            Log.Info($"노드 배치 {n.Id} ({n.Kind}) {famName}");
        }
        return $"외곽 벽 {walls}개, 공간망 노드 {placed}개 (이전 결과 {removed}개 정리)";
    }

    /// <summary>노드 상자 크기·높이 (m)와 기준 레벨. 입구 = 폭×0.2×0.3 표지(문턱 높이), 저류 = 면적 정사각형×넘침 높이(바닥 높이).</summary>
    static (double w, double d, double h, double z, Level level) Box(Node n, ExchangeDoc x, Level ground, Level basement)
    {
        if (n.IsStorage)
        {
            double side = Math.Sqrt(Math.Max(n.AreaM2 ?? 4, 0.5));
            return (side, side, Math.Max(n.HeightM ?? 0.1, 0.02), n.FloorM ?? -1.2, basement);
        }
        if (n.Entry == "sewer")
        {
            var sink = x.Nodes.FirstOrDefault(m => m.Id == n.Next);
            return (0.3, 0.3, 0.05, sink?.FloorM ?? -1.2, basement);
        }
        return (Math.Max(n.WidthM ?? 1.0, 0.1), 0.2, 0.3, n.SillM ?? 0, ground);
    }

    static void Stamp(Element e, ExchangeDoc x, Node? n)
    {
        SharedParams.Tag(e);
        SharedParams.SetText(e, SharedParams.WebId, x.WebId);
        SharedParams.SetText(e, SharedParams.OriginP, x.Origin.Encode());
        if (n == null) return;
        SharedParams.SetText(e, SharedParams.NodeId, n.Id);
        SharedParams.SetText(e, SharedParams.Kind, n.Kind);
        SharedParams.SetBool(e, SharedParams.Storage, n.IsStorage);
        SharedParams.SetText(e, SharedParams.Next, n.Next);
        SharedParams.SetText(e, SharedParams.Entry, n.Entry ?? "none");
        SharedParams.SetLenM(e, SharedParams.Sill, n.SillM);
        SharedParams.SetLenM(e, SharedParams.Width, n.WidthM);
        SharedParams.SetBool(e, SharedParams.HasBarrier, (n.BarrierM ?? 0) > 0);
        SharedParams.SetLenM(e, SharedParams.BarrierH, n.BarrierM);
        if (n.Entry == "sewer")
            SharedParams.SetText(e, SharedParams.CheckValve, n.CheckValve == null ? "모름" : n.CheckValve.Value ? "있음" : "없음");
        SharedParams.SetAreaM2(e, SharedParams.Area, n.AreaM2);
        SharedParams.SetLenM(e, SharedParams.FloorZ, n.FloorM);
        SharedParams.SetLenM(e, SharedParams.SpillH, n.HeightM);
        SharedParams.SetBool(e, SharedParams.Occupied, n.Occupied ?? false);
        SharedParams.SetNum(e, SharedParams.DrainCda, n.DrainCdaM2);
        SharedParams.SetText(e, SharedParams.Assumed, n.Assumed == null ? "" : string.Join(",", n.Assumed));
    }

    static int RemovePrevious(Document doc, string webId)
    {
        var ids = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => SharedParams.Comments(e) == SharedParams.TagValue && SharedParams.Text(e, SharedParams.WebId) == webId)
            .Select(e => e.Id).ToList();
        if (ids.Count > 0) doc.Delete(ids);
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
