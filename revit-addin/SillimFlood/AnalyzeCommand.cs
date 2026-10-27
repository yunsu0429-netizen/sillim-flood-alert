using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>AI 판정 (개발_프롬프트 Phase 3): ① 코드가 사실 추출 → ② 로컬 판정 서버(Claude 해석 + 코드 계산·검증, src/revit/ai_judge.py)
/// → ④ FL_ 매개변수 기록 (Transaction 하나, Ctrl+Z로 되돌림). FL_관리자확정 = 예 인 객체는 덮어쓰지 않는다.
/// 자동 생성 표시(FL_자동생성*)·Comments·유형 이름·정답 파일은 보내지 않는다. API 키는 판정 서버에만 있다.</summary>
[Transaction(TransactionMode.Manual)]
public class AnalyzeCommand : IExternalCommand
{
    public const string Server = "http://localhost:5173";
    public const string MarkerTag = "SFMarker";            // Comments 꼬리표: AI 판정이 놓은 FL_연결 표시 객체
    internal const string MarkerFamily = "SF_FL_연결";

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("AI 판정 시작");
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var ids = GenerateCommand.TargetWebIds(uidoc);
            TaskDialog.Show("침수위험 — AI 판정", Run(uidoc.Document, ids));
            if (ids.Count == 1) DashboardForm.Open(data.Application, ids[0]);   // 판정이 끝나면 대시보드
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("AI 판정 실패", ex);
            Dialogs.ShowException("AI 판정 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    /// <summary>건물들을 차례로 판정하고 요약 문장을 돌려준다 (대시보드의 'AI 재판정'도 이것을 부른다).</summary>
    public static string Run(Document doc, IEnumerable<string> webIds)
    {
        {
            var lines = new List<string>();
            foreach (var webId in webIds)
            {
                ViewPlan? view;
                using (var t = new Transaction(doc, "침수위험: AI 판정 준비"))   // 문 열림 확인용 뷰·매개변수 (판정 기록과 따로)
                {
                    t.Start();
                    SharedParams.EnsureScenario(doc);
                    var ground = Levels.Ensure(doc, "SF 지면", 0);
                    var doorZ = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType()
                        .Select(d => d.get_BoundingBox(null)).Where(b => b != null).Select(b => Coords.ToM(b!.Min.Z)).DefaultIfEmpty(-1.9).Min();
                    view = GenerateCommand.CheckView(doc, ground, Math.Min(doorZ, -0.5));
                    t.Commit();
                }
                var facts = FactExtractor.Extract(doc, webId, view);
                Log.Info($"사실 추출 {webId}: 바닥 {facts["floors"]!.AsArray().Count}, 벽 {facts["walls"]!.AsArray().Count}, 문 {facts["doors"]!.AsArray().Count}, 개구부 {facts["openings"]!.AsArray().Count}");
                var res = Post(facts);
                var saved = SaveResult(webId, facts, res);
                lines.Add(Apply(doc, webId, res) + $"\n결과 파일: {saved}");
            }
            return string.Join("\n\n", lines) + "\n\n로그: " + Log.FilePath;
        }
    }

    static JsonElement Post(JsonObject facts)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        HttpResponseMessage r;
        try
        {
            r = http.PostAsync($"{Server}/api/revit/analyze", new StringContent(facts.ToJsonString(), Encoding.UTF8, "application/json"))
                .GetAwaiter().GetResult();
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"판정 서버({Server})에 연결하지 못함 — 서버를 켜 주세요. ({ex.Message})");
        }
        var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"판정 서버 오류 {(int)r.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    static string SaveResult(string webId, JsonObject facts, JsonElement res)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "ai");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{webId}_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var o = new JsonObject { ["facts"] = JsonNode.Parse(facts.ToJsonString()), ["result"] = JsonNode.Parse(res.GetRawText()) };
        File.WriteAllText(path, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Copy(path, Path.Combine(dir, $"{webId}_latest.json"), true);       // 대시보드(Phase 4)가 읽음
        return path;
    }

    /// <summary>④ 기록: 객체별 FL_ 값, 연결 표시 객체, 건물 대표 객체(외곽 벽)의 분석 정보.</summary>
    static string Apply(Document doc, string webId, JsonElement res)
    {
        var markers = res.GetProperty("markers").EnumerateArray().ToList();
        Family? fam = null;
        if (markers.Count > 0)                                   // 패밀리 읽기는 트랜잭션 밖에서 (Revit 2027)
            fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name == MarkerFamily)
                  ?? FamilyFactory.CreateAndLoad(doc, FamilyFactory.FindTemplate(doc.Application), MarkerFamily, 0.3, 0.3, 0.3);
        int written = 0, skipped = 0, placed = 0;
        using var t = new Transaction(doc, "침수위험: AI 판정 기록");
        t.Start();
        foreach (var kv in res.GetProperty("writes").EnumerateObject())
        {
            var e = doc.GetElement(new ElementId(long.Parse(kv.Name)));
            if (e == null) continue;
            if (SharedParams.Bool(e, SharedParams.FlLocked) == true) { skipped++; continue; }
            foreach (var p in kv.Value.EnumerateObject())
                if (SharedParams.SetFl(e, p.Name, p.Value)) written++;
        }
        var tag = $"{MarkerTag}:{webId}";                        // 이전 표시 객체는 지우고 다시 (관리자확정 표시 객체는 남김)
        var old = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => SharedParams.Comments(e) == tag && SharedParams.Bool(e, SharedParams.FlLocked) != true).Select(e => e.Id).ToList();
        if (old.Count > 0) doc.Delete(old);
        if (fam != null)
        {
            var sym = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First());
            if (!sym.IsActive) sym.Activate();
            var ground = Levels.Ensure(doc, "SF 지면", 0);
            foreach (var m in markers)
            {
                var xy = m.GetProperty("xy");
                var inst = doc.Create.NewFamilyInstance(Coords.Local(xy[0].GetDouble(), xy[1].GetDouble()), sym, ground, StructuralType.NonStructural);
                inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)?.Set(Coords.M(m.GetProperty("z").GetDouble()));
                SharedParams.Tag(inst, tag);
                foreach (var p in m.GetProperty("params").EnumerateObject()) SharedParams.SetFl(inst, p.Name, p.Value);
                placed++;
            }
        }
        var sb = res.GetProperty("scenario_b");
        foreach (var w in GenerateCommand.BuildingWalls(doc, webId))
        {
            SharedParams.SetText(w, "FL_AI분석일시", res.GetProperty("analyzed_at").GetString());
            SharedParams.SetText(w, "FL_AI분석모델", res.GetProperty("model").GetString());
            SharedParams.SetBool(w, "FL_시나리오B_대상", sb.GetProperty("nodes").GetArrayLength() > 0);
            var o = SharedParams.Text(w, SharedParams.OriginP);
            if (o != null && Origin.Decode(o).GlM is double gl) SharedParams.SetLenM(w, "FL_기준지표면표고_m", gl);
        }
        t.Commit();
        var errs = res.GetProperty("errors").EnumerateArray().Select(x => x.GetString()).ToList();
        var warns = res.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).ToList();
        var s = $"건물 {webId}: 노드 {sb.GetProperty("nodes").GetArrayLength()} · 연결 {sb.GetProperty("links").GetArrayLength()} · " +
                $"판정 대상 문 {sb.GetProperty("doors").GetArrayLength()} (모델 {res.GetProperty("model").GetString()})\n" +
                $"매개변수 {written}개 기록, 관리자확정으로 건너뜀 {skipped}개, 연결 표시 객체 {placed}개" +
                (errs.Count > 0 ? "\n오류: " + string.Join(" / ", errs) : "") + (warns.Count > 0 ? "\n경고: " + string.Join(" / ", warns) : "");
        if (res.TryGetProperty("grading", out var g))
            s += "\n[정답 비교] " + g.GetRawText().Replace("\r", "").Replace("\n", " ");
        Log.Info("AI 판정 기록 " + s.Replace('\n', ' '));
        return s;
    }
}

/// <summary>① 사실 추출 (코드): 건물 외곽 주변 바닥·벽·문·개구부·계단의 기하. 좌표 = 건물 기준 m (가져오기 원점).
/// 넣지 않는 것: Comments, FL_ 매개변수, 유형 이름(테스트 표시가 들어 있을 수 있음), 정답.</summary>
public static class FactExtractor
{
    public static JsonObject Extract(Document doc, string webId, ViewPlan? view)
    {
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        var outline = walls.Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0)).Select(p => Pt(p)).ToList();
        var bbs = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        double pad = Coords.M(4.5);
        double x0 = bbs.Min(b => b!.Min.X) - pad, x1 = bbs.Max(b => b!.Max.X) + pad, y0 = bbs.Min(b => b!.Min.Y) - pad, y1 = bbs.Max(b => b!.Max.Y) + pad;
        bool Near(Element e) => e.get_BoundingBox(null) is { } b && b.Max.X > x0 && b.Min.X < x1 && b.Max.Y > y0 && b.Min.Y < y1;
        IEnumerable<Element> Of(BuiltInCategory c) =>
            new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType().Where(Near);

        var floors = new JsonArray();
        foreach (var f in Of(BuiltInCategory.OST_Floors).OfType<Floor>())
        {
            var face = HostObjectUtils.GetTopFaces(f).Select(r => f.GetGeometryObjectFromReference(r) as Face).OfType<Face>()
                .OrderByDescending(x => x.Area).FirstOrDefault();
            if (face == null) continue;
            var loop = face.GetEdgesAsCurveLoops().OrderByDescending(l => l.GetExactLength()).First();
            var pts = loop.Select(c => c.GetEndPoint(0)).ToList();
            double zmin = pts.Min(p => p.Z), zmax = pts.Max(p => p.Z);
            var o = new JsonObject
            {
                ["id"] = Id(f), ["polygon"] = new JsonArray(pts.Select(p => (JsonNode)Pt(p)).ToArray()),
                ["top_z_min"] = R(Coords.ToM(zmin)), ["top_z_max"] = R(Coords.ToM(zmax)),
                ["thickness_m"] = R(Coords.ToM(f.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)?.AsDouble() ?? 0)),
            };
            if (zmax - zmin > Coords.M(0.05))
            {
                XYZ Avg(IEnumerable<XYZ> q) { var l = q.ToList(); return new XYZ(l.Average(p => p.X), l.Average(p => p.Y), l.Average(p => p.Z)); }
                var lo = Avg(pts.Where(p => p.Z <= zmin + Coords.M(0.01)));
                var hi = Avg(pts.Where(p => p.Z >= zmax - Coords.M(0.01)));
                o["slope_low"] = new JsonArray(R(Coords.ToM(lo.X)), R(Coords.ToM(lo.Y)), R(Coords.ToM(lo.Z)));
                o["slope_high"] = new JsonArray(R(Coords.ToM(hi.X)), R(Coords.ToM(hi.Y)), R(Coords.ToM(hi.Z)));
            }
            floors.Add(o);
        }
        var wallArr = new JsonArray();
        foreach (var w in Of(BuiltInCategory.OST_Walls).OfType<Wall>())
        {
            if (w.Location is not LocationCurve lc) continue;
            var b = w.get_BoundingBox(null)!;
            wallArr.Add(new JsonObject
            {
                ["id"] = Id(w), ["p0"] = Pt(lc.Curve.GetEndPoint(0)), ["p1"] = Pt(lc.Curve.GetEndPoint(1)),
                ["thickness_m"] = R(Coords.ToM(w.Width)), ["base_z"] = R(Coords.ToM(b.Min.Z)), ["top_z"] = R(Coords.ToM(b.Max.Z)),
                ["is_building_outline"] = SharedParams.Comments(w) == SharedParams.TagValue,
            });
        }
        var doors = new JsonArray();
        foreach (var d in Of(BuiltInCategory.OST_Doors).OfType<FamilyInstance>())
        {
            if (d.Location is not LocationPoint lp) continue;
            if (SharedParams.Comments(d) == SharedParams.TagValue) continue;   // 가져온 출입구 문 = 웹 자료 표지 (지하 구조는 실제·자동 생성 모델에서 읽음)
            var b = d.get_BoundingBox(null)!;
            var wp = d.Symbol.get_Parameter(BuiltInParameter.DOOR_WIDTH) ?? d.Symbol.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM);
            int side = GenerateCommand.SwingSide(d, view, out bool measured);
            var f = d.FacingOrientation;
            doors.Add(new JsonObject
            {
                ["id"] = Id(d), ["host_wall"] = d.Host == null ? null : Id(d.Host), ["xy"] = Pt(lp.Point),
                ["sill_z"] = R(Coords.ToM(b.Min.Z)), ["height_m"] = R(Coords.ToM(b.Max.Z - b.Min.Z)),
                ["width_m"] = wp == null ? null : R(Coords.ToM(wp.AsDouble())), ["family"] = d.Symbol.Family.Name,
                ["facing"] = new JsonArray(R(f.X), R(f.Y)),
                ["opens_toward"] = measured ? new JsonArray(R(f.X * side), R(f.Y * side)) : null,
            });
        }
        var openings = new JsonArray();
        foreach (var op in new FilteredElementCollector(doc).OfClass(typeof(Opening)).Cast<Opening>().Where(Near))
        {
            if (!op.IsRectBoundary || op.Host is not Wall) continue;
            var r = op.BoundaryRect;
            openings.Add(new JsonObject
            {
                ["id"] = Id(op), ["host_wall"] = Id(op.Host), ["p0"] = Pt(r[0]), ["p1"] = Pt(r[1]),
                ["bottom_z"] = R(Coords.ToM(Math.Min(r[0].Z, r[1].Z))), ["top_z"] = R(Coords.ToM(Math.Max(r[0].Z, r[1].Z))),
            });
        }
        var stairs = new JsonArray();
        foreach (var s in Of(BuiltInCategory.OST_Stairs))
        {
            var b = s.get_BoundingBox(null)!;
            stairs.Add(new JsonObject
            {
                ["id"] = Id(s), ["bbox_min"] = new JsonArray(R(Coords.ToM(b.Min.X)), R(Coords.ToM(b.Min.Y)), R(Coords.ToM(b.Min.Z))),
                ["bbox_max"] = new JsonArray(R(Coords.ToM(b.Max.X)), R(Coords.ToM(b.Max.Y)), R(Coords.ToM(b.Max.Z))),
            });
        }
        return new JsonObject
        {
            ["schema"] = "sillim-flood-facts/1", ["web_id"] = webId, ["units"] = "m",
            ["note"] = "좌표는 건물 기준 m (평면 원점 = 건물 외곽 중심, 높이 0 = 기준면 = 건물 지반고)",
            ["building_outline"] = new JsonArray(outline.Select(p => (JsonNode)p).ToArray()),
            ["floors"] = floors, ["walls"] = wallArr, ["doors"] = doors, ["openings"] = openings, ["stairs"] = stairs,
        };
    }

    static string Id(Element e) => e.Id.Value.ToString();
    static double R(double v) => Math.Round(v, 3);
    static JsonArray Pt(XYZ p) => new(R(Coords.ToM(p.X)), R(Coords.ToM(p.Y)));
}

/// <summary>내보내기용: 건물 주변 객체의 FL_ 매개변수 → scenario_b (docs/scenario_contract.md 모양). 관리자가 Revit에서 고친 값이 그대로 웹으로 간다.</summary>
public static class ScenarioFromParams
{
    public static JsonObject? Build(Document doc, string webId)
    {
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        var bbs = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bbs.Count == 0) return null;
        double pad = Coords.M(4.5);
        double x0 = bbs.Min(b => b!.Min.X) - pad, x1 = bbs.Max(b => b!.Max.X) + pad, y0 = bbs.Min(b => b!.Min.Y) - pad, y1 = bbs.Max(b => b!.Max.Y) + pad;
        var els = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => e.get_BoundingBox(null) is { } b && b.Max.X > x0 && b.Min.X < x1 && b.Max.Y > y0 && b.Min.Y < y1).ToList();
        string? T(Element e, string n) => SharedParams.Text(e, n);
        double? L(Element e, string n) => SharedParams.LenM(e, n);
        double? A(Element e, string n) => SharedParams.AreaM2(e, n);
        var nodes = new JsonArray();
        foreach (var g in els.Where(e => T(e, "FL_객체역할") == "저류노드" && T(e, "FL_노드ID") != null).GroupBy(e => T(e, "FL_노드ID")!).OrderBy(g => g.Key))
        {
            var e = g.First();
            nodes.Add(new JsonObject
            {
                ["id"] = g.Key, ["name"] = T(e, "FL_노드명") ?? "", ["floor_elev_m"] = L(e, "FL_바닥표고_m"),
                ["area_effective_m2"] = A(e, "FL_유효면적_m2"), ["area_rain_exposed_m2"] = A(e, "FL_강우노출면적_m2") ?? 0,
            });
        }
        var links = new JsonArray();
        foreach (var g in els.Where(e => T(e, "FL_연결ID") != null).GroupBy(e => T(e, "FL_연결ID")!).OrderBy(g => g.Key))
        {
            var e = g.First();
            var o = new JsonObject
            {
                ["id"] = g.Key, ["type"] = T(e, "FL_연결유형"), ["from"] = T(e, "FL_상류노드ID"), ["to"] = T(e, "FL_하류노드ID"),
                ["width_m"] = L(e, "FL_폭B_m"), ["crest_elev_m"] = L(e, "FL_턱상단표고_m"),
            };
            if (T(e, "FL_연결유형") == "계단")
            {
                o["top_elev_m"] = L(e, "FL_상단표고_m"); o["bottom_elev_m"] = L(e, "FL_하단표고_m");
                o["plan_area_m2"] = A(e, "FL_계단투영면적_m2") ?? 0; o["area_rain_exposed_m2"] = A(e, "FL_강우노출면적_m2") ?? 0;
            }
            if (T(e, "FL_유입구문유무") is string door) o["inlet_door"] = door;
            if (g.Max(x => L(x, "FL_차수판높이_m") ?? 0) is > 0 and var bar) o["barrier_m"] = bar;     // 「차수판 설계」가 놓은 차수판
            links.Add(o);
        }
        var doors = new JsonArray();
        foreach (var e in els.Where(e => SharedParams.Bool(e, "FL_판정대상") == true && T(e, "FL_문ID") != null).OrderBy(e => T(e, "FL_문ID")))
            doors.Add(new JsonObject
            {
                ["id"] = T(e, "FL_문ID"), ["unit"] = T(e, "FL_세대명") ?? "", ["node"] = T(e, "FL_문앞노드ID"),
                ["swing"] = T(e, "FL_열림방향") ?? "미상", ["block_depth_m"] = L(e, "FL_막힘기준수심_m"),
            });
        if (nodes.Count == 0 && links.Count == 0 && doors.Count == 0) return null;
        return new JsonObject { ["nodes"] = nodes, ["links"] = links, ["doors"] = doors };
    }
}
