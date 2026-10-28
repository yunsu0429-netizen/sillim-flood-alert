using System.Reflection;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>리본: [침수위험] 탭 → [웹 동기화] 패널 → 가져오기 / 내보내기 (방향별로 버튼을 나눠 문제가 어느 쪽인지 바로 구분). 아이콘은 Icons.cs.
/// [침수위험 관리] 탭 → [시연 모델](반지하 자동 생성 · 자동 생성 모델 삭제) · [관리 화면](만들기 · 색 다시 적용 · 등급 갱신).
/// 창·문은 Revit 기본 창·문 도구로 외곽 벽에 놓는다 (PlaceOpeningCommand는 리본에서 뺐음).</summary>
public class App : IExternalApplication
{
    public const string TabName = "침수위험";
    public const string ToolsTab = "침수위험 관리";       // 시연 모델 생성·삭제와 관리 화면 (판정 흐름과 분리)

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
                ToolTip = "교환 파일(src.revit.sync export)의 건물 외곽 벽과 창·출입구(벽에 호스트된 창·문 패밀리)를 이 프로젝트에 만듭니다. 같은 웹_ID의 이전 결과는 먼저 지웁니다.",
            }.With(Icons.Import));
            panel.AddItem(new PushButtonData("SF_Export", "내보내기\n(Revit→웹)", asm.Location, typeof(ExportCommand).FullName)
            {
                ToolTip = "웹_ID가 있는 요소의 현재 속성·위치와 모델 형상을 판정 서버로 바로 보내 웹 판정과 웹 3D 뷰어에 반영합니다 (파일 저장 없음, 사본은 %APPDATA%\\SillimFlood\\exports).",
            }.With(Icons.Export));
            var scen = app.CreateRibbonPanel(TabName, "시나리오(테스트)");
            scen.AddItem(new PushButtonData("SF_Analyze", "AI 판정", asm.Location, typeof(AnalyzeCommand).FullName)
            {
                ToolTip = "선택한(또는 하나뿐인) 건물의 지하 구조를 Claude가 해석해 저류 노드·연결·세대 현관문을 FL_ 매개변수로 기록합니다. 판정 서버(localhost:5173)가 켜져 있어야 합니다.",
            }.With(Icons.Analyze));
            scen.AddItem(new PushButtonData("SF_Dashboard", "대시보드", asm.Location, typeof(DashboardCommand).FullName)
            {
                ToolTip = "AI 판정 결과 확인·수정 창: 경로도, 객체 속성 표(선택·확대·수정), 색상 표시, 정답 비교, 웹 계산 결과.",
            }.With(Icons.Dashboard));
            scen.AddItem(new PushButtonData("SF_Barrier", "차수판\n설계", asm.Location, typeof(BarrierCommand).FullName)
            {
                ToolTip = "판정 서버가 2022-08-08 재생의 최고 수위 + 여유고로 유입구(창·문, 지하 유입구)별 차수판 높이를 계산합니다. 확인 창에서 고른 곳에 차수판을 놓고 웹에 다시 반영합니다. 판정 서버가 켜져 있어야 합니다.",
            }.With(Icons.Barrier));
            try { app.CreateRibbonTab(ToolsTab); } catch (Autodesk.Revit.Exceptions.ArgumentException) { /* 이미 있음 */ }
            var model = app.CreateRibbonPanel(ToolsTab, "시연 모델");
            model.AddItem(new PushButtonData("SF_Generate", "반지하 자동\n생성(테스트)", asm.Location, typeof(GenerateCommand).FullName)
            {
                ToolTip = "선택한(또는 하나뿐인) 가져온 건물 안에 테스트용 반지하(유형 A·B·C, D = 시연용 복합)를 네이티브 바닥·벽·문·경사 바닥 계단으로 만듭니다. 같은 시드 = 같은 모델.",
            }.With(Icons.Generate));
            model.AddItem(new PushButtonData("SF_DeleteGenerated", "자동 생성\n모델 삭제", asm.Location, typeof(DeleteGeneratedCommand).FullName)
            {
                ToolTip = "자동 생성으로 만든 객체(Comments = SFAutoGen:웹_ID)만 지웁니다. 지우기 전에 개수를 보여 줍니다.",
            }.With(Icons.DeleteGenerated));
            var admin = app.CreateRibbonPanel(ToolsTab, "관리 화면");
            admin.AddItem(new PushButtonData("SF_Site", "관리 화면\n만들기", asm.Location, typeof(SiteCommand).FullName)
            {
                ToolTip = "현장 파일(src.revit.site)로 지형·등고선·건물 매스·수위계를 만들고, 등급 색 3D 뷰와 반지하 위험 일람표를 만듭니다.",
            }.With(Icons.Site));
            admin.AddItem(new PushButtonData("SF_Restyle", "색 다시\n적용", asm.Location, typeof(RestyleCommand).FullName)
            {
                ToolTip = "이미 만든 관리 화면(조감·위에서)에 보기 편한 색 체계를 다시 입힙니다. 지형·건물은 다시 만들지 않습니다.",
            }.With(Icons.Restyle));
            admin.AddItem(new PushButtonData("SF_Refresh", "등급\n갱신", asm.Location, typeof(RefreshCommand).FullName)
            {
                ToolTip = "판정 서버(localhost:5173)에서 실시간 또는 2022-08-08 재생 등급을 받아 건물 매스 색·값만 바꿉니다.",
            }.With(Icons.Refresh));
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
