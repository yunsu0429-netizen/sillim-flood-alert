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
            var minor = LineStyle(doc, "SF 등고선", Palette.ContourMinor, 1);
            var major = LineStyle(doc, "SF 등고선 계곡선", Palette.ContourMajor, 2);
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
            MakeView(doc, View3DName, new XYZ(-1, -1, 0.8));
            MakeView(doc, ViewTopName, new XYZ(0, 0, 1));
            MakeSchedule(doc);
            t.Commit();
        }
        using (var t = new Transaction(doc, "침수위험: 관리 화면 색"))
        {
            t.Start();
            Restyle(doc);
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

    /// <summary>관리 화면 색 (보기 편하게, 2026-10-26): 위험할수록 진하고 따뜻한 색, 안전·비대상은 연하게 물러나게.
    /// 지형·등고선은 옅은 흙색으로 건물 색과 다투지 않게, 배경은 옅은 하늘색 그라데이션.</summary>
    public static class Palette
    {
        public static readonly (string Name, Color Fill, int Transparency)[] GradeColors =
        {
            (Grades.Ko[0], new Color(134, 196, 160), 15),          // 낮음: 차분한 초록 (조금 투명 — 배경처럼)
            (Grades.Ko[1], new Color(246, 205, 97), 0),            // 주의: 따뜻한 노랑
            (Grades.Ko[2], new Color(239, 138, 54), 0),            // 경고: 주황
            (Grades.Ko[3], new Color(196, 45, 62), 0),             // 위험: 진한 빨강 (가장 눈에 띄게)
            (Grades.NoData, new Color(170, 172, 178), 35),         // 판정 불가: 회색
            (Grades.NotTarget, new Color(226, 229, 234), 70),      // 반지하 아님: 아주 연하게 (맥락만)
        };
        public static readonly Color Vulnerable = new(112, 64, 196);       // 평상시 취약: 보라 테두리
        public static readonly Color Gauge = new(38, 120, 210);            // 하수관 수위계: 파랑
        public static readonly Color Terrain = new(238, 233, 220);         // 지형: 옅은 모래색
        public static readonly Color TerrainEdge = new(214, 206, 188);
        public static readonly Color ContourMinor = new(214, 202, 180);
        public static readonly Color ContourMajor = new(168, 142, 104);
        public static readonly Color MassEdge = new(150, 152, 158);
        public static Color Darker(Color c, double k = 0.72) => new((byte)(c.Red * k), (byte)(c.Green * k), (byte)(c.Blue * k));
    }

    /// <summary>트랜잭션 안에서 호출. 관리 뷰 2개에 등급 필터·지형·등고선·배경 색을 (다시) 입힌다. 모델 형상·매개변수는 그대로.</summary>
    public static int Restyle(Document doc)
    {
        var views = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>()
            .Where(v => !v.IsTemplate && (v.Name == View3DName || v.Name == ViewTopName)).ToList();
        if (views.Count == 0) return 0;
        var minorStyle = LineStyle(doc, "SF 등고선", Palette.ContourMinor, 1);
        LineStyle(doc, "SF 등고선 계곡선", Palette.ContourMajor, 2);
        var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .First(f => f.GetFillPattern().IsSolidFill);
        var cats = new List<ElementId> { new(BuiltInCategory.OST_GenericModel) };
        var gradeId = SharedParams.IdOf(doc, SharedParams.GradeP);
        var vulId = SharedParams.IdOf(doc, SharedParams.VulnerableP);
        var kindId = SharedParams.IdOf(doc, SharedParams.Kind);
        var filters = new List<(ParameterFilterElement F, OverrideGraphicSettings O)>();
        OverrideGraphicSettings Fill(Color c, int tr) => new OverrideGraphicSettings()
            .SetSurfaceForegroundPatternId(solid.Id).SetSurfaceForegroundPatternColor(c)
            .SetCutForegroundPatternId(solid.Id).SetCutForegroundPatternColor(c)
            .SetProjectionLineColor(Palette.Darker(c)).SetSurfaceTransparency(tr);
        foreach (var (name, c, tr) in Palette.GradeColors)
            filters.Add((Filter(doc, "SF 등급 " + name, cats, ParameterFilterRuleFactory.CreateEqualsRule(gradeId, name)), Fill(c, tr)));
        filters.Add((Filter(doc, "SF 하수관 수위계", cats, ParameterFilterRuleFactory.CreateBeginsWithRule(kindId, "하수관 수위계")), Fill(Palette.Gauge, 0)));
        filters.Add((Filter(doc, "SF 평상시 취약", cats, ParameterFilterRuleFactory.CreateEqualsRule(vulId, 1)),
                     new OverrideGraphicSettings().SetProjectionLineColor(Palette.Vulnerable).SetProjectionLineWeight(6)));
        var terrain = new OverrideGraphicSettings()
            .SetSurfaceForegroundPatternId(solid.Id).SetSurfaceForegroundPatternColor(Palette.Terrain)
            .SetCutForegroundPatternId(solid.Id).SetCutForegroundPatternColor(Palette.TerrainEdge)
            .SetProjectionLineColor(Palette.TerrainEdge);
        foreach (var v in views)
        {
            foreach (var (f, o) in filters)
            {
                if (!v.GetFilters().Contains(f.Id)) v.AddFilter(f.Id);
                v.SetFilterOverrides(f.Id, o);
            }
            v.SetCategoryOverrides(new ElementId(BuiltInCategory.OST_Toposolid), terrain);
            v.SetCategoryOverrides(new ElementId(BuiltInCategory.OST_GenericModel), new OverrideGraphicSettings().SetProjectionLineColor(Palette.MassEdge));
            v.DisplayStyle = DisplayStyle.ShadingWithEdges;
            // 조감도에서는 2m 등고선이 비스듬히 겹쳐 줄무늬처럼 보이므로 10m 계곡선만 (위에서 보기에는 둘 다)
            var minorCat = minorStyle.GraphicsStyleCategory;
            if (v.CanCategoryBeHidden(minorCat.Id)) v.SetCategoryHidden(minorCat.Id, v.Name == View3DName);
            // Toposolid가 스스로 그리는 1차·2차 등고선·분할선은 숨김 (우리 등고선과 겹쳐 검은 줄무늬가 됨). 모서리는 옅게
            foreach (var bic in new[] { BuiltInCategory.OST_ToposolidContours, BuiltInCategory.OST_ToposolidSecondaryContours,
                                        BuiltInCategory.OST_ToposolidSplitLines, BuiltInCategory.OST_ToposolidHiddenLines })
                if (v.CanCategoryBeHidden(new ElementId(bic))) v.SetCategoryHidden(new ElementId(bic), true);
            v.SetCategoryOverrides(new ElementId(BuiltInCategory.OST_ToposolidDefault), new OverrideGraphicSettings().SetProjectionLineColor(Palette.TerrainEdge));
            try
            {
                v.SetBackground(ViewDisplayBackground.CreateGradient(new Color(190, 212, 238), new Color(236, 242, 250), new Color(226, 230, 236)));
            }
            catch (Exception ex) { Log.Warn("관리 뷰 배경 설정 실패: " + ex.Message); }
        }
        Log.Info($"관리 화면 색 적용: 뷰 {views.Count}개, 필터 {filters.Count}개");
        return views.Count;
    }

    static ParameterFilterElement Filter(Document doc, string name, IList<ElementId> cats, FilterRule rule)
    {
        var old = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>()
            .FirstOrDefault(f => f.Name == name);
        if (old != null) doc.Delete(old.Id);
        return ParameterFilterElement.Create(doc, name, cats, new ElementParameterFilter(rule));
    }

    static void MakeView(Document doc, string name, XYZ fromDir)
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
