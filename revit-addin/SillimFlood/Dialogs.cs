using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

static class Dialogs
{
    /// <summary>Revit 기본 오류창은 한 줄짜리라 원인을 못 찾으므로 전체 예외(ex.ToString())를 보여준다.</summary>
    public static void ShowException(string title, Exception ex)
    {
        var td = new TaskDialog("침수위험 — " + title)
        {
            MainInstruction = ex.Message,
            ExpandedContent = ex.ToString(),
            FooterText = "로그: " + Log.FilePath,
        };
        td.Show();
    }

    public static string? OpenJson(string title)
    {
        var d = new FileOpenDialog("교환 파일 (*.json)|*.json") { Title = title };
        if (d.Show() != ItemSelectionDialogResult.Confirmed) return null;
        return ModelPathUtils.ConvertModelPathToUserVisiblePath(d.GetSelectedModelPath());
    }

    public static string? SaveJson(string title, string defaultName)
    {
        var d = new FileSaveDialog("교환 파일 (*.json)|*.json") { Title = title, InitialFileName = defaultName };
        if (d.Show() != ItemSelectionDialogResult.Confirmed) return null;
        return ModelPathUtils.ConvertModelPathToUserVisiblePath(d.GetSelectedModelPath());
    }
}

static class ProjectDocs
{
    /// <summary>열린 프로젝트가 있으면 그것. 없으면 새 프로젝트 — NewProjectDocument만으로는 창이 안 뜨므로
    /// 임시 파일로 SaveAs → 닫기 → OpenAndActivateDocument로 다시 열어야 사용자 눈에 보인다.</summary>
    public static Document ActiveOrNew(UIApplication uiapp)
    {
        var cur = uiapp.ActiveUIDocument?.Document;
        if (cur != null && !cur.IsFamilyDocument) return cur;
        var app = uiapp.Application;
        var template = FindProjectTemplate(app);
        Log.Info("새 프로젝트 생성: " + template);
        var doc = app.NewProjectDocument(template);
        var dir = Path.Combine(Path.GetTempPath(), "SillimFlood");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"침수위험_{DateTime.Now:yyyyMMdd_HHmmss}.rvt");
        doc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
        doc.Close(false);
        Log.Info("임시 저장 후 다시 열기: " + path);
        return uiapp.OpenAndActivateDocument(path).Document;
    }

    static string FindProjectTemplate(Autodesk.Revit.ApplicationServices.Application app)
    {
        if (File.Exists(app.DefaultProjectTemplate)) return app.DefaultProjectTemplate;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", $"RVT {app.VersionNumber}", "Templates");
        foreach (var name in new[] { "DefaultKORKOR.rte", "Default_M_KOR.rte", "Default_M_ENU.rte" })
        {
            var hit = Directory.Exists(root) ? Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault() : null;
            if (hit != null) return hit;
        }
        throw new FileNotFoundException("프로젝트 템플릿을 찾지 못함: " + root);
    }
}
