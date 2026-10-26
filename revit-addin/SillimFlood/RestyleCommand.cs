using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>관리 화면 색 다시 적용: 이미 만든 관리 화면(조감·위에서 뷰)에 새 색 체계를 입힌다 (지형·건물을 다시 만들지 않음).</summary>
[Transaction(TransactionMode.Manual)]
public class RestyleCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var doc = uidoc.Document;
            int n;
            using (var t = new Transaction(doc, "침수위험: 관리 화면 색 다시 적용"))
            {
                t.Start();
                n = SiteCommand.Restyle(doc);
                t.Commit();
            }
            if (n == 0)
            {
                TaskDialog.Show("침수위험 — 관리 화면 색", "관리 화면 뷰가 없습니다. 먼저 '관리 화면 만들기'를 실행하세요.");
                return Result.Cancelled;
            }
            var v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(x => x.Name == SiteCommand.View3DName);
            if (v != null) uidoc.ActiveView = v;
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("관리 화면 색 적용 실패", ex);
            Dialogs.ShowException("관리 화면 색 적용 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}
