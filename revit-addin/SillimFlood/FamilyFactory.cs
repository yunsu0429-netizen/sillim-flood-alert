using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>편집 가능한 상자 패밀리를 즉석에서 만든다 (DirectShape는 유형 편집이 안 되므로 쓰지 않음).
/// 빈 '미터법 일반 모델' 템플릿 → 돌출 상자 → .rfa 저장 → 프로젝트에 LoadFamily.
/// 주의: LoadFamily는 대상 문서에 열린 트랜잭션이 없을 때만 호출해야 한다 (열려 있으면 예외).</summary>
public static class FamilyFactory
{
    static readonly string[] TemplateNames = { "미터법 일반 모델.rft", "Metric Generic Model.rft", "Generic Model.rft" };

    public static string FindTemplate(Application app)
    {
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(app.FamilyTemplatePath)) roots.Add(app.FamilyTemplatePath);
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        roots.Add(Path.Combine(pd, "Autodesk", $"RVT {app.VersionNumber}", "Family Templates"));
        foreach (var root in roots.Where(Directory.Exists))
            foreach (var name in TemplateNames)
            {
                var hit = Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault();
                if (hit != null) return hit;
            }
        throw new FileNotFoundException("일반 모델 패밀리 템플릿을 찾지 못함: " + string.Join(", ", roots));
    }

    /// <summary>가로 w, 세로 d, 높이 h (m) 상자 패밀리를 만들어 프로젝트에 읽어 들인다 (원점 = 바닥 중심).
    /// 1차: 열린 패밀리 문서에서 familyDoc.LoadFamily(projectDoc) — 프로젝트에 열린 트랜잭션이 없어야 한다.
    /// 2차(1차가 null이면): 저장한 .rfa를 짧은 트랜잭션 안에서 doc.LoadFamily(path).
    /// (doc.LoadFamily(path)를 트랜잭션 밖에서 부르면 Revit 2027은 예외 없이 false만 돌려준다 — 2026-10-21 실제 실행에서 확인)</summary>
    public static Family CreateAndLoad(Document doc, string template, string familyName, double wM, double dM, double hM)
    {
        if (doc.IsModifiable) throw new InvalidOperationException("패밀리 읽기 전에 프로젝트에 열린 트랜잭션이 있음 — 호출 순서 오류");
        var dir = Path.Combine(Path.GetTempPath(), "SillimFlood", "families");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, familyName + ".rfa");
        Log.Info($"패밀리 생성 시작 {familyName} ({wM:0.###}×{dM:0.###}×{hM:0.###} m)");
        Application app = doc.Application;
        Document fam = app.NewFamilyDocument(template) ?? throw new InvalidOperationException("패밀리 문서 생성 실패: " + template);
        Family? loaded = null;
        try
        {
            using (var t = new Transaction(fam, "상자"))
            {
                t.Start();
                double w = Coords.M(Math.Max(wM, 0.05)), d = Coords.M(Math.Max(dM, 0.05)), h = Coords.M(Math.Max(hM, 0.02));
                var p = new[] { new XYZ(-w / 2, -d / 2, 0), new XYZ(w / 2, -d / 2, 0), new XYZ(w / 2, d / 2, 0), new XYZ(-w / 2, d / 2, 0) };
                var loop = new CurveArray();
                for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(p[i], p[(i + 1) % 4]));
                var profile = new CurveArrArray();
                profile.Append(loop);
                var plane = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                fam.FamilyCreate.NewExtrusion(true, profile, plane, h);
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
