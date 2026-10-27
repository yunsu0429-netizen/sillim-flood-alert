using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>편집 가능한 상자 패밀리를 즉석에서 만든다 (DirectShape는 유형 편집이 안 되므로 쓰지 않음).
/// 빈 '미터법 일반 모델' 템플릿 → 돌출 상자 → .rfa 저장 → 프로젝트에 LoadFamily.
/// 주의: LoadFamily는 대상 문서에 열린 트랜잭션이 없을 때만 호출해야 한다 (열려 있으면 예외).</summary>
public static class FamilyFactory
{
    static readonly string[] TemplateNames = { "미터법 일반 모델.rft", "Metric Generic Model.rft", "Generic Model.rft" };
    static readonly string[] DoorTemplates = { "미터법 문.rft", "Metric Door.rft", "Door.rft" };
    static readonly string[] WindowTemplates = { "미터법 창.rft", "Metric Window.rft", "Window.rft" };

    public static string FindTemplate(Application app) => FindTemplate(app, TemplateNames);

    static string FindTemplate(Application app, string[] names)
    {
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(app.FamilyTemplatePath)) roots.Add(app.FamilyTemplatePath);
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        roots.Add(Path.Combine(pd, "Autodesk", $"RVT {app.VersionNumber}", "Family Templates"));
        foreach (var root in roots.Where(Directory.Exists))
            foreach (var name in names)
            {
                var hit = Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault();
                if (hit != null) return hit;
            }
        throw new FileNotFoundException($"패밀리 템플릿({string.Join(" / ", names)})을 찾지 못함: " + string.Join(", ", roots));
    }

    /// <summary>벽 호스트 창·문 패밀리 (폭 w, 높이 h m): 창·문 템플릿(호스트 벽 + 개구부)에 틀과 문짝·유리 돌출을 넣어 프로젝트에 읽어 들인다.
    /// 형상 위치는 템플릿 개구부(폭·높이를 바꾼 뒤)에서 읽는다 — 창이면 템플릿의 기본 창턱 위, 문이면 바닥부터.</summary>
    public static Family CreateHostedAndLoad(Document doc, bool window, string familyName, double wM, double hM)
    {
        if (doc.IsModifiable) throw new InvalidOperationException("패밀리 읽기 전에 프로젝트에 열린 트랜잭션이 있음 — 호출 순서 오류");
        var template = FindTemplate(doc.Application, window ? WindowTemplates : DoorTemplates);
        Log.Info($"{(window ? "창" : "문")} 패밀리 생성 시작 {familyName} ({wM:0.###}×{hM:0.###} m, 템플릿 {Path.GetFileName(template)})");
        Document fam = doc.Application.NewFamilyDocument(template) ?? throw new InvalidOperationException("패밀리 문서 생성 실패: " + template);
        return LoadBuilt(doc, fam, familyName, () =>
        {
            var fm = fam.FamilyManager;
            if (fm.CurrentType == null) fm.NewType(familyName);
            SetLen(fm, new[] { BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM }, new[] { "Width", "폭", "너비" }, wM);
            SetLen(fm, new[] { BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM }, new[] { "Height", "높이" }, hM);
            var tc = fm.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS);
            if (tc != null) fm.Set(tc, HostedVersion);
            fam.Regenerate();
            var host = new FilteredElementCollector(fam).OfClass(typeof(Wall)).Cast<Wall>().FirstOrDefault()
                       ?? throw new InvalidOperationException("템플릿에 호스트 벽이 없음: " + template);
            var lc = ((LocationCurve)host.Location).Curve;
            var o = new XYZ(lc.GetEndPoint(0).X, lc.GetEndPoint(0).Y, 0);
            var d = (lc.GetEndPoint(1) - lc.GetEndPoint(0)).Normalize();
            var nrm = XYZ.BasisZ.CrossProduct(d);                          // 벽 두께 방향 (벽 위치선 = 벽 중심선)
            double w = Coords.M(wM), h = Coords.M(hM), s0, s1, z0, z1;
            var op = new FilteredElementCollector(fam).OfClass(typeof(Opening)).Cast<Opening>().FirstOrDefault(q => q.IsRectBoundary);
            if (op != null)
            {
                var r = op.BoundaryRect;
                double a = (r[0] - o).DotProduct(d), b = (r[1] - o).DotProduct(d);
                (s0, s1, z0, z1) = (Math.Min(a, b), Math.Max(a, b), Math.Min(r[0].Z, r[1].Z), Math.Max(r[0].Z, r[1].Z));
            }
            else if (MeasureHole(host, o, d) is var (hs0, hs1, hz0, hz1))
            {
                // 템플릿 벽에 실제로 뚫린 구멍을 잰다 (미터법 창.rft는 사각 Opening이 아니라 기본 창턱 매개변수를 못 읽음 →
                // 형상을 창턱 0에 그리면 프로젝트에서 창턱을 바꿀 때 구멍만 따라가 형상과 0.5m 어긋났음)
                (s0, s1, z0, z1) = (hs0, hs1, hz0, hz1);
                Log.Info($"템플릿 벽 구멍 측정: 아래 {Coords.ToM(z0):0.00} m, 위 {Coords.ToM(z1):0.00} m, 폭 {Coords.ToM(s1 - s0):0.00} m");
            }
            else
            {
                double sc = (XYZ.Zero - o).DotProduct(d);                  // 패밀리 원점 = 개구부 가운데
                z0 = window ? DefaultSill(fm) : 0;
                (s0, s1, z1) = (sc - w / 2, sc + w / 2, z0 + h);
                Log.Warn($"템플릿 개구부를 찾지 못함 → 원점 기준으로 형상 배치 (창턱 {Coords.ToM(z0):0.00} m)");
            }
            double depth = Math.Min(host.Width, Coords.M(0.1)), fw = Coords.M(0.05);
            void Box(double a0, double a1, double b0, double b1, double dep)
            {
                if (a1 - a0 < Coords.M(0.005) || b1 - b0 < Coords.M(0.005)) return;
                var bo = o - nrm * (dep / 2);
                XYZ P(double s, double z) => bo + d * s + XYZ.BasisZ * z;
                var pts = new[] { P(a0, b0), P(a1, b0), P(a1, b1), P(a0, b1) };
                var loop = new CurveArray();
                for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
                var prof = new CurveArrArray();
                prof.Append(loop);
                fam.FamilyCreate.NewExtrusion(true, prof, SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(nrm, bo)), dep);
            }
            Box(s0, s0 + fw, z0, z1, depth);                               // 양옆 틀
            Box(s1 - fw, s1, z0, z1, depth);
            Box(s0 + fw, s1 - fw, z1 - fw, z1, depth);                     // 위 틀
            if (window)
            {
                Box(s0 + fw, s1 - fw, z0, z0 + fw, depth);                 // 아래 틀 (창턱)
                Box(s0 + fw, s1 - fw, z0 + fw, z1 - fw, Coords.M(0.012));  // 유리
            }
            else
            {
                Box(s0 + fw, s1 - fw, z0, z1 - fw, Coords.M(0.04));        // 문짝 (닫힌 상태)
            }
        });
    }

    /// <summary>호스트 벽 형상의 수평 면으로 구멍 위치를 잰다: 구멍 아래면(위를 향함, 벽 윗면 제외) / 윗면(아래를 향함, 벽 아랫면 제외).
    /// 문은 아래면이 없으므로 벽 바닥. 반환 (벽 방향 s0, s1, z0, z1) 내부 단위, 못 찾으면 null.</summary>
    static (double, double, double, double)? MeasureHole(Wall host, XYZ o, XYZ d)
    {
        var faces = new List<(PlanarFace F, double Z, bool Up)>();
        foreach (var g in host.get_Geometry(new Options()) ?? Enumerable.Empty<GeometryObject>())
            if (g is Solid sol && sol.Volume > 0)
                foreach (Face f in sol.Faces)
                    if (f is PlanarFace pf && Math.Abs(Math.Abs(pf.FaceNormal.Z) - 1) < 1e-6)
                        faces.Add((pf, pf.Origin.Z, pf.FaceNormal.Z > 0));
        if (faces.Count == 0) return null;
        double zb = faces.Min(q => q.Z), zt = faces.Max(q => q.Z), eps = 1e-4;
        var sill = faces.Where(q => q.Up && q.Z < zt - eps).OrderBy(q => q.Z).FirstOrDefault();
        var head = faces.Where(q => !q.Up && q.Z > zb + eps).OrderByDescending(q => q.Z).FirstOrDefault();
        if (head.F == null) return null;
        var ss = head.F.EdgeLoops.Cast<EdgeArray>().SelectMany(l => l.Cast<Edge>()).SelectMany(e => new[] { e.AsCurve().GetEndPoint(0), e.AsCurve().GetEndPoint(1) })
            .Select(q => (q - o).DotProduct(d)).ToList();
        return (ss.Min(), ss.Max(), sill.F != null ? sill.Z : zb, head.Z);
    }

    /// <summary>창·문 패밀리 형상 판. 유형 주석에 남겨 예전 판(형상과 구멍이 어긋난 것)을 알아보고 다시 만든다.</summary>
    public const string HostedVersion = "SFGeom:2";

    /// <summary>이름이 같은 최신 판 창·문 패밀리가 있으면 그대로, 없거나 예전 판이면 새로 만들어 덮어쓴다 (놓인 창·문도 함께 바뀜). 트랜잭션 밖에서.</summary>
    public static Family Hosted(Document doc, bool window, string name, double wM, double hM)
    {
        var f = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => x.Name == name);
        return f != null && IsCurrent(doc, f) ? f : CreateHostedAndLoad(doc, window, name, wM, hM);
    }

    static bool IsCurrent(Document doc, Family f) =>
        f.GetFamilySymbolIds().Select(doc.GetElement).Any(s => s?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS)?.AsString() == HostedVersion);

    /// <summary>프로젝트의 예전 판 SF_창_WxH / SF_문_WxH 패밀리를 모두 새로 만든다 (이름의 mm 크기 사용). 바꾼 개수.</summary>
    public static int UpgradeHosted(Document doc)
    {
        int n = 0;
        var re = new System.Text.RegularExpressions.Regex(@"^SF_(창|문)_(\d+)x(\d+)$");
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().ToList())
        {
            var m = re.Match(f.Name);
            if (!m.Success || IsCurrent(doc, f)) continue;
            try
            {
                CreateHostedAndLoad(doc, m.Groups[1].Value == "창", f.Name, int.Parse(m.Groups[2].Value) / 1000.0, int.Parse(m.Groups[3].Value) / 1000.0);
                n++;
            }
            catch (Exception ex) { Log.Error($"패밀리 {f.Name} 새로 만들기 실패", ex); }
        }
        if (n > 0) Log.Info($"예전 판 창·문 패밀리 {n}개를 새로 만듦 ({HostedVersion})");
        return n;
    }

    static void SetLen(FamilyManager fm, BuiltInParameter[] bips, string[] names, double meters)
    {
        var all = fm.Parameters.Cast<FamilyParameter>().ToList();
        var p = all.FirstOrDefault(q => q.Definition is InternalDefinition id && bips.Contains(id.BuiltInParameter))
                ?? all.FirstOrDefault(q => names.Contains(q.Definition.Name));
        if (p == null) { Log.Warn($"템플릿에 {names[0]} 매개변수 없음 → 기본값 사용"); return; }
        if (p.IsDeterminedByFormula) { Log.Warn($"{p.Definition.Name}은 수식으로 정해짐 → 기본값 사용"); return; }
        fm.Set(p, Coords.M(meters));
    }

    static double DefaultSill(FamilyManager fm)
    {
        var p = fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(q =>
            q.Definition.Name is "Default Sill Height" or "기본 창턱 높이" ||
            q.Definition is InternalDefinition { BuiltInParameter: BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM });
        return p == null || fm.CurrentType == null ? 0 : fm.CurrentType.AsDouble(p) ?? 0;
    }

    /// <summary>가로 w, 세로 d, 높이 h (m) 상자 패밀리를 만들어 프로젝트에 읽어 들인다 (원점 = 바닥 중심).
    /// 1차: 열린 패밀리 문서에서 familyDoc.LoadFamily(projectDoc) — 프로젝트에 열린 트랜잭션이 없어야 한다.
    /// 2차(1차가 null이면): 저장한 .rfa를 짧은 트랜잭션 안에서 doc.LoadFamily(path).
    /// (doc.LoadFamily(path)를 트랜잭션 밖에서 부르면 Revit 2027은 예외 없이 false만 돌려준다 — 2026-10-21 실제 실행에서 확인)</summary>
    public static Family CreateAndLoad(Document doc, string template, string familyName, double wM, double dM, double hM)
    {
        if (doc.IsModifiable) throw new InvalidOperationException("패밀리 읽기 전에 프로젝트에 열린 트랜잭션이 있음 — 호출 순서 오류");
        Log.Info($"패밀리 생성 시작 {familyName} ({wM:0.###}×{dM:0.###}×{hM:0.###} m)");
        Application app = doc.Application;
        Document fam = app.NewFamilyDocument(template) ?? throw new InvalidOperationException("패밀리 문서 생성 실패: " + template);
        return LoadBuilt(doc, fam, familyName, () =>
        {
            double w = Coords.M(Math.Max(wM, 0.05)), d = Coords.M(Math.Max(dM, 0.05)), h = Coords.M(Math.Max(hM, 0.02));
            var p = new[] { new XYZ(-w / 2, -d / 2, 0), new XYZ(w / 2, -d / 2, 0), new XYZ(w / 2, d / 2, 0), new XYZ(-w / 2, d / 2, 0) };
            var loop = new CurveArray();
            for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(p[i], p[(i + 1) % 4]));
            var profile = new CurveArrArray();
            profile.Append(loop);
            var plane = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
            fam.FamilyCreate.NewExtrusion(true, profile, plane, h);
        });
    }

    /// <summary>열린 패밀리 문서에 build(트랜잭션 안)로 형상을 넣고 저장한 뒤 프로젝트에 읽어 들인다. 패밀리 문서는 항상 닫는다.</summary>
    static Family LoadBuilt(Document doc, Document fam, string familyName, Action build)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SillimFlood", "families");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, familyName + ".rfa");
        Family? loaded = null;
        try
        {
            using (var t = new Transaction(fam, "형상"))
            {
                t.Start();
                build();
                t.Commit();
            }
            fam.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });   // 이름 = 파일 이름, 기록용 사본
            Log.Info($"패밀리 저장 {path} → familyDoc.LoadFamily 직전");
            loaded = fam.LoadFamily(doc, new Overwrite());
            Log.Info($"familyDoc.LoadFamily 직후: {(loaded == null ? "null" : loaded.Name)}");
        }
        finally
        {
            fam.Close(false);
        }
        if (loaded == null)
        {
            using var t = new Transaction(doc, "침수위험: 패밀리 읽기");
            t.Start();
            bool ok = doc.LoadFamily(path, new Overwrite(), out Family f2);
            t.Commit();
            loaded = f2;
            Log.Info($"대체 경로 doc.LoadFamily(트랜잭션 안): ok={ok}, {(f2 == null ? "null" : f2.Name)}");
        }
        loaded ??= new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name == familyName);
        return loaded ?? throw new InvalidOperationException($"패밀리를 읽지 못함: {familyName} (두 방법 모두 실패, 파일 {path})");
    }

    sealed class Overwrite : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = true;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = true;
            return true;
        }
    }
}
