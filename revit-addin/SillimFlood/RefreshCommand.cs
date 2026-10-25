using System.Net.Http;
using System.Text.Json;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>등급 갱신: 판정 서버(/api/risk, /api/state)에서 지금 등급·점수·유입 예상·평상시 취약을 받아
/// 관리 화면 건물 매스의 매개변수만 고친다 (형상은 그대로 → 빠름). 뷰 필터가 매개변수 값으로 색을 바꾼다.
/// 서버 건물 총수가 관리 화면을 만들 때와 다르면(건물 목록이 다시 만들어짐) 엉뚱한 건물에 등급이 붙지 않게 거부한다.</summary>
[Transaction(TransactionMode.Manual)]
public class RefreshCommand : IExternalCommand
{
    public const string DefaultServer = "http://localhost:5173";

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("등급 갱신 시작");
        try
        {
            var doc = data.Application.ActiveUIDocument?.Document ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var masses = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                .Where(e => SharedParams.Comments(e) == SharedParams.SiteTag && SharedParams.Text(e, SharedParams.Bid) != null).ToList();
            if (masses.Count == 0) throw new InvalidOperationException("관리 화면 건물 매스가 없음 — 먼저 '관리 화면 만들기'를 실행하세요");
            var td = new TaskDialog("침수위험 — 등급 갱신")
            {
                MainInstruction = "어느 등급으로 갱신할까요?",
                MainContent = $"판정 서버: {DefaultServer}\n관리 화면 건물 {masses.Count}동",
            };
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "실시간", "지금 강우·하수관 자료로 판정한 등급");
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "2022-08-08 재생 20:40", "신림동 침수 사고 당시 재현 등급");
            td.CommonButtons = TaskDialogCommonButtons.Cancel;
            var pick = td.Show();
            if (pick == TaskDialogResult.Cancel) return Result.Cancelled;
            var q = pick == TaskDialogResult.CommandLink1 ? "mode=live&step=0" : "mode=replay&step=16";

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            Log.Info($"서버 요청 직전 {DefaultServer} ({q})");
            var risk = JsonDocument.Parse(http.GetStringAsync($"{DefaultServer}/api/risk?{q}").Result).RootElement;
            var state = JsonDocument.Parse(http.GetStringAsync($"{DefaultServer}/api/state?{q}").Result).RootElement;
            Log.Info("서버 응답 받음");
            var grades = risk.GetProperty("grades");
            var scores = risk.GetProperty("scores");
            var tflood = risk.GetProperty("t_flood");
            var vul = state.TryGetProperty("vulnerable", out var vv) ? vv.EnumerateArray().Select(x => x.GetInt32()).ToHashSet() : new HashSet<int>();
            var label = (pick == TaskDialogResult.CommandLink1 ? "실시간 " : "2022-08-08 재생 ")
                        + (state.TryGetProperty("cycle_time", out var ct) ? ct.GetString() : "");
            var total = grades.GetArrayLength().ToString();
            var expected = SharedParams.Text(masses[0], SharedParams.DatasetP);
            if (expected != total)
                throw new InvalidOperationException($"건물 목록이 다름: 관리 화면 {expected}동 vs 서버 {total}동 — 관리 화면 파일을 다시 만들어 주세요");

            int n = 0;
            var count = new Dictionary<string, int>();
            using (var t = new Transaction(doc, "침수위험: 등급 갱신"))
            {
                t.Start();
                foreach (var e in masses)
                {
                    int bid = int.Parse(SharedParams.Text(e, SharedParams.Bid)!);
                    bool banjiha = SharedParams.Bool(e, SharedParams.Banjiha) ?? false;
                    int g = grades[bid].GetInt32();
                    double? sc = scores[bid].ValueKind == JsonValueKind.Number ? scores[bid].GetDouble() : null;
                    int tf = tflood[bid].GetInt32();
                    SiteCommand.ApplyGrade(e, banjiha, g, sc, tf, vul.Contains(bid), label);
                    var name = Grades.Name(g, banjiha);
                    count[name] = count.GetValueOrDefault(name) + 1;
                    n++;
                }
                t.Commit();
            }
            var summary = string.Join(", ", count.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"));
            Log.Info($"등급 갱신 완료 {n}동: {summary} ({label})");
            TaskDialog.Show("침수위험 — 등급 갱신", $"{label}\n{n}동 갱신: {summary}\n\n로그: {Log.FilePath}");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            var inner = ex is AggregateException ae && ae.InnerException != null ? ae.InnerException : ex;
            Log.Error("등급 갱신 실패", inner);
            Dialogs.ShowException("등급 갱신 실패 (판정 서버가 켜져 있는지 확인)", inner);
            message = inner.Message;
            return Result.Failed;
        }
    }
}
