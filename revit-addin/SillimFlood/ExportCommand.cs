using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>내보내기 (Revit → 웹): 가져오기로 만든 요소(Comments = WebImport, 웹_ID 있음)의 현재 속성·위치를 읽어
/// 건물마다 교환 파일 한 개로 쓴다. 웹 쪽은 그 파일로 spaces.json의 건물 항목을 통째로 교체한다
/// (.venv\Scripts\python -m src.revit.sync ingest 파일). 부분 수정 대신 통째 교체.</summary>
[Transaction(TransactionMode.ReadOnly)]
public class ExportCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("내보내기 시작");
        try
        {
            var doc = data.Application.ActiveUIDocument?.Document ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var summary = ExportAll(doc);
            if (summary == null) return Result.Cancelled;
            TaskDialog.Show("침수위험 — 내보내기", summary);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("내보내기 실패", ex);
            Dialogs.ShowException("내보내기 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    /// <summary>건물마다 교환 파일 한 개 (대시보드의 '웹으로 내보내기'도 이것을 부른다). 취소하면 null.</summary>
    public static string? ExportAll(Document doc)
    {
        {
            Coords.SelfTest();
            var tagged = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .Where(e => SharedParams.Comments(e) == SharedParams.TagValue && SharedParams.Text(e, SharedParams.WebId) != null)
                .ToList();
            if (tagged.Count == 0) throw new InvalidOperationException("웹_ID가 있는 요소가 없음 — 먼저 '가져오기'를 실행하세요");
            var groups = tagged.GroupBy(e => SharedParams.Text(e, SharedParams.WebId)!).ToList();
            Log.Info($"웹_ID {groups.Count}개 건물, 요소 {tagged.Count}개");
            var first = groups[0].Key;
            var path = Dialogs.SaveJson("내보낼 교환 파일", $"{first}.from_revit.json");
            if (path == null) { Log.Info("내보내기 취소"); return null; }
            var dir = Path.GetDirectoryName(path)!;
            var written = new List<string>();
            foreach (var g in groups)
            {
                var x = Build(g.Key, g.ToList());
                var p = g.Key == first ? path : Path.Combine(dir, $"{g.Key}.from_revit.json");
                x.Save(p);
                written.Add($"{p} (노드 {x.Nodes.Count}개)");
                Log.Info($"내보냄 {p}: 노드 {x.Nodes.Count}개, 외곽 {x.Building.Footprint.Count}점");
            }
            return string.Join("\n", written) + "\n\n웹에 반영: 프로젝트 폴더에서\n.venv\\Scripts\\python -m src.revit.sync ingest <파일>\n\n로그: " + Log.FilePath;
        }
    }

    static ExchangeDoc Build(string webId, List<Element> els)
    {
        var originText = els.Select(e => SharedParams.Text(e, SharedParams.OriginP)).FirstOrDefault(s => s != null)
                         ?? throw new InvalidOperationException($"{webId}: 원점 매개변수 없음 (가져오기로 만든 요소가 아님)");
        var x = new ExchangeDoc
        {
            WebId = webId, Origin = Origin.Decode(originText), ExportedAt = DateTime.Now.ToString("s"),
            Source = "Revit 내보내기", Note = "좌표는 건물 기준(m): 평면 = 외곽 중심, 높이 = 지면 0.",
        };
        foreach (var w in els.OfType<Wall>().OrderBy(w => w.Id.Value))
        {
            if (w.Location is LocationCurve lc)
            {
                var a = lc.Curve.GetEndPoint(0);
                x.Building.Footprint.Add(new[] { Math.Round(Coords.ToM(a.X), 3), Math.Round(Coords.ToM(a.Y), 3) });
            }
        }
        if (x.Building.Footprint.Count > 0) x.Building.Footprint.Add(x.Building.Footprint[0]);
        foreach (var e in els.OfType<FamilyInstance>())
        {
            var id = SharedParams.Text(e, SharedParams.NodeId);
            if (id == null) { Log.Warn($"노드ID 없는 요소 {e.Id} 건너뜀"); continue; }
            var entry = SharedParams.Text(e, SharedParams.Entry) ?? "none";
            var storage = SharedParams.Bool(e, SharedParams.Storage) ?? false;
            var n = new Node
            {
                Id = id, Kind = SharedParams.Text(e, SharedParams.Kind), Storage = storage ? true : null,
                Next = SharedParams.Text(e, SharedParams.Next), Entry = entry,
                Assumed = (SharedParams.Text(e, SharedParams.Assumed) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            };
            if (entry == "surface")
            {
                n.SillM = SharedParams.LenM(e, SharedParams.Sill);
                n.WidthM = SharedParams.LenM(e, SharedParams.Width);
                if (SharedParams.Bool(e, SharedParams.HasBarrier) == true) n.BarrierM = SharedParams.LenM(e, SharedParams.BarrierH);
            }
            if (entry == "sewer")
            {
                var cv = SharedParams.Text(e, SharedParams.CheckValve);
                n.CheckValve = cv == "있음" ? true : cv == "없음" ? false : null;
                n.DrainCdaM2 = SharedParams.Num(e, SharedParams.DrainCda);
            }
            if (storage)
            {
                n.AreaM2 = SharedParams.AreaM2(e, SharedParams.Area);
                n.FloorM = SharedParams.LenM(e, SharedParams.FloorZ);
                n.HeightM = SharedParams.LenM(e, SharedParams.SpillH);
                if (SharedParams.Bool(e, SharedParams.Occupied) == true) n.Occupied = true;
            }
            if (e.Location is LocationPoint lp)
                n.Position = new Pos { X = Math.Round(Coords.ToM(lp.Point.X), 3), Y = Math.Round(Coords.ToM(lp.Point.Y), 3) };
            n.Assumed?.Remove("position");                    // Revit에서 놓은 위치는 사람이 확인한 위치
            x.Nodes.Add(n);
        }
        var auto = els.FirstOrDefault(e => SharedParams.Bool(e, SharedParams.FlAuto) == true);
        if (auto != null)                                    // 테스트용 자동 생성 건물: 웹에 '테스트'로 표시 (AI 판정 전이라 시나리오 B는 비어 있음)
            x.Scenario = new System.Text.Json.Nodes.JsonObject
            {
                ["is_test"] = true,
                ["test_meta"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = SharedParams.Text(auto, SharedParams.FlAutoType), ["seed"] = SharedParams.Text(auto, SharedParams.FlAutoSeed),
                },
                ["source"] = "Revit 반지하 자동 생성(테스트) — 실제 건물 구조 아님",
            };
        var sb = ScenarioFromParams.Build(els[0].Document, webId);    // AI 판정·관리자 수정 결과 (FL_ 매개변수)
        if (sb != null)
        {
            x.Scenario ??= new System.Text.Json.Nodes.JsonObject { ["source"] = "Revit 내보내기 (AI 판정·관리자 검토)" };
            x.Scenario["scenario_b"] = sb;
            x.Scenario["reviewed"] = els.OfType<Wall>().Any(w => SharedParams.Bool(w, "FL_관리자검토완료") == true);
        }
        Check(x);
        return x;
    }

    /// <summary>엔진 규칙 일부를 미리 검사 (전체 검사는 웹 ingest가 indoor.build로 다시 함).</summary>
    static void Check(ExchangeDoc x)
    {
        var ids = x.Nodes.Select(n => n.Id).ToList();
        var dup = ids.GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dup.Count > 0) throw new InvalidDataException($"노드ID 중복: {string.Join(", ", dup)}");
        foreach (var n in x.Nodes.Where(n => n.Next != null && !ids.Contains(n.Next)))
            throw new InvalidDataException($"{n.Id}: 연결대상ID {n.Next} 인 노드가 없음");
        if (!x.Nodes.Any(n => n.IsStorage)) throw new InvalidDataException("저류공간여부 = 예 인 노드가 하나도 없음");
    }
}
