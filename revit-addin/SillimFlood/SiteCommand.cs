using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>관리 화면 만들기: 현장 파일(src/revit/site.py)의 지형·등고선·건물 매스·수위계를 Revit에 만들고,
/// 등급 색 3D 뷰 2개(조감·위에서)와 반지하 위험 일람표를 만든다. 웹 대시보드와 같은 자료·같은 원점.
/// - 지형: Toposolid (편집 가능한 Revit 지형)
/// - 등고선: 모델 선 (10m 계곡선은 굵게) — 선 스타일 "SF 등고선", "SF 등고선 계곡선"
/// - 건물 매스: DirectShape 일반 모델 (주변 맥락용 참고 형상 — 수천 동이라 패밀리 대신 사용) + 매개변수(지번·등급·점수…)
/// - 다시 만들면 이전 관리 화면 요소(Comments = WebSite)를 지우고 새로 만든다.</summary>
[Transaction(TransactionMode.Manual)]
public class SiteCommand : IExternalCommand
{
    public const string View3DName = "SF 침수위험 관리 (조감)";
    public const string ViewTopName = "SF 침수위험 관리 (위에서)";
    public const string ScheduleName = "SF 반지하 침수위험 목록";

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("관리 화면 만들기 시작");
        try
        {
            Coords.SelfTest();
            var path = Dialogs.OpenJson("관리 화면 파일 (src.revit.site 결과, site_*.json)");
            if (path == null) return Result.Cancelled;
            var s = SiteDoc.Load(path);
            Log.Info($"현장 파일 {path}: 중심 {s.CenterJibun} 반경 {s.RadiusM}m, 건물 {s.Buildings.Count}, 지형점 {s.Terrain.Points.Count}, 등고선 {s.Contours.Lines.Count}");
            var uidoc = data.Application.ActiveUIDocument;
            var doc = ProjectDocs.ActiveOrNew(data.Application);
            var r = Build(doc, s);
            var v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(x => x.Name == View3DName);
            if (v != null) data.Application.ActiveUIDocument.ActiveView = v;
            TaskDialog.Show("침수위험 — 관리 화면", r + $"\n\n등급 기준: {s.Grades?.Label ?? "없음 (등급 갱신 버튼으로 채우세요)"}\n뷰: {View3DName}, {ViewTopName}\n일람표: {ScheduleName}\n\n로그: {Log.FilePath}");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("관리 화면 만들기 실패", ex);
            Dialogs.ShowException("관리 화면 만들기 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    static string Build(Document doc, SiteDoc s)
    {
        int removed, topoN = 0, lineN = 0, massN = 0, massFail = 0, gaugeN = 0;
        using (var t = new Transaction(doc, "침수위험: 관리 화면 준비"))
        {
            t.Start();
            SharedParams.Ensure(doc);
            var old = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .Where(e => SharedParams.Comments(e) == SharedParams.SiteTag).Select(e => e.Id).ToList();
            // 모델 선에는 Comments 매개변수가 없어 꼬리표를 못 단다 → 등고선은 선 스타일 이름으로 찾는다
            old.AddRange(new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>()
                .Where(c => c.LineStyle != null && c.LineStyle.Name.StartsWith("SF 등고선")).Select(c => c.Id));
            removed = old.Count;
            if (old.Count > 0) doc.Delete(old);
            t.Commit();
        }
        Log.Info($"이전 관리 화면 요소 삭제 {removed}개");
        var ground = WithTx(doc, "레벨", () => Levels.Ensure(doc, "SF 지면", 0));

        // ---- 지형 (Toposolid)
        using (var t = new Transaction(doc, "침수위험: 지형"))
        {
            t.Start();
            var pts = s.Terrain.Points.Select(p => Coords.Local(p[0], p[1], p[2])).ToList();
            var typeId = new FilteredElementCollector(doc).OfClass(typeof(ToposolidType)).FirstElementId();
            var topo = Toposolid.Create(doc, pts, typeId, ground.Id);
            SharedParams.Tag(topo, SharedParams.SiteTag);
            SharedParams.SetText(topo, SharedParams.OriginP, s.Origin.Encode());
            topoN = 1;
            t.Commit();
        }
        Log.Info($"지형 Toposolid 1개 (점 {s.Terrain.Points.Count})");

        // ---- 등고선 (모델 선, 높이별 스케치 평면)
        using (var t = new Transaction(doc, "침수위험: 등고선"))
        {
            t.Start();
            var minor = LineStyle(doc, "SF 등고선", new Color(150, 120, 80), 1);
            var major = LineStyle(doc, "SF 등고선 계곡선", new Color(110, 80, 40), 3);
            var planes = new Dictionary<double, SketchPlane>();
            double tol = doc.Application.ShortCurveTolerance * 2;
            foreach (var c in s.Contours.Lines)
            {
                if (!planes.TryGetValue(c.ZM, out var sp))
                    planes[c.ZM] = sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, Coords.Local(0, 0, c.ZM)));
                var arr = new CurveArray();
                XYZ? prev = null;
                foreach (var p in c.Points)
                {
                    var q = Coords.Local(p[0], p[1], c.ZM);
                    if (prev != null && prev.DistanceTo(q) > tol) arr.Append(Line.CreateBound(prev, q));
                    if (prev == null || prev.DistanceTo(q) > tol) prev = q;
                }
                if (arr.Size == 0) continue;
                foreach (ModelCurve mc in doc.Create.NewModelCurveArray(arr, sp))
                {
                    mc.LineStyle = c.Major ? major : minor;
                    SharedParams.Tag(mc, SharedParams.SiteTag);
                    lineN++;
                }
            }
            t.Commit();
        }
        Log.Info($"등고선 모델 선 {lineN}개");

        // ---- 건물 매스 (DirectShape 일반 모델)
        using (var t = new Transaction(doc, "침수위험: 건물 매스"))
        {
            t.Start();
            var cat = new ElementId(BuiltInCategory.OST_GenericModel);
            foreach (var b in s.Buildings)
            {
                try
                {
                    var solid = Extrude(b.Footprint, b.BaseM ?? 0, Math.Max(b.HeightM, 3));
                    var ds = DirectShape.CreateElement(doc, cat);
                    ds.ApplicationId = "SillimFlood";
                    ds.ApplicationDataId = b.Gid;
                    ds.SetShape(new GeometryObject[] { solid });
                    ds.Name = $"신림동 {b.Jibun}";
                    SharedParams.Tag(ds, SharedParams.SiteTag);
                    SharedParams.SetText(ds, SharedParams.WebId, b.Gid);
                    SharedParams.SetText(ds, SharedParams.Jibun, b.Jibun);
                    SharedParams.SetBool(ds, SharedParams.Banjiha, b.Banjiha);
                    SharedParams.SetText(ds, SharedParams.Bid, b.Bid.ToString());
                    SharedParams.SetText(ds, SharedParams.DatasetP, s.Dataset.BuildingsTotal.ToString());
                    SharedParams.SetText(ds, SharedParams.OriginP, s.Origin.Encode());
                    ApplyGrade(ds, b.Banjiha, b.Grade, b.Score, b.TFlood, b.Vulnerable, s.Grades?.Label);
                    massN++;
                }
                catch (Exception ex)
                {
                    massFail++;
                    Log.Warn($"건물 매스 실패 {b.Jibun} ({b.Gid}): {ex.Message}");
                }
            }
            foreach (var g in s.Gauges)
            {
                var solid = Extrude(new List<double[]> { new[] { g.X - 1, g.Y - 1 }, new[] { g.X + 1, g.Y - 1 },
                    new[] { g.X + 1, g.Y + 1 }, new[] { g.X - 1, g.Y + 1 }, new[] { g.X - 1, g.Y - 1 } }, 0, 5 + 20 * Math.Min(g.Util ?? 0, 1.5));
                var ds = DirectShape.CreateElement(doc, cat);
                ds.SetShape(new GeometryObject[] { solid });
                ds.Name = $"하수관 수위계 {g.Id}";
                SharedParams.Tag(ds, SharedParams.SiteTag);
                SharedParams.SetText(ds, SharedParams.Kind, "하수관 수위계 " + g.Id + (g.Location != null ? $" ({g.Location})" : ""));
                SharedParams.SetNum(ds, SharedParams.GaugeUtil, g.Util);
                gaugeN++;
            }
            t.Commit();
        }
        Log.Info($"건물 매스 {massN}개 (실패 {massFail}), 수위계 {gaugeN}개");

        // ---- 관리용 뷰·일람표
        using (var t = new Transaction(doc, "침수위험: 관리 뷰"))
        {
            t.Start();
            var filters = GradeFilters(doc);
            MakeView(doc, View3DName, filters, new XYZ(-1, -1, 0.8));
            MakeView(doc, ViewTopName, filters, new XYZ(0, 0, 1));
            MakeSchedule(doc);
            t.Commit();
        }
        Log.Info("관리 뷰·일람표 준비");
        return $"지형 {topoN}개, 등고선 {lineN}개, 건물 매스 {massN}개" + (massFail > 0 ? $" (외곽선 문제로 실패 {massFail}개 — 로그 참고)" : "")
               + $", 수위계 {gaugeN}개 (이전 관리 화면 {removed}개 정리)";
    }

    static T WithTx<T>(Document doc, string name, Func<T> f)
    {
        using var t = new Transaction(doc, "침수위험: " + name);
        t.Start();
        var r = f();
        t.Commit();
        return r;
    }

    public static void ApplyGrade(Element e, bool banjiha, int? grade, double? score, int? tFlood, bool? vulnerable, string? label)
    {
        SharedParams.SetText(e, SharedParams.GradeP, Grades.Name(grade, banjiha));
        if (score.HasValue) SharedParams.SetNum(e, SharedParams.ScoreP, Math.Round(score.Value, 1));
        if (tFlood.HasValue) SharedParams.SetNum(e, SharedParams.TFloodP, tFlood.Value);
        SharedParams.SetBool(e, SharedParams.VulnerableP, vulnerable ?? false);
        SharedParams.SetText(e, SharedParams.GradeAt, label ?? "");
    }

    /// <summary>외곽선(m, 닫힌 고리) → 바닥 z(m)에서 높이 h(m)만큼 돌출. 짧은 변은 건너뛰고 반시계 방향으로 맞춘다.</summary>
    static Solid Extrude(List<double[]> ring, double zM, double hM)
    {
        var pts = new List<XYZ>();
        foreach (var p in ring)
        {
            var q = Coords.Local(p[0], p[1], zM);
            if (pts.Count == 0 || pts[^1].DistanceTo(q) > Coords.M(0.05)) pts.Add(q);
        }
        if (pts.Count > 1 && pts[0].DistanceTo(pts[^1]) <= Coords.M(0.05)) pts.RemoveAt(pts.Count - 1);
        if (pts.Count < 3) throw new InvalidOperationException("외곽선 점 부족");
        double area = 0;
        for (int i = 0; i < pts.Count; i++) { var a = pts[i]; var b = pts[(i + 1) % pts.Count]; area += a.X * b.Y - b.X * a.Y; }
        if (area < 0) pts.Reverse();
        var loop = new CurveLoop();
        for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
        return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, Coords.M(hM));
    }

    static GraphicsStyle LineStyle(Document doc, string name, Color color, int weight)
    {
        var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
        var sub = lines.SubCategories.Cast<Category>().FirstOrDefault(c => c.Name == name)
                  ?? doc.Settings.Categories.NewSubcategory(lines, name);
        sub.LineColor = color;
        sub.SetLineWeight(weight, GraphicsStyleType.Projection);
        return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
    }

    /// <summary>등급별 색 (웹과 같은 색) — 침수등급 매개변수 값으로 거르는 뷰 필터. 평상시 취약은 보라 굵은 테두리.</summary>
    static List<(ParameterFilterElement F, OverrideGraphicSettings O)> GradeFilters(Document doc)
    {
        var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .First(f => f.GetFillPattern().IsSolidFill);
        var cats = new List<ElementId> { new(BuiltInCategory.OST_GenericModel) };
        var gradeId = SharedParams.IdOf(doc, SharedParams.GradeP);
        var vulId = SharedParams.IdOf(doc, SharedParams.VulnerableP);
        var spec = new (string Name, Color C, int Transparency)[]
        {
            (Grades.Ko[0], new Color(46, 160, 67), 0), (Grades.Ko[1], new Color(240, 196, 25), 0),
            (Grades.Ko[2], new Color(240, 128, 0), 0), (Grades.Ko[3], new Color(214, 39, 40), 0),
            (Grades.NoData, new Color(150, 150, 150), 0), (Grades.NotTarget, new Color(200, 202, 206), 55),
        };
        var list = new List<(ParameterFilterElement, OverrideGraphicSettings)>();
        foreach (var (name, c, tr) in spec)
        {
            var f = Filter(doc, "SF 등급 " + name, cats, ParameterFilterRuleFactory.CreateEqualsRule(gradeId, name));
            var o = new OverrideGraphicSettings()
                .SetSurfaceForegroundPatternId(solid.Id).SetSurfaceForegroundPatternColor(c)
                .SetCutForegroundPatternId(solid.Id).SetCutForegroundPatternColor(c)
                .SetSurfaceTransparency(tr);
            list.Add((f, o));
        }
        var fv = Filter(doc, "SF 평상시 취약", cats, ParameterFilterRuleFactory.CreateEqualsRule(vulId, 1));
        list.Add((fv, new OverrideGraphicSettings().SetProjectionLineColor(new Color(123, 44, 191)).SetProjectionLineWeight(8)));
        return list;
    }

    static ParameterFilterElement Filter(Document doc, string name, IList<ElementId> cats, FilterRule rule)
    {
        var old = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>()
            .FirstOrDefault(f => f.Name == name);
        if (old != null) doc.Delete(old.Id);
        return ParameterFilterElement.Create(doc, name, cats, new ElementParameterFilter(rule));
    }

    static void MakeView(Document doc, string name, List<(ParameterFilterElement F, OverrideGraphicSettings O)> filters, XYZ fromDir)
    {
        // 이미 있으면 그대로 다시 쓴다 (열려 있는 뷰는 지울 수 없음). 필터는 Filter()가 새로 만들어 다시 붙인다.
        var v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(x => x.Name == name && !x.IsTemplate);
        if (v == null)
        {
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .First(t => t.ViewFamily == ViewFamily.ThreeDimensional);
            v = View3D.CreateIsometric(doc, vft.Id);
            v.Name = name;
        }
        v.DisplayStyle = DisplayStyle.ShadingWithEdges;
        v.DetailLevel = ViewDetailLevel.Medium;
        var eye = fromDir.Normalize().Multiply(Coords.M(2000));
        var forward = eye.Negate().Normalize();
        var up = Math.Abs(forward.Z) > 0.99 ? XYZ.BasisY                                   // 위에서: 북쪽이 위
                 : XYZ.BasisZ.Subtract(forward.Multiply(XYZ.BasisZ.DotProduct(forward))).Normalize();   // 시선에 수직인 위쪽
        v.SetOrientation(new ViewOrientation3D(eye, up, forward));
        foreach (var (f, o) in filters)
        {
            v.AddFilter(f.Id);
            v.SetFilterOverrides(f.Id, o);
        }
    }

    static void MakeSchedule(Document doc)
    {
        var old = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => v.Name == ScheduleName);
        if (old != null) return;                                 // 이미 있으면 그대로 (값은 매개변수라 자동으로 최신)
        var vs = ViewSchedule.CreateSchedule(doc, new ElementId(BuiltInCategory.OST_GenericModel));
        vs.Name = ScheduleName;
        var def = vs.Definition;
        var fields = def.GetSchedulableFields();
        ScheduleField Add(string pname, bool hidden = false)
        {
            var id = SharedParams.IdOf(doc, pname);
            var sf = fields.First(f => f.ParameterId == id);
            var fld = def.AddField(sf);
            fld.IsHidden = hidden;
            return fld;
        }
        Add(SharedParams.Jibun);
        Add(SharedParams.GradeP);
        var score = Add(SharedParams.ScoreP);
        Add(SharedParams.TFloodP);
        Add(SharedParams.VulnerableP);
        Add(SharedParams.GradeAt);
        var ban = Add(SharedParams.Banjiha, hidden: true);
        def.AddFilter(new ScheduleFilter(ban.FieldId, ScheduleFilterType.Equal, 1));
        def.AddSortGroupField(new ScheduleSortGroupField(score.FieldId, ScheduleSortOrder.Descending));
    }
}
