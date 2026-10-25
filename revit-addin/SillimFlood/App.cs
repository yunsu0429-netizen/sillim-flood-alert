using System.Reflection;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>리본: [침수위험] 탭 → [웹 동기화] 패널 → 가져오기 / 내보내기 (방향별로 버튼을 나눠 문제가 어느 쪽인지 바로 구분).</summary>
public class App : IExternalApplication
{
    public const string TabName = "침수위험";

    public Result OnStartup(UIControlledApplication app)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            Log.Info($"애드인 시작: {asm.Location} (버전 {asm.GetName().Version}, Revit {app.ControlledApplication.VersionNumber})");
            try { app.CreateRibbonTab(TabName); } catch (Autodesk.Revit.Exceptions.ArgumentException) { /* 이미 있음 */ }
            var panel = app.CreateRibbonPanel(TabName, "웹 동기화");
            panel.AddItem(new PushButtonData("SF_Import", "가져오기\n(웹→Revit)", asm.Location, typeof(ImportCommand).FullName)
            {
                ToolTip = "교환 파일(src.revit.sync export)의 건물·공간망을 이 프로젝트에 만듭니다. 같은 웹_ID의 이전 결과는 먼저 지웁니다.",
            });
            panel.AddItem(new PushButtonData("SF_Export", "내보내기\n(Revit→웹)", asm.Location, typeof(ExportCommand).FullName)
            {
                ToolTip = "웹_ID가 있는 요소의 현재 속성·위치를 교환 파일로 씁니다. 웹 반영: python -m src.revit.sync ingest <파일>",
            });
            var admin = app.CreateRibbonPanel(TabName, "관리 화면");
            admin.AddItem(new PushButtonData("SF_Site", "관리 화면\n만들기", asm.Location, typeof(SiteCommand).FullName)
            {
                ToolTip = "현장 파일(src.revit.site)로 지형·등고선·건물 매스·수위계를 만들고, 등급 색 3D 뷰와 반지하 위험 일람표를 만듭니다.",
            });
            admin.AddItem(new PushButtonData("SF_Refresh", "등급\n갱신", asm.Location, typeof(RefreshCommand).FullName)
            {
                ToolTip = "판정 서버(localhost:5173)에서 실시간 또는 2022-08-08 재생 등급을 받아 건물 매스 색·값만 바꿉니다.",
            });
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("애드인 시작 실패", ex);
            return Result.Failed;
        }
    }

    public Result OnShutdown(UIControlledApplication app) => Result.Succeeded;
}
