using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>자동 생성 모델 삭제: Comments = SFAutoGen:웹_ID 인 객체만 지운다 (가져온 외곽 벽·공간 상자·손으로 만든 객체는 그대로).
/// 지우기 전에 건물별 개수를 보여 주고 확인을 받는다. 건물 대표 객체(외곽 벽)의 FL_자동생성 표시는 지운다.</summary>
[Transaction(TransactionMode.Manual)]
public class DeleteGeneratedCommand : IExternalCommand
{
    /// <summary>자동 생성이 가져온 외벽에 뚫은 개구부 (정답 파일의 generated_openings UniqueId). 없으면 빈 목록.</summary>
    internal static List<ElementId> TrackedOpenings(Document doc, string webId)
    {
        var p = Path.Combine(BasementGenerator.TruthDir, $"{webId}.json");
        if (!File.Exists(p)) return new();
        using var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
        if (!j.RootElement.TryGetProperty("generated_openings", out var arr)) return new();
        return arr.EnumerateArray().Select(u => doc.GetElement(u.GetString()!)).Where(e => e is Opening).Select(e => e!.Id).ToList();
    }

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        try
        {
            var doc = data.Application.ActiveUIDocument?.Document ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var gen = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .Where(e => SharedParams.Comments(e) is { } c && c.StartsWith(SharedParams.AutoTag + ":")).ToList();
            if (gen.Count == 0)
            {
                TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", "자동 생성 객체가 없습니다.");
                return Result.Cancelled;
            }
            var byB = gen.GroupBy(e => SharedParams.Comments(e)![(SharedParams.AutoTag.Length + 1)..]).ToList();
            var summary = string.Join("\n", byB.Select(g => $"건물 {g.Key}: {g.Count()}개"));
            var r = TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", $"자동 생성 객체 {gen.Count}개를 지웁니다.\n{summary}\n\n다른 객체는 지우지 않습니다. 계속할까요?",
                TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No);
            if (r != TaskDialogResult.Yes) return Result.Cancelled;
            using var t = new Transaction(doc, "침수위험: 자동 생성 모델 삭제");
            t.Start();
            var markers = new FilteredElementCollector(doc).WhereElementIsNotElementType()       // 그 건물의 AI 판정 표시 객체도 함께
                .Where(e => byB.Any(g => SharedParams.Comments(e) == $"{AnalyzeCommand.MarkerTag}:{g.Key}")).Select(e => e.Id);
            doc.Delete(gen.Select(e => e.Id).Concat(byB.SelectMany(g => TrackedOpenings(doc, g.Key))).Concat(markers).ToList());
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
            Log.Info($"자동 생성 모델 삭제 {gen.Count}개 ({summary.Replace('\n', ' ')})");
            TaskDialog.Show("침수위험 — 자동 생성 모델 삭제", $"{gen.Count}개를 지웠습니다.");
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
