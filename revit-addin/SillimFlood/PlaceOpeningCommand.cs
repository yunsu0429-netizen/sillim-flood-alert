using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace SillimFlood;

/// <summary>창·문 배치: 크기·문턱 높이(지면 기준)·차수판을 고른 뒤, 가져온 건물의 외곽 벽을 누르는 곳마다 창·문을 놓는다 (Esc = 끝).
/// 패밀리는 'SF_창_폭x높이' / 'SF_문_폭x높이' (없으면 창·문 템플릿으로 즉석 생성, FamilyFactory). 바깥(외곽선 밖)을 향하게,
/// 레벨은 'SF 지면'(0) — 그래서 특성 창의 창턱 높이가 곧 지면 기준 문턱 높이다. 내보내면 이 창·문이 웹의 지표수 입구가 된다 (Openings).</summary>
[Transaction(TransactionMode.Manual)]
public class PlaceOpeningCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var doc = uidoc.Document;
            if (!new FilteredElementCollector(doc).OfClass(typeof(Wall)).Any(w => SharedParams.Comments(w) == SharedParams.TagValue))
                throw new InvalidOperationException("가져온 건물이 없음 — 먼저 '가져오기'로 건물을 불러오세요");
            var o = Dialogs.AskOpening();
            if (o == null) return Result.Cancelled;
            var famName = $"SF_{(o.Window ? "창" : "문")}_{Math.Round(o.WidthM * 1000):0}x{Math.Round(o.HeightM * 1000):0}";
            FamilyFactory.UpgradeHosted(doc);                                // 예전 판(형상·구멍 어긋남) 고치기, 트랜잭션 밖
            var fam = FamilyFactory.Hosted(doc, o.Window, famName, o.WidthM, o.HeightM);
            Level ground;
            FamilySymbol sym;
            using (var t = new Transaction(doc, "침수위험: 창·문 배치 준비"))
            {
                t.Start();
                SharedParams.Ensure(doc);
                ground = Levels.Ensure(doc, "SF 지면", 0);
                sym = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First());
                if (!sym.IsActive) sym.Activate();
                t.Commit();
            }
            int placed = 0;
            while (true)
            {
                Reference r;
                try
                {
                    r = uidoc.Selection.PickObject(ObjectType.PointOnElement, new OutlineWallFilter(),
                        $"{(o.Window ? "창" : "출입문")}을 놓을 외곽 벽 위치를 누르세요 (여러 개 가능 · Esc = 끝)");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }
                var wall = (Wall)doc.GetElement(r);
                var c = ((LocationCurve)wall.Location).Curve;
                var onLine = c.Project(r.GlobalPoint)?.XYZPoint ?? r.GlobalPoint;
                using var t = new Transaction(doc, $"침수위험: {(o.Window ? "창" : "출입문")} 배치");
                t.Start();
                var inst = doc.Create.NewFamilyInstance(new XYZ(onLine.X, onLine.Y, ground.Elevation), sym, wall, ground, StructuralType.NonStructural);
                inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.Set(Coords.M(o.SillM));
                doc.Regenerate();
                var webId = SharedParams.Text(wall, SharedParams.WebId);
                var ring = GenerateCommand.BuildingWalls(doc, webId).Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0))
                    .Select(p => (Coords.ToM(p.X), Coords.ToM(p.Y))).ToList();
                var f = inst.FacingOrientation;                                  // 바깥(외곽선 밖)을 향하게
                if (Geometry2D.Inside(ring, Coords.ToM(onLine.X) + f.X * 0.5, Coords.ToM(onLine.Y) + f.Y * 0.5)) inst.flipFacing();
                SharedParams.SetText(inst, SharedParams.Kind, o.Window ? "창문" : "출입문");
                SharedParams.SetText(inst, SharedParams.Entry, "surface");
                SharedParams.SetBool(inst, SharedParams.HasBarrier, o.BarrierM > 0);
                if (o.BarrierM > 0) SharedParams.SetLenM(inst, SharedParams.BarrierH, o.BarrierM);
                t.Commit();
                placed++;
                Log.Info($"{famName} 배치: 벽 {wall.Id}, 문턱 {o.SillM:0.00} m, 차수판 {o.BarrierM:0.00} m → {inst.Id}");
            }
            if (placed > 0)
                TaskDialog.Show("침수위험 — 창·문 배치", $"{famName} {placed}개를 놓았습니다.\n\n" +
                    "· 문턱 높이: 특성 창 '창턱 높이'(레벨 SF 지면 = 지면 0 기준)\n· 차수판: 데이터의 '차수판여부'·'차수판높이'\n" +
                    "· 물이 가는 곳을 바꾸려면 '연결대상ID'에 공간 ID(예: unit, stair)\n\n[내보내기]를 누르면 놓은 창·문이 웹의 개구부 자료가 됩니다.");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("창·문 배치 실패", ex);
            Dialogs.ShowException("창·문 배치 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    sealed class OutlineWallFilter : ISelectionFilter
    {
        public bool AllowElement(Element e) => e is Wall && SharedParams.Comments(e) == SharedParams.TagValue;
        public bool AllowReference(Reference r, XYZ p) => true;
    }
}
