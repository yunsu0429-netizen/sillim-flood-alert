using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SillimFlood;

/// <summary>차수판 설계 1차: 판정 서버(src/engine/barrier_plan.py)가 유입구마다 '설계 수위 + 여유고'보다 높은 차수판 높이를 계산하고,
/// 관리자가 확인 창에서 고른 것만 Revit에 놓는다.
///   ① 지금 모델을 웹에 내보냄 (최신 창·문·AI 판정으로 계산하게) → ② 계획 요청 → ③ 확인 창 → ④ 배치·매개변수 기록 → ⑤ 다시 내보냄 (웹 재판정)
///   배치 위치: 시나리오 A 개구부 = 그 창·문 바깥 면 앞 (아래끝 = 문턱), 시나리오 B 유입구 = 연결 표시 객체 또는 계단 경사 바닥의 높은 끝
///   기록: 창·문 '차수판여부·차수판높이', 유입구 연결 요소 'FL_차수판높이_m', 차수판 객체 Comments = SFBarrier:웹_ID
/// 높이는 서버 계산값만 쓴다 (AI가 정하지 않음). 다시 실행하면 이 건물의 이전 차수판을 지우고 새로 놓는다.</summary>
[Transaction(TransactionMode.Manual)]
public class BarrierCommand : IExternalCommand
{
    public const string Tag = "SFBarrier";
    const double DepthM = 0.06, SideM = 0.10, GapM = 0.05;    // 차수판 두께, 개구부 양옆 여유, 벽 바깥 면과의 간격

    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        Log.Info("차수판 설계 시작");
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var webIds = GenerateCommand.TargetWebIds(uidoc);
            if (webIds.Count != 1) throw new InvalidOperationException("건물 하나의 외곽 벽을 선택한 뒤 다시 누르세요");
            return RunFor(uidoc, webIds[0]) ? Result.Succeeded : Result.Cancelled;
        }
        catch (Exception ex)
        {
            Log.Error("차수판 설계 실패", ex);
            Dialogs.ShowException("차수판 설계 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }

    /// <summary>건물 1동 차수판 설계 (대시보드에서도 부름): 내보내기 → 계획 → 확인 창 → 배치 → 다시 내보내기. 취소면 false.</summary>
    internal static bool RunFor(UIDocument uidoc, string webId)
    {
        var doc = uidoc.Document;
        {
            var rep = ExportCommand.ExportAll(doc);                          // ① 최신 모델로 계산하게
            if (!rep.Applied) throw new InvalidOperationException("판정 서버에 모델을 보내지 못함 — 서버를 켜 주세요.\n" + rep.Text);
            var plan = Request(webId);                                       // ②
            var items = plan["items"]!.AsArray().Select(x => x!.AsObject()).ToList();
            var chosen = Ask(plan, items);                                   // ③
            if (chosen == null) return false;
            var (placed, skipped) = Place(doc, uidoc, webId, chosen);        // ④
            var rep2 = ExportCommand.ExportAll(doc);                         // ⑤ 웹 재판정
            var msg = $"차수판 {placed}개를 놓았습니다." + (skipped.Count > 0 ? "\n\n놓지 못한 곳:\n- " + string.Join("\n- ", skipped) : "") +
                      "\n\n" + string.Join("\n", plan["summary"]!.AsArray().Select(s => s!.GetValue<string>())) +
                      $"\n\n웹 반영: {(rep2.Applied ? "완료 (20초 안에 다시 판정)" : "실패 — 서버 확인")}";
            ExportCommand.ShowReport(rep2 with { Text = msg });
            return true;
        }
    }

    internal static JsonObject Request(string webId)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        HttpResponseMessage r;
        try
        {
            r = http.PostAsync($"{AnalyzeCommand.Server}/api/revit/barrier-plan",
                new StringContent(new JsonObject { ["web_id"] = webId }.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"판정 서버({AnalyzeCommand.Server})에 연결하지 못함 — 서버를 켜 주세요. ({ex.Message})");
        }
        var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"판정 서버 오류 {(int)r.StatusCode}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    static string F(JsonNode? n) => n == null ? "-" : $"{n.GetValue<double>():0.00}";

    /// <summary>확인 창: 위치별 계획 표 (설치·최대 높이 초과는 기본 선택). 고른 항목만 돌려준다. 취소면 null.</summary>
    static List<JsonObject>? Ask(JsonObject plan, List<JsonObject> items)
    {
        var d = plan["design"]!.AsObject();
        using var f = new WinForms.Form
        {
            Text = "침수위험 — 차수판 설계 (1차: 설계 수위보다 높게)", Width = 1080, Height = 560,
            StartPosition = WinForms.FormStartPosition.CenterScreen, AutoScaleMode = WinForms.AutoScaleMode.Dpi,
            Font = new Drawing.Font("맑은 고딕", 9f), MinimumSize = new Drawing.Size(800, 400),
        };
        var head = new WinForms.Label
        {
            Dock = WinForms.DockStyle.Top, AutoSize = true, Padding = new WinForms.Padding(8),
            Text = $"설계 강우 {d["storm"]} · 최고 수위 {F(d["peak_depth_m"])} m ({d["peak_at"]}) · 여유고 {F(d["freeboard_m"])} m · " +
                   $"최대 높이: 대피로 {F(d["max_egress_m"])} m / 창문 {F(d["max_window_m"])} m (임시값)\n" +
                   string.Join("\n", plan["summary"]!.AsArray().Select(s => "· " + s!.GetValue<string>())),
        };
        var grid = new WinForms.DataGridView
        {
            Dock = WinForms.DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = WinForms.DataGridViewAutoSizeColumnsMode.AllCells, SelectionMode = WinForms.DataGridViewSelectionMode.FullRowSelect,
        };
        grid.Columns.Add(new WinForms.DataGridViewCheckBoxColumn { Name = "배치", HeaderText = "배치" });
        foreach (var c in new[] { "구분", "ID", "위치", "턱·문턱 (m)", "필요 (m)", "놓을 높이 (m)", "상태", "폭 (m)", "물높이 (m)", "설치 방식", "대피로", "설치 주체" })
            grid.Columns.Add(c, c);
        foreach (var it in items)
        {
            var st = it["status"]!.GetValue<string>();
            int k = grid.Rows.Add(st is "설치" or "최대 높이 초과", it["category"]!.GetValue<string>() == "A" ? "A 개구부" : "B 유입구",
                it["id"]!.GetValue<string>(), it["kind_ko"]!.GetValue<string>(), F(it["crest_m"]), F(it["required_m"]), F(it["plan_m"]), st,
                F(it["width_m"]), F(it["water_on_barrier_m"]), it["mount"]!.GetValue<string>(), it["egress"]!.GetValue<bool>() ? "예" : "아니오",
                it["owner"]!.GetValue<string>());
            var row = grid.Rows[k];
            row.Tag = it;
            if (st is "불필요" or "기존 차수판으로 충분") { row.Cells["배치"].Value = false; row.Cells["배치"].ReadOnly = true; row.DefaultCellStyle.ForeColor = Drawing.Color.Gray; }
            if (st == "최대 높이 초과") row.DefaultCellStyle.BackColor = Drawing.Color.FromArgb(253, 236, 220);
        }
        foreach (WinForms.DataGridViewColumn c in grid.Columns) c.ReadOnly = c.Name != "배치";
        var bar = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Bottom, AutoSize = true, FlowDirection = WinForms.FlowDirection.RightToLeft, Padding = new WinForms.Padding(6) };
        var ok = new WinForms.Button { Text = "선택한 곳에 배치", AutoSize = true, DialogResult = WinForms.DialogResult.OK };
        var cancel = new WinForms.Button { Text = "취소", AutoSize = true, DialogResult = WinForms.DialogResult.Cancel };
        bar.Controls.AddRange(new WinForms.Control[] { cancel, ok });
        f.Controls.Add(grid);
        f.Controls.Add(head);
        f.Controls.Add(bar);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        if (f.ShowDialog() != WinForms.DialogResult.OK) return null;
        grid.EndEdit();
        return grid.Rows.Cast<WinForms.DataGridViewRow>().Where(r => r.Cells["배치"].Value is true).Select(r => (JsonObject)r.Tag!).ToList();
    }

    /// <summary>놓을 자리: 중심(바닥 높이 포함, 내부 단위), 벽 방향(가로 방향 단위 벡터), 폭(m). 못 찾으면 null + 이유.</summary>
    record Spot(XYZ Base, XYZ Dir, double WidthM, Element? Source);

    static (int placed, List<string> skipped) Place(Document doc, UIDocument uidoc, string webId, List<JsonObject> chosen)
    {
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        var ring = walls.Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0)).Select(p => (Coords.ToM(p.X), Coords.ToM(p.Y))).ToList();
        var stored = ExchangeDoc.NodesFromJson(walls.Select(w => SharedParams.Text(w, SharedParams.NodesJson)).FirstOrDefault(s => s != null));
        var openings = Openings.Ids(stored, Openings.Placed(doc, webId)).ToDictionary(x => x.Id, x => x.Fi);
        var skipped = new List<string>();
        var spots = new List<(JsonObject It, Spot S, double H)>();
        foreach (var it in chosen)
        {
            var id = it["id"]!.GetValue<string>();
            var h = it["plan_m"]!.GetValue<double>();
            var s = it["category"]!.GetValue<string>() == "A"
                ? (openings.TryGetValue(id, out var fi) ? OpeningSpot(fi, ring) : null)
                : LinkSpot(doc, webId, id, walls, ring, it["crest_m"]!.GetValue<double>(), it["width_m"]?.GetValue<double>());
            if (s == null)
                skipped.Add($"{it["kind_ko"]} {id}: Revit에서 위치를 찾지 못함" +
                            (it["category"]!.GetValue<string>() == "A" ? " — [창·문 배치]로 놓은 창·문이 아님 (웹 입력값)" : " — AI 판정 표시 객체·계단이 없음"));
            else spots.Add((it, s, h));
        }
        // 크기별 패밀리 (패밀리 읽기는 트랜잭션 밖)
        var template = FamilyFactory.FindTemplate(doc.Application);
        var fams = new Dictionary<string, Family>();
        foreach (var (_, s, h) in spots)
        {
            var name = FamName(s.WidthM, h);
            if (fams.ContainsKey(name)) continue;
            fams[name] = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => x.Name == name)
                         ?? FamilyFactory.CreateAndLoad(doc, template, name, s.WidthM, DepthM, h);
        }
        int placed = 0;
        using var t = new Transaction(doc, "침수위험: 차수판 배치");
        t.Start();
        SharedParams.Ensure(doc);
        SharedParams.EnsureScenario(doc);
        ClearPrevious(doc, webId);
        var ground = Levels.Ensure(doc, "SF 지면", 0);
        var tag = $"{Tag}:{webId}";
        var view = uidoc.ActiveView;
        var ogs = new OverrideGraphicSettings().SetProjectionLineColor(new Color(200, 90, 20)).SetSurfaceForegroundPatternColor(new Color(244, 162, 97));
        var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(p => p.GetFillPattern().IsSolidFill);
        if (solid != null) ogs.SetSurfaceForegroundPatternId(solid.Id);
        foreach (var (it, s, h) in spots)
        {
            var sym = (FamilySymbol)doc.GetElement(fams[FamName(s.WidthM, h)].GetFamilySymbolIds().First());
            if (!sym.IsActive) sym.Activate();
            var p0 = new XYZ(s.Base.X, s.Base.Y, ground.Elevation);
            var inst = doc.Create.NewFamilyInstance(p0, sym, ground, StructuralType.NonStructural);
            inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)?.Set(s.Base.Z - ground.Elevation);
            ElementTransformUtils.RotateElement(doc, inst.Id, Line.CreateBound(p0, p0 + XYZ.BasisZ), Math.Atan2(s.Dir.Y, s.Dir.X));
            var id = it["id"]!.GetValue<string>();
            SharedParams.Tag(inst, tag);
            SharedParams.SetText(inst, SharedParams.Kind, $"차수판 · {it["kind_ko"]} {id}");
            SharedParams.SetText(inst, SharedParams.NodeId, id);                       // 다시 실행할 때 원래 값을 지우는 데 씀
            SharedParams.SetText(inst, SharedParams.Next, it["category"]!.GetValue<string>());
            SharedParams.SetText(inst, SharedParams.WebId, webId);
            SharedParams.SetLenM(inst, SharedParams.BarrierH, h);
            SharedParams.SetLenM(inst, "FL_차수판높이_m", h);
            if (it["category"]!.GetValue<string>() == "A" && s.Source != null)
            {
                SharedParams.SetBool(s.Source, SharedParams.HasBarrier, true);
                SharedParams.SetLenM(s.Source, SharedParams.BarrierH, h);
            }
            else
                foreach (var e in LinkElements(doc, id, walls)) SharedParams.SetLenM(e, "FL_차수판높이_m", h);
            try { view?.SetElementOverrides(inst.Id, ogs); } catch (Autodesk.Revit.Exceptions.ArgumentException) { }
            placed++;
            Log.Info($"차수판 {id}: 높이 {h:0.00} m, 폭 {s.WidthM:0.00} m → {inst.Id}");
        }
        t.Commit();
        return (placed, skipped);
    }

    static string FamName(double wM, double hM) => $"SF_차수판_{Math.Round(wM * 1000):0}x{Math.Round(hM * 1000):0}";

    /// <summary>이 건물의 이전 차수판을 지우고, 그때 기록한 창·문·연결의 차수판 값을 되돌린다 (자동 생성 모델 삭제에서도 부름).</summary>
    internal static void ClearPrevious(Document doc, string webId)
    {
        var old = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => SharedParams.Comments(e) == $"{Tag}:{webId}").ToList();
        if (old.Count == 0) return;
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        var stored = ExchangeDoc.NodesFromJson(walls.Select(w => SharedParams.Text(w, SharedParams.NodesJson)).FirstOrDefault(s => s != null));
        var openings = Openings.Ids(stored, Openings.Placed(doc, webId)).ToDictionary(x => x.Id, x => x.Fi);
        foreach (var b in old)
        {
            var id = SharedParams.Text(b, SharedParams.NodeId);
            if (id == null) continue;
            if (SharedParams.Text(b, SharedParams.Next) == "A" && openings.TryGetValue(id, out var fi))
            {
                SharedParams.SetBool(fi, SharedParams.HasBarrier, false);
                SharedParams.SetLenM(fi, SharedParams.BarrierH, 0);
            }
            else
                foreach (var e in LinkElements(doc, id, walls)) SharedParams.SetLenM(e, "FL_차수판높이_m", 0);
        }
        doc.Delete(old.Select(e => e.Id).ToList());
        Log.Info($"이전 차수판 {old.Count}개 지움 ({webId})");
    }

    /// <summary>창·문: 바깥 면 앞, 아래끝 = 실제 문턱, 폭 = 개구부 폭 + 양옆 여유.</summary>
    static Spot? OpeningSpot(FamilyInstance fi, List<(double, double)> ring)
    {
        if (fi.Host is not Wall wall || fi.Location is not LocationPoint lp) return null;
        var dir = ((LocationCurve)wall.Location).Curve is Line ln ? ln.Direction.Normalize() : fi.HandOrientation.Normalize();
        var n = new XYZ(-dir.Y, dir.X, 0);
        if (Geometry2D.Inside(ring, Coords.ToM(lp.Point.X + n.X * Coords.M(0.5)), Coords.ToM(lp.Point.Y + n.Y * Coords.M(0.5)))) n = n.Negate();
        double off = wall.Width / 2 + Coords.M(GapM + DepthM / 2);
        var c = lp.Point + n * off;
        var sill = ImportCommand.HostedSillM(fi) ?? 0;
        var w = (ImportCommand.HostedWidthM(fi) ?? 1.0) + 2 * SideM;
        return new Spot(new XYZ(c.X, c.Y, Coords.M(sill)), dir, w, fi);
    }

    /// <summary>유입구 연결: 계단 경사 바닥이면 높은 끝 모서리, 아니면 연결 표시 객체 위치(가장 가까운 외곽 벽 바깥). 아래끝 = 그 연결의 턱.</summary>
    static Spot? LinkSpot(Document doc, string webId, string linkId, List<Wall> walls, List<(double, double)> ring, double crestM, double? widthM)
    {
        var els = LinkElements(doc, linkId, walls);
        if (els.OfType<Floor>().FirstOrDefault() is { } fl && TopEdge(fl) is var (a, b))
        {
            var dir = (b - a).Normalize();
            var mid = (a + b) / 2;
            return new Spot(new XYZ(mid.X, mid.Y, Coords.M(crestM)), dir, Coords.ToM(a.DistanceTo(b)) + 2 * SideM, fl);
        }
        var mk = els.OfType<FamilyInstance>().FirstOrDefault(e => SharedParams.Comments(e) == $"{AnalyzeCommand.MarkerTag}:{webId}");
        if (mk?.Location is not LocationPoint lp) return null;
        Wall? best = null;
        double bd = double.MaxValue;
        foreach (var w in walls)
        {
            var dd = ((LocationCurve)w.Location).Curve.Distance(new XYZ(lp.Point.X, lp.Point.Y, ((LocationCurve)w.Location).Curve.GetEndPoint(0).Z));
            if (dd < bd) { bd = dd; best = w; }
        }
        if (best == null) return null;
        var line = ((LocationCurve)best.Location).Curve;
        var d2 = (line.GetEndPoint(1) - line.GetEndPoint(0)).Normalize();
        var p = line.Project(new XYZ(lp.Point.X, lp.Point.Y, line.GetEndPoint(0).Z))?.XYZPoint ?? lp.Point;
        var n = new XYZ(-d2.Y, d2.X, 0);
        if (Geometry2D.Inside(ring, Coords.ToM(p.X + n.X * Coords.M(0.5)), Coords.ToM(p.Y + n.Y * Coords.M(0.5)))) n = n.Negate();
        var c = p + n * (best.Width / 2 + Coords.M(GapM + DepthM / 2));
        return new Spot(new XYZ(c.X, c.Y, Coords.M(crestM)), d2, (widthM ?? 1.0) + 2 * SideM, mk);
    }

    /// <summary>그 연결(FL_연결ID)을 기록한 요소들 (이 건물 주변).</summary>
    static List<Element> LinkElements(Document doc, string linkId, List<Wall> walls)
    {
        var bbs = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bbs.Count == 0) return new();
        double pad = Coords.M(4.5);
        double x0 = bbs.Min(b => b!.Min.X) - pad, x1 = bbs.Max(b => b!.Max.X) + pad, y0 = bbs.Min(b => b!.Min.Y) - pad, y1 = bbs.Max(b => b!.Max.Y) + pad;
        return new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => SharedParams.Text(e, "FL_연결ID") == linkId && !(SharedParams.Comments(e)?.StartsWith(Tag) ?? false))
            .Where(e => e.get_BoundingBox(null) is { } b && b.Max.X > x0 && b.Min.X < x1 && b.Max.Y > y0 && b.Min.Y < y1).ToList();
    }

    /// <summary>경사 바닥 윗면에서 가장 높은 두 꼭짓점 (계단 위 끝 모서리).</summary>
    static (XYZ, XYZ)? TopEdge(Floor f)
    {
        var face = HostObjectUtils.GetTopFaces(f).Select(r => f.GetGeometryObjectFromReference(r) as Face).OfType<Face>().OrderByDescending(x => x.Area).FirstOrDefault();
        if (face == null) return null;
        var pts = face.GetEdgesAsCurveLoops().OrderByDescending(l => l.GetExactLength()).First().Select(c => c.GetEndPoint(0)).OrderByDescending(p => p.Z).ToList();
        if (pts.Count < 2) return null;
        return (pts[0], pts.Skip(1).OrderBy(p => Math.Abs(p.Z - pts[0].Z)).ThenByDescending(p => p.DistanceTo(pts[0])).First());
    }
}
