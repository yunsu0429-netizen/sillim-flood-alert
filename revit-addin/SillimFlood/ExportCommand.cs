using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>내보내기 (Revit → 웹): 가져오기로 만든 요소(Comments = WebImport, 웹_ID 있음)의 현재 속성·위치를 읽어
/// 건물마다 판정 서버로 바로 보낸다 — ① 교환 파일 내용 → spaces.json·scenarios.json 그 건물 항목 통째 교체(웹 판정 반영),
/// ② 모델(형상 + 요소 정보) → 웹 3D 뷰어. 파일 저장 창은 없고, 같은 내용을 %APPDATA%\SillimFlood\exports에 사본으로 남긴다
/// (서버가 꺼져 있을 때 나중에 올리는 용도).</summary>
[Transaction(TransactionMode.ReadOnly)]
public class ExportCommand : IExternalCommand
{
    public static string BackupDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "exports");

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("내보내기 시작");
        try
        {
            var doc = data.Application.ActiveUIDocument?.Document ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            if (FamilyFactory.UpgradeHosted(doc) > 0) Log.Info("내보내기 전 창·문 패밀리 형상 갱신");   // 예전 판(형상·구멍 어긋남) — 웹 뷰어에도 고친 형상이 가도록
            ShowReport(ExportAll(doc));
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

    public sealed record Report(string Text, List<(string WebId, string Jibun)> Buildings, bool Applied);

    /// <summary>건물마다 판정 서버로 바로 보낸다 (대시보드의 '웹으로 내보내기'도 이것). 서버가 꺼져 있으면 사본만 남기고 안내.</summary>
    public static Report ExportAll(Document doc)
    {
        Coords.SelfTest();
        var tagged = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => SharedParams.Comments(e) == SharedParams.TagValue && SharedParams.Text(e, SharedParams.WebId) != null)
            .ToList();
        if (tagged.Count == 0) throw new InvalidOperationException("웹_ID가 있는 요소가 없음 — 먼저 '가져오기'를 실행하세요");
        var groups = tagged.GroupBy(e => SharedParams.Text(e, SharedParams.WebId)!).ToList();
        Log.Info($"웹_ID {groups.Count}개 건물, 요소 {tagged.Count}개");
        Directory.CreateDirectory(BackupDir);
        var lines = new List<string>();
        var done = new List<(string, string)>();
        bool allOk = true;
        foreach (var g in groups)
        {
            var x = Build(g.Key, g.ToList());
            var model = ModelExport.Build(doc, g.Key);
            var xp = Path.Combine(BackupDir, $"{g.Key}.from_revit.json");
            var mp = Path.Combine(BackupDir, $"{g.Key}.model.json");
            x.Save(xp);
            File.WriteAllText(mp, model.ToJsonString());
            var (okData, msgData) = Server.Post("/api/revit/ingest", x.ToJson());
            var (okModel, msgModel) = Server.Post("/api/revit/model", model.ToJsonString());
            allOk &= okData && okModel;
            var name = x.Jibun is { Length: > 0 } j ? $"신림동 {j}" : g.Key;
            lines.Add($"■ {name}  (노드 {x.Nodes.Count}개 · 모델 요소 {model["elements"]!.AsArray().Count}개)\n" +
                      $"   웹 판정 반영: {(okData ? "완료 (웹이 20초 안에 다시 판정)" : msgData)}\n" +
                      $"   웹 3D 뷰어: {(okModel ? "완료" : msgModel)}");
            Log.Info($"내보냄 {g.Key}: 노드 {x.Nodes.Count}, 모델 요소 {model["elements"]!.AsArray().Count} — 판정 {okData} {msgData} / 뷰어 {okModel} {msgModel} (사본 {xp})");
            if (okModel) done.Add((g.Key, x.Jibun ?? ""));
        }
        var tail = allOk ? "" :
            $"\n\n판정 서버({AnalyzeCommand.Server})가 꺼져 있거나 거부했습니다. 사본: {BackupDir}\n" +
            "서버를 켠 뒤 다시 내보내면 됩니다.";
        return new Report(string.Join("\n\n", lines) + tail + "\n\n로그: " + Log.FilePath, done, allOk);
    }

    /// <summary>결과 창: 웹에 반영된 건물이 있으면 [웹에서 3D 모델 보기]로 바로 연다.</summary>
    public static void ShowReport(Report r)
    {
        var td = new TaskDialog("침수위험 — 내보내기 (Revit → 웹)")
        {
            MainInstruction = r.Applied ? "웹에 반영했습니다" : "일부를 웹에 반영하지 못했습니다",
            MainContent = r.Text,
        };
        foreach (var (b, k) in r.Buildings.Take(3).Select((b, i) => (b, (TaskDialogCommandLinkId)(i + 1001))))
            td.AddCommandLink(k, $"웹에서 3D 모델 보기 — {(b.Jibun != "" ? "신림동 " + b.Jibun : b.WebId)}");
        td.CommonButtons = TaskDialogCommonButtons.Close;
        var res = td.Show();
        int i = (int)res - 1001;
        if (i >= 0 && i < r.Buildings.Count) Server.OpenViewer(r.Buildings[i].WebId);
    }

    static ExchangeDoc Build(string webId, List<Element> els)
    {
        var originText = els.Select(e => SharedParams.Text(e, SharedParams.OriginP)).FirstOrDefault(s => s != null)
                         ?? throw new InvalidOperationException($"{webId}: 원점 매개변수 없음 (가져오기로 만든 요소가 아님)");
        var x = new ExchangeDoc
        {
            WebId = webId, Origin = Origin.Decode(originText), ExportedAt = DateTime.Now.ToString("s"),
            Jibun = els.OfType<Wall>().Select(w => SharedParams.Text(w, SharedParams.Jibun)).FirstOrDefault(s => s != null),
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
        // 예전 방식으로 가져온 프로젝트의 공간망 상자(일반 모델) — 창·문은 아래 Openings에서 따로
        foreach (var e in els.OfType<FamilyInstance>().Where(fi => fi.Category?.BuiltInCategory is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows)))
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
                // 벽에 호스트된 창·문은 실제 놓인 높이·유형 폭 (Revit에서 옮기거나 바꾸면 그대로 반영), 예전 상자는 매개변수
                n.SillM = ImportCommand.HostedSillM(e) ?? SharedParams.LenM(e, SharedParams.Sill);
                n.WidthM = ImportCommand.HostedWidthM(e) ?? SharedParams.LenM(e, SharedParams.Width);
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
        var stored = els.OfType<Wall>().Select(w => SharedParams.Text(w, SharedParams.NodesJson)).FirstOrDefault(s => s != null);
        foreach (var n in ExchangeDoc.NodesFromJson(stored).Where(n => x.Nodes.All(m => m.Id != n.Id)))
            x.Nodes.Add(n);                                   // 형상 없는 공간망 노드: 가져온 값 그대로
        var placed = Openings.Placed(els[0].Document, webId);
        x.Nodes = Openings.Merge(x.Nodes, placed);            // 직접 놓은 창·문이 있으면 웹의 창·출입구 입력을 대신함
        if (placed.Count > 0) x.Source = $"Revit 내보내기 (직접 놓은 창·문 {placed.Count}개)";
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
