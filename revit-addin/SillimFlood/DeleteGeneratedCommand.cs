using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>자동 생성 모델 삭제: Comments = SFAutoGen:웹_ID 인 객체와 차수판(SFBarrier:웹_ID)만 지운다 (가져온 외곽 벽·공간 상자·손으로 만든 객체는 그대로).
/// 지우기 전에 건물별 개수를 보여 주고 확인을 받는다. 건물 대표 객체(외곽 벽)의 FL_자동생성 표시는 지운다.</summary>
[Transaction(TransactionMode.Manual)]
public class DeleteGeneratedCommand : IExternalCommand
{
    /// <summary>자동 생성이 가져온 외벽에 뚫은 개구부: 정답 파일의 generated_openings UniqueId + 그 건물 외곽 벽에 뚫린 벽 개구부(Opening) 전부.
    /// 가져오기가 웹 모델에서 다시 만든 출입구 개구부(ModelImport)는 정답 파일에 없으므로 외곽 벽 기준으로도 찾는다
    /// (창·문은 패밀리라 Opening이 아님 → 지워지지 않음).</summary>
    internal static List<ElementId> TrackedOpenings(Document doc, string webId)
    {
        var ids = new HashSet<ElementId>();
        var p = Path.Combine(BasementGenerator.TruthDir, $"{webId}.json");
        if (File.Exists(p))
        {
            using var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            if (j.RootElement.TryGetProperty("generated_openings", out var arr))
                foreach (var u in arr.EnumerateArray())
                    if (doc.GetElement(u.GetString()!) is Opening op) ids.Add(op.Id);
        }
        var walls = GenerateCommand.BuildingWalls(doc, webId).Select(w => w.Id).ToHashSet();
        foreach (var op in new FilteredElementCollector(doc).OfClass(typeof(Opening)).Cast<Opening>())
            if (op.Host != null && walls.Contains(op.Host.Id)) ids.Add(op.Id);
        return ids.ToList();
    }

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        try
        {
            var doc = data.Application.ActiveUIDocument?.Document ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var gen = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .Where(e => SharedParams.Comments(e) is { } c && c.StartsWith(SharedParams.AutoTag + ":")).ToList();
            var bars = new FilteredElementCollector(doc).WhereElementIsNotElementType()    // 차수판 설계로 놓은 차수판 (Comments = SFBarrier:웹_ID)
                .Where(e => SharedParams.Comments(e) is { } c && c.StartsWith(BarrierCommand.Tag + ":"))
                .GroupBy(e => SharedParams.Comments(e)![(BarrierCommand.Tag.Length + 1)..]).ToDictionary(g => g.Key, g => g.Count());
            if (gen.Count == 0 && bars.Count == 0)
            {
                TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", "자동 생성 객체와 차수판이 없습니다.");
                return Result.Cancelled;
            }
            var byB = gen.GroupBy(e => SharedParams.Comments(e)![(SharedParams.AutoTag.Length + 1)..]).ToList();
            var keys = byB.Select(g => g.Key).Union(bars.Keys).ToList();
            int nBar = bars.Values.Sum();
            var summary = string.Join("\n", keys.Select(k => $"건물 {k}: 자동 생성 {byB.FirstOrDefault(g => g.Key == k)?.Count() ?? 0}개" +
                                                            (bars.TryGetValue(k, out var nb) ? $" · 차수판 {nb}개" : "")));
            var r = TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", $"자동 생성 객체 {gen.Count}개와 차수판 {nBar}개를 지웁니다.\n{summary}\n\n" +
                "차수판을 지우면 창·문의 '차수판여부·차수판높이'도 없음으로 되돌립니다. 다른 객체는 지우지 않습니다. 계속할까요?",
                TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No);
            if (r != TaskDialogResult.Yes) return Result.Cancelled;
            using var t = new Transaction(doc, "침수위험: 자동 생성 모델 삭제");
            t.Start();
            foreach (var k in bars.Keys) BarrierCommand.ClearPrevious(doc, k);         // 연결 요소 값을 되돌려야 하므로 자동 생성 객체보다 먼저
            var markers = new FilteredElementCollector(doc).WhereElementIsNotElementType()       // 그 건물의 AI 판정 표시 객체도 함께
                .Where(e => byB.Any(g => SharedParams.Comments(e) == $"{AnalyzeCommand.MarkerTag}:{g.Key}")).Select(e => e.Id);
            var del = gen.Select(e => e.Id).Concat(byB.SelectMany(g => TrackedOpenings(doc, g.Key))).Concat(markers).ToList();
            if (del.Count > 0) doc.Delete(del);                                         // 차수판만 있던 경우는 비어 있음
            foreach (var g in byB)
                GenerateCommand.FitOutlineWalls(doc, GenerateCommand.BuildingWalls(doc, g.Key), null);   // 자동 생성 때 내린 외곽 벽 아래끝을 원래대로
            foreach (var g in byB)
                foreach (var w in GenerateCommand.BuildingWalls(doc, g.Key))
                {
                    SharedParams.SetBool(w, SharedParams.FlAuto, false);
                    SharedParams.SetText(w, SharedParams.FlAutoType, null);
                    SharedParams.SetText(w, SharedParams.FlAutoSeed, null);
                }
            t.Commit();
            foreach (var g in byB)
            {
                var p = Path.Combine(BasementGenerator.TruthDir, $"{g.Key}.json");
                if (File.Exists(p)) File.Delete(p);
            }
            Log.Info($"자동 생성 모델 삭제 {gen.Count}개 · 차수판 {nBar}개 ({summary.Replace('\n', ' ')})");
            TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", $"자동 생성 객체 {gen.Count}개와 차수판 {nBar}개를 지웠습니다.\n\n웹에도 반영하려면 [내보내기]를 하세요.");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("자동 생성 모델 삭제 실패", ex);
            Dialogs.ShowException("자동 생성 모델 삭제 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}
