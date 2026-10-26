using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>AI 판정 결과 색상 표시 (개발_프롬프트 Phase 4.2): 전용 3D 뷰 'FL_침수해석_3D'에서만 OverrideGraphicSettings로 칠한다.
/// 원래 재질·다른 뷰는 바꾸지 않고, 끄기는 이 뷰의 재정의를 지워 원래대로 돌린다. 범례는 대시보드에 표시.</summary>
public static class ColorView
{
    public const string ViewName = "FL_침수해석_3D";

    public static readonly (string Label, Color Color)[] Legend =
    {
        ("저류 노드 바닥", new Color(47, 111, 219)),
        ("계단 연결 (경사 바닥·계단)", new Color(123, 44, 191)),
        ("유입구 (표시 객체·외벽 개구부)", new Color(214, 49, 43)),
        ("판정 대상 문 (세대 현관문)", new Color(242, 194, 48)),
        ("면적에서 뺀 벽 (반투명)", new Color(150, 150, 150)),
        ("확신도 낮음·덮개 불확실", new Color(240, 124, 30)),
    };

    /// <summary>트랜잭션 안에서 호출. 전용 3D 뷰 (없으면 만들고, 건물 주변으로 단면 상자).</summary>
    public static View3D EnsureView(Document doc, string webId)
    {
        var v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(x => !x.IsTemplate && x.Name == ViewName);
        if (v == null)
        {
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(t => t.ViewFamily == ViewFamily.ThreeDimensional);
            v = View3D.CreateIsometric(doc, vft.Id);
            v.Name = ViewName;
        }
        var (min, max) = Region(doc, webId);
        v.SetSectionBox(new BoundingBoxXYZ { Min = new XYZ(min.X, min.Y, min.Z - Coords.M(0.5)), Max = new XYZ(max.X, max.Y, Coords.M(3.5)) });
        v.IsSectionBoxActive = true;
        v.DisplayStyle = DisplayStyle.ShadingWithEdges;
        return v;
    }

    /// <summary>건물 외곽 벽 범위 + 4.5m (사실 추출과 같은 범위).</summary>
    public static (XYZ Min, XYZ Max) Region(Document doc, string webId)
    {
        var bbs = GenerateCommand.BuildingWalls(doc, webId).Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bbs.Count == 0) throw new InvalidOperationException($"건물 {webId}의 외곽 벽이 없음");
        double pad = Coords.M(4.5);
        return (new XYZ(bbs.Min(b => b!.Min.X) - pad, bbs.Min(b => b!.Min.Y) - pad, bbs.Min(b => b!.Min.Z) - Coords.M(2)),
                new XYZ(bbs.Max(b => b!.Max.X) + pad, bbs.Max(b => b!.Max.Y) + pad, bbs.Max(b => b!.Max.Z)));
    }

    public static List<Element> RegionElements(Document doc, string webId)
    {
        var (min, max) = Region(doc, webId);
        return new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => e.Category != null && e.get_BoundingBox(null) is { } b && b.Max.X > min.X && b.Min.X < max.X && b.Max.Y > min.Y && b.Min.Y < max.Y)
            .ToList();
    }

    /// <summary>트랜잭션 안에서 호출. on = 칠하기, off = 이 뷰의 재정의 지우기. 반환: 칠한 객체 수.</summary>
    public static int Apply(Document doc, string webId, bool on, IEnumerable<string>? inletOpeningIds = null)
    {
        var v = EnsureView(doc, webId);
        var els = RegionElements(doc, webId);
        foreach (var e in els) v.SetElementOverrides(e.Id, new OverrideGraphicSettings());
        if (!on) return 0;
        var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
        OverrideGraphicSettings Paint(Color c, int transparency = 0)
        {
            var o = new OverrideGraphicSettings().SetProjectionLineColor(c).SetSurfaceTransparency(transparency);
            if (solid != null) o.SetSurfaceForegroundPatternId(solid.Id).SetSurfaceForegroundPatternColor(c)
                                .SetCutForegroundPatternId(solid.Id).SetCutForegroundPatternColor(c);
            return o;
        }
        string? T(Element e, string n) => SharedParams.Text(e, n);
        var nodeFloors = els.Where(e => T(e, "FL_객체역할") == "저류노드").ToList();
        int n = 0;
        foreach (var e in els)
        {
            Color? c = null;
            int tr = 0;
            var role = T(e, "FL_객체역할");
            if (role == "저류노드") c = Legend[0].Color;
            else if (role == "계단") c = Legend[1].Color;
            else if (SharedParams.Comments(e) == $"{AnalyzeCommand.MarkerTag}:{webId}" && T(e, "FL_연결유형") == "유입구") c = Legend[2].Color;
            else if (e is Opening && inletOpeningIds != null && inletOpeningIds.Contains(e.Id.Value.ToString())) c = Legend[2].Color;
            else if (SharedParams.Bool(e, "FL_판정대상") == true) c = Legend[3].Color;
            else if (e is Wall w && TouchesNode(w, nodeFloors)) { c = Legend[4].Color; tr = 60; }
            if (c == null) continue;
            if (T(e, "FL_AI확신도") == "낮음" || T(e, "FL_상부덮개") == "불확실") c = Legend[5].Color;
            v.SetElementOverrides(e.Id, Paint(c, tr));
            n++;
        }
        return n;
    }

    /// <summary>벽이 노드 바닥과 평면으로 겹치고 높이로 맞닿는가 (유효면적에서 빠진 벽 — 판정 서버 규칙과 같은 근사).</summary>
    static bool TouchesNode(Wall w, List<Element> floors)
    {
        var wb = w.get_BoundingBox(null);
        if (wb == null) return false;
        return floors.Any(f => f.get_BoundingBox(null) is { } fb && wb.Max.X > fb.Min.X && wb.Min.X < fb.Max.X &&
                               wb.Max.Y > fb.Min.Y && wb.Min.Y < fb.Max.Y && wb.Min.Z <= fb.Max.Z + Coords.M(0.05) && wb.Max.Z >= fb.Min.Z);
    }
}
