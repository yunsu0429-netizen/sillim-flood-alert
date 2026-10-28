using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SillimFlood;

/// <summary>[대시보드] 버튼: 선택한(또는 하나뿐인) 건물의 침수 해석 대시보드를 연다.</summary>
[Transaction(TransactionMode.Manual)]
public class DashboardCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        try
        {
            var uidoc = data.Application.ActiveUIDocument ?? throw new InvalidOperationException("열린 프로젝트가 없음");
            var ids = GenerateCommand.TargetWebIds(uidoc);
            DashboardForm.Open(data.Application, ids[0]);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("대시보드 열기 실패", ex);
            Dialogs.ShowException("대시보드 열기 실패", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}

/// <summary>모델 변경은 Revit API 규칙대로 ExternalEvent로 (모델리스 창에서 바로 API를 부를 수 없음).</summary>
sealed class DashboardHandler : IExternalEventHandler
{
    readonly Queue<Action<UIApplication>> _q = new();
    public void Enqueue(Action<UIApplication> a) { lock (_q) _q.Enqueue(a); }
    public void Execute(UIApplication app)
    {
        while (true)
        {
            Action<UIApplication>? a;
            lock (_q) { if (_q.Count == 0) return; a = _q.Dequeue(); }
            try { a(app); }
            catch (Exception ex) { Log.Error("대시보드 작업 실패", ex); Dialogs.ShowException("대시보드 작업 실패", ex); }
        }
    }
    public string GetName() => "침수위험 대시보드";
}

/// <summary>한 행 = FL_ 매개변수가 있는 객체 하나.</summary>
sealed class Row
{
    public long Id; public string Kind = "", Role = "", Fid = "", Elev = "", Total = "", Excl = "", Eff = "", Width = "", Crest = "",
        CoverOrSwing = "", Conf = "", Reason = "";
    public bool Locked;
}

sealed class DashData
{
    public string WebId = "", Jibun = "", Datum = "", AutoType = "", AutoSeed = "", AnalyzedAt = "", Model = "";
    public bool Reviewed;
    public List<Row> Rows = new();
    public JsonObject? Scenario;                        // nodes / links / doors (FL_ 값)
    public List<string> OpeningsA = new();
    public string Warnings = "", Grading = "";
    public JsonElement? GradingJson;                    // 정답 비교 (테스트 모델)
    public List<string> InletOpenings = new();

    public static DashData Load(Document doc, string webId)
    {
        var d = new DashData { WebId = webId };
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        var w0 = walls.FirstOrDefault();
        if (w0 != null)
        {
            d.Jibun = SharedParams.Text(w0, SharedParams.Jibun) ?? "";
            d.Datum = SharedParams.LenM(w0, "FL_기준지표면표고_m") is double z ? $"{z:0.00} m" : "-";
            d.AutoType = SharedParams.Text(w0, SharedParams.FlAutoType) ?? "";
            d.AutoSeed = SharedParams.Text(w0, SharedParams.FlAutoSeed) ?? "";
            d.AnalyzedAt = SharedParams.Text(w0, "FL_AI분석일시") ?? "";
            d.Model = SharedParams.Text(w0, "FL_AI분석모델") ?? "";
            d.Reviewed = SharedParams.Bool(w0, "FL_관리자검토완료") == true;
        }
        string F(double? v, string u = "") => v is double x ? $"{x:0.00}{u}" : "";
        foreach (var e in ColorView.RegionElements(doc, webId))
        {
            var role = SharedParams.Text(e, "FL_객체역할");
            var link = SharedParams.Text(e, "FL_연결ID");
            var target = SharedParams.Bool(e, "FL_판정대상");
            if (role == null && link == null && target == null) continue;
            var r = new Row
            {
                Id = e.Id.Value, Kind = e.Category?.Name ?? e.GetType().Name, Role = role ?? (link != null ? "연결" : "문"),
                Conf = SharedParams.Text(e, "FL_AI확신도") ?? "", Reason = SharedParams.Text(e, "FL_AI판단근거") ?? "",
                Locked = SharedParams.Bool(e, SharedParams.FlLocked) == true,
            };
            if (role == "저류노드")
            {
                r.Fid = SharedParams.Text(e, "FL_노드ID") ?? ""; r.Elev = F(SharedParams.LenM(e, "FL_바닥표고_m"));
                r.Total = F(SharedParams.AreaM2(e, "FL_총면적_m2")); r.Excl = F(SharedParams.AreaM2(e, "FL_제외면적_m2"));
                r.Eff = F(SharedParams.AreaM2(e, "FL_유효면적_m2")); r.CoverOrSwing = SharedParams.Text(e, "FL_상부덮개") ?? "";
            }
            else if (link != null)
            {
                r.Fid = $"{link} {SharedParams.Text(e, "FL_연결유형")} {SharedParams.Text(e, "FL_상류노드ID")}→{SharedParams.Text(e, "FL_하류노드ID")}";
                r.Width = F(SharedParams.LenM(e, "FL_폭B_m")); r.Crest = F(SharedParams.LenM(e, "FL_턱상단표고_m"));
                if (SharedParams.LenM(e, "FL_상단표고_m") is double a && SharedParams.LenM(e, "FL_하단표고_m") is double b) r.Elev = $"{a:0.00}→{b:0.00}";
                r.CoverOrSwing = SharedParams.Text(e, "FL_상부덮개") ?? SharedParams.Text(e, "FL_유입구문유무") ?? "";
            }
            else if (target == true)
            {
                r.Fid = $"{SharedParams.Text(e, "FL_문ID")} {SharedParams.Text(e, "FL_세대명")} @{SharedParams.Text(e, "FL_문앞노드ID")}";
                r.CoverOrSwing = SharedParams.Text(e, "FL_열림방향") ?? "";
                r.Crest = F(SharedParams.LenM(e, "FL_막힘기준수심_m"));
            }
            d.Rows.Add(r);
        }
        d.Rows = d.Rows.OrderBy(r => r.Role == "저류노드" ? 0 : r.Role == "연결" || r.Role == "계단" ? 1 : r.Role == "문" ? 2 : 3).ThenBy(r => r.Fid).ToList();
        d.Scenario = ScenarioFromParams.Build(doc, webId);
        // 시나리오 A: 외곽 벽에 직접 놓은 창·문(지표수 입구). 없으면 웹에서 온 입력값(아직 Revit에 안 놓음)
        string Barrier(bool has, double sill, double bh) => has ? $"{bh:0.00} m → 윗변 {sill + bh:0.00} m" : "없음";
        foreach (var fi in Openings.Placed(doc, webId))
        {
            var sill = ImportCommand.HostedSillM(fi) ?? 0;
            var bh = SharedParams.LenM(fi, SharedParams.BarrierH) ?? 0;
            d.OpeningsA.Add($"{(Openings.IsWindow(fi) ? "창" : "문")} {fi.Symbol.Family.Name} (ID {fi.Id}): 하단 {sill:0.00} m · 폭 {ImportCommand.HostedWidthM(fi):0.00} m · " +
                            $"차수판 {Barrier(SharedParams.Bool(fi, SharedParams.HasBarrier) == true, sill, bh)}");
        }
        if (d.OpeningsA.Count == 0 && w0 != null)
            foreach (var n in ExchangeDoc.NodesFromJson(SharedParams.Text(w0, SharedParams.NodesJson)).Where(n => n.Entry == "surface"))
                d.OpeningsA.Add($"[웹 입력 · Revit에 아직 안 놓음] {n.Kind ?? n.Id}: 하단 {n.SillM ?? 0:0.00} m · 폭 {n.WidthM:0.00} m · " +
                                $"차수판 {Barrier((n.BarrierM ?? 0) > 0, n.SillM ?? 0, n.BarrierM ?? 0)}");
        var latest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "ai", $"{webId}_latest.json");
        if (File.Exists(latest))
        {
            using var j = JsonDocument.Parse(File.ReadAllText(latest));
            var res = j.RootElement.GetProperty("result");
            d.Warnings = string.Join("\r\n", res.GetProperty("errors").EnumerateArray().Select(x => "오류: " + x.GetString())
                .Concat(res.GetProperty("warnings").EnumerateArray().Select(x => "경고: " + x.GetString())));
            if (res.TryGetProperty("grading", out var g) && g.ValueKind == JsonValueKind.Object) { d.Grading = Pretty(g); d.GradingJson = g.Clone(); }
            var openIds = j.RootElement.GetProperty("facts").GetProperty("openings").EnumerateArray().Select(o => o.GetProperty("id").GetString()).ToHashSet();
            d.InletOpenings = res.GetProperty("ai_raw").GetProperty("links").EnumerateArray()
                .Where(l => l.GetProperty("type").GetString() == "유입구")
                .SelectMany(l => l.GetProperty("element_ids").EnumerateArray().Select(x => x.GetString()!)).Where(openIds.Contains).ToList();
        }
        return d;
    }


    static string Pretty(JsonElement g)
    {
        var sb = new StringBuilder();
        foreach (var r in GradeRows(g)) sb.AppendLine($"{r.Item}: AI {r.Ai} / 정답 {r.Truth}  {(r.Ok is bool b ? (b ? "✔ 일치" : "✘ 다름") : "")}");
        return sb.ToString();
    }

    /// <summary>정답 비교 표의 행: 항목 · AI · 정답 · 일치 여부(없으면 null = 수치 오차).</summary>
    public static List<(string Item, string Ai, string Truth, bool? Ok)> GradeRows(JsonElement g)
    {
        var rows = new List<(string, string, string, bool?)>();
        if (g.TryGetProperty("node_count", out var n))
            rows.Add(("저류 노드 수", n.GetProperty("ai").ToString(), n.GetProperty("truth").ToString(), n.GetProperty("ok").GetBoolean()));
        if (g.TryGetProperty("link_structure_ok", out var l)) rows.Add(("연결 구조 (상류→하류·유형)", "", "", l.GetBoolean()));
        if (g.TryGetProperty("target_doors", out var t))
            rows.Add(("판정 대상 세대 문", t.GetProperty("ai").ToString(), t.GetProperty("truth").ToString() +
                      (t.TryGetProperty("missed", out var m) && m.GetArrayLength() > 0 ? $" (놓침 {string.Join(",", m.EnumerateArray())})" : ""),
                      t.GetProperty("ok").GetBoolean()));
        if (g.TryGetProperty("swing_correct", out var s)) rows.Add(("문 열림 방향", s.GetString() ?? "", "", null));
        if (g.TryGetProperty("effective_area_error_pct", out var a)) rows.Add(("유효면적 오차 (%)", string.Join(" / ", a.EnumerateArray()), "", null));
        if (g.TryGetProperty("crest_error_m", out var c)) rows.Add(("턱 표고 오차 (m)", string.Join(" / ", c.EnumerateArray()), "", null));
        if (g.TryGetProperty("outside_steps_as_inlet_crest", out var o)) rows.Add(("바깥 오르는 단 → 유입구 턱", "", "", o.GetBoolean()));
        return rows;
    }
}

/// <summary>판정 서버의 건물 시나리오 결과 (/api/scenario/{bid}): 바깥 수심 시계열 · 노드 수심 기록 · 시나리오 A/B 시각.</summary>
sealed class WebResult
{
    public DateTime Origin;
    public double[] HT = Array.Empty<double>(), HD = Array.Empty<double>();          // 바깥 수심 (분, m)
    public double[] RT = Array.Empty<double>();                                    // 노드 기록 시각 (분)
    public Dictionary<string, double[]> ND = new();                                // 노드별 수심 (m)
    public Dictionary<string, double[]> UD = new();                                // 세대 안 수심 (m, 문틈 누수 — 문 ID별)
    public JsonElement Raw;

    /// <summary>이 결과에서 쓴 차수판 높이 (group = "links" | "openings"). 서버가 안 주면 null.</summary>
    public double? Bar(string group, string id) =>
        Raw.TryGetProperty("barriers", out var b) && b.TryGetProperty(group, out var g) && g.TryGetProperty(id, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public JsonElement? B => Raw.TryGetProperty("scenario_b", out var b) && b.ValueKind == JsonValueKind.Object ? b : null;
    public JsonElement? A => Raw.TryGetProperty("scenario_a", out var a) && a.ValueKind == JsonValueKind.Object ? a : null;

    public static WebResult Parse(JsonElement r)
    {
        var w = new WebResult { Raw = r.Clone() };
        DateTime.TryParse(r.GetProperty("origin_time").GetString(), out w.Origin);
        double[] Arr(JsonElement a) => a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : double.NaN).ToArray();
        if (r.TryGetProperty("h_ext", out var h) && h.ValueKind == JsonValueKind.Object)
        { w.HT = Arr(h.GetProperty("t_min")); w.HD = Arr(h.GetProperty("depth_m")); }
        if (r.TryGetProperty("scenario_b", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Object)
        {
            w.RT = Arr(rec.GetProperty("t_min"));
            foreach (var p in rec.GetProperty("depth_m").EnumerateObject()) w.ND[p.Name] = Arr(p.Value);
            if (rec.TryGetProperty("unit_depth_m", out var ud) && ud.ValueKind == JsonValueKind.Object)
                foreach (var p in ud.EnumerateObject()) w.UD[p.Name] = Arr(p.Value);
        }
        return w;
    }

    public static double At(double[] t, double[] v, double x)
    {
        if (t.Length == 0) return 0;
        if (x <= t[0]) return Num(v[0]);
        for (int i = 1; i < t.Length; i++)
            if (x <= t[i]) { double f = (x - t[i - 1]) / (t[i] - t[i - 1]); return Num(v[i - 1]) + (Num(v[i]) - Num(v[i - 1])) * f; }
        return Num(v[^1]);
    }
    static double Num(double v) => double.IsNaN(v) ? 0 : v;
    public double Outside(double t) => At(HT, HD, t);
    public double Node(string id, double t) => ND.TryGetValue(id, out var d) ? At(RT, d, t) : 0;
    public double Unit(string doorId, double t) => UD.TryGetValue(doorId, out var d) ? At(RT, d, t) : 0;
    public string Clock(double t) => Origin == default ? $"{t:+0;-0}분" : Origin.AddMinutes(t).ToString("HH:mm");
    public (double T, double D) Peak()
    {
        if (HD.Length == 0) return (0, 0);
        int k = 0;
        for (int i = 1; i < HD.Length; i++) if (Num(HD[i]) > Num(HD[k])) k = i;
        return (HT[k], Num(HD[k]));
    }
}

/// <summary>대시보드 색·글꼴 (관리자 화면 공통).</summary>
static class Theme
{
    public static readonly Drawing.Color Navy = Drawing.Color.FromArgb(17, 33, 61), Navy2 = Drawing.Color.FromArgb(32, 56, 100),
        Bg = Drawing.Color.FromArgb(240, 243, 248), Line = Drawing.Color.FromArgb(220, 226, 235), Text = Drawing.Color.FromArgb(28, 37, 52),
        Muted = Drawing.Color.FromArgb(108, 117, 133), Accent = Drawing.Color.FromArgb(41, 105, 230), Water = Drawing.Color.FromArgb(58, 136, 228),
        Safe = Drawing.Color.FromArgb(28, 150, 96), Warn = Drawing.Color.FromArgb(222, 135, 0), Danger = Drawing.Color.FromArgb(212, 64, 64),
        Earth = Drawing.Color.FromArgb(214, 198, 172), Concrete = Drawing.Color.FromArgb(150, 158, 170), Room = Drawing.Color.FromArgb(250, 251, 253),
        Barrier = Drawing.Color.FromArgb(240, 140, 30);
    public static Drawing.Font F(float size, Drawing.FontStyle st = Drawing.FontStyle.Regular) => new("맑은 고딕", size, st);
    /// <summary>화면 배율 (100% = 1). 글꼴(pt)은 배율대로 커지지만 픽셀로 준 높이는 그대로라, 고정 높이는 P()로 늘린다.</summary>
    public static readonly float S = Dpi();
    static float Dpi() { try { using var g = Drawing.Graphics.FromHwnd(IntPtr.Zero); return Math.Max(1f, g.DpiX / 96f); } catch { return 1f; } }
    public static int P(float px) => (int)Math.Round(px * S);
    /// <summary>그림(단면도·시계열)용 글꼴: 100% 기준 픽셀 크기 — 그림 전체를 S배로 키워 그리므로 글꼴은 키우지 않는다.</summary>
    public static Drawing.Font FP(float pt, Drawing.FontStyle st = Drawing.FontStyle.Regular) => new("맑은 고딕", pt * 96f / 72f, st, Drawing.GraphicsUnit.Pixel);
    /// <summary>글꼴 한 줄 높이 (픽셀).</summary>
    public static int LineH(float pt, Drawing.FontStyle st = Drawing.FontStyle.Regular) { using var f = F(pt, st); return WinForms.TextRenderer.MeasureText("가Ag", f).Height; }
    public static readonly Drawing.Color[] Series = { Drawing.Color.FromArgb(124, 77, 220), Drawing.Color.FromArgb(0, 150, 160), Drawing.Color.FromArgb(220, 90, 140), Drawing.Color.FromArgb(120, 140, 40) };
}

/// <summary>흰 카드: 제목 줄(오른쪽에 도구) + 본문.</summary>
sealed class Card : WinForms.Panel
{
    public readonly WinForms.Panel Body = new() { Dock = WinForms.DockStyle.Fill, BackColor = Drawing.Color.White, Padding = new WinForms.Padding(8, 2, 8, 8) };
    public readonly WinForms.FlowLayoutPanel Tools = new() { Dock = WinForms.DockStyle.Right, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink,
                                                             WrapContents = false, BackColor = Drawing.Color.White, Padding = new WinForms.Padding(0, 5, 6, 0) };
    public Card(string title, string sub = "")
    {
        Dock = WinForms.DockStyle.Fill; BackColor = Theme.Line; Padding = new WinForms.Padding(1); Margin = new WinForms.Padding(5);
        var head = new WinForms.Panel { Dock = WinForms.DockStyle.Top, Height = Math.Max(Theme.P(36), Theme.LineH(10f, Drawing.FontStyle.Bold) + Theme.P(14)), BackColor = Drawing.Color.White };
        var t = new WinForms.Label { Dock = WinForms.DockStyle.Fill, AutoEllipsis = true, TextAlign = Drawing.ContentAlignment.MiddleLeft, Padding = new WinForms.Padding(10, 0, 0, 0),
                                     Text = title + (sub != "" ? "   " + sub : ""), Font = Theme.F(10f, Drawing.FontStyle.Bold), ForeColor = Theme.Text };
        head.Controls.Add(t); head.Controls.Add(Tools);
        var inner = new WinForms.Panel { Dock = WinForms.DockStyle.Fill, BackColor = Drawing.Color.White };
        inner.Controls.Add(Body); inner.Controls.Add(head);
        Controls.Add(inner);
    }
}

/// <summary>핵심 지표 카드: 왼쪽 색 띠 · 제목 · 큰 값 · 설명.</summary>
sealed class KpiCard : WinForms.Control
{
    public string Caption = "", Value = "-", Sub = "";
    public Drawing.Color Accent = Theme.Accent;
    public KpiCard()
    {
        SetStyle(WinForms.ControlStyles.AllPaintingInWmPaint | WinForms.ControlStyles.OptimizedDoubleBuffer | WinForms.ControlStyles.ResizeRedraw | WinForms.ControlStyles.UserPaint, true);
        Dock = WinForms.DockStyle.Fill; Margin = new WinForms.Padding(5); BackColor = Drawing.Color.White;
    }
    public void Set(string value, string sub, Drawing.Color accent) { Value = value; Sub = sub; Accent = accent; Invalidate(); }
    protected override void OnPaint(WinForms.PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Drawing.Color.White);
        using (var p = new Drawing.Pen(Theme.Line)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        using (var b = new Drawing.SolidBrush(Accent)) g.FillRectangle(b, 0, 0, Theme.P(5), Height);
        using var cap = Theme.F(9f); using var val = Theme.F(17f, Drawing.FontStyle.Bold); using var sub = Theme.F(8.5f);
        using var muted = new Drawing.SolidBrush(Theme.Muted); using var acc = new Drawing.SolidBrush(Accent);
        var fmt = new Drawing.StringFormat { Trimming = Drawing.StringTrimming.EllipsisCharacter, FormatFlags = Drawing.StringFormatFlags.NoWrap };
        float x = 16 * Theme.S, w = Width - 22 * Theme.S, y = 8 * Theme.S;
        float ch = g.MeasureString("가", cap).Height, vh = g.MeasureString("가", val).Height;
        g.DrawString(Caption, cap, muted, new Drawing.RectangleF(x, y, w, ch), fmt);
        g.DrawString(Value, val, acc, new Drawing.RectangleF(x, y + ch, w, vh), fmt);
        g.DrawString(Sub, sub, muted, new Drawing.RectangleF(x, y + ch + vh, w, Height - (y + ch + vh)), new Drawing.StringFormat { Trimming = Drawing.StringTrimming.EllipsisCharacter });
    }
}

/// <summary>상단 남색 띠: 화면 이름 · 주소 · 웹_ID · 상태 알약.</summary>
sealed class HeaderBar : WinForms.Control
{
    public string Title = "", Sub = "";
    public List<(string Text, Drawing.Color Color)> Pills = new();
    public HeaderBar()
    {
        SetStyle(WinForms.ControlStyles.AllPaintingInWmPaint | WinForms.ControlStyles.OptimizedDoubleBuffer | WinForms.ControlStyles.ResizeRedraw | WinForms.ControlStyles.UserPaint, true);
        Dock = WinForms.DockStyle.Top;
        Height = Theme.P(10) + Theme.LineH(8.5f, Drawing.FontStyle.Bold) + Theme.LineH(15f, Drawing.FontStyle.Bold) + Theme.LineH(9f) + Theme.P(8);
    }
    protected override void OnPaint(WinForms.PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using (var bg = new Drawing.Drawing2D.LinearGradientBrush(ClientRectangle, Theme.Navy, Theme.Navy2, 0f)) g.FillRectangle(bg, ClientRectangle);
        using var small = Theme.F(8.5f, Drawing.FontStyle.Bold); using var big = Theme.F(15f, Drawing.FontStyle.Bold); using var sub = Theme.F(9f);
        using var pillF = Theme.F(9f, Drawing.FontStyle.Bold);
        using var light = new Drawing.SolidBrush(Drawing.Color.FromArgb(160, 185, 225));
        float S = Theme.S;
        float hS = g.MeasureString("가", small).Height, hB = g.MeasureString("가", big).Height, hU = g.MeasureString("가", sub).Height;
        float y1 = 8 * S, y2 = y1 + hS, y3 = y2 + hB;
        // 왼쪽 아이콘: 물방울 (배율만큼 키움)
        var st0 = g.Save();
        g.TranslateTransform(0, (Height - 64 * S) / 2); g.ScaleTransform(S, S);
        using (var drop = new Drawing.Drawing2D.GraphicsPath())
        {
            drop.AddBezier(30, 10, 22, 24, 16, 34, 16, 42); drop.AddArc(16, 28, 28, 28, 180, -180); drop.AddBezier(44, 42, 44, 34, 38, 24, 30, 10);
            using var db = new Drawing.SolidBrush(Drawing.Color.FromArgb(90, 170, 255)); g.FillPath(db, drop);
        }
        g.Restore(st0);
        float x = 60 * S;
        g.DrawString("SILLIM FLOOD  ·  관리자 침수 해석 대시보드", small, light, x, y1);
        var tw = Width - x - 20 * S - Pills.Sum(p => g.MeasureString(p.Text, pillF).Width + 30 * S);
        var nowrap = new Drawing.StringFormat { Trimming = Drawing.StringTrimming.EllipsisCharacter, FormatFlags = Drawing.StringFormatFlags.NoWrap };
        g.DrawString(Title, big, Drawing.Brushes.White, new Drawing.RectangleF(x, y2, Math.Max(200, tw), hB), nowrap);
        g.DrawString(Sub, sub, light, new Drawing.RectangleF(x, y3, Math.Max(200, tw), hU), nowrap);
        float px = Width - 16 * S;
        foreach (var (text, color) in Enumerable.Reverse(Pills))
        {
            var sz = g.MeasureString(text, pillF);
            var r = new Drawing.RectangleF(px - sz.Width - 20 * Theme.S, (Height - sz.Height - 8 * Theme.S) / 2, sz.Width + 20 * Theme.S, sz.Height + 8 * Theme.S);
            using var path = Round(r, r.Height / 2);
            using var fb = new Drawing.SolidBrush(Drawing.Color.FromArgb(40, color)); g.FillPath(fb, path);
            using var pen = new Drawing.Pen(color, 1.4f); g.DrawPath(pen, path);
            using var tb = new Drawing.SolidBrush(Drawing.Color.FromArgb(Math.Min(255, color.R + 60), Math.Min(255, color.G + 60), Math.Min(255, color.B + 60)));
            g.DrawString(text, pillF, tb, r.X + 10 * Theme.S, r.Y + 4 * Theme.S);
            px = r.X - 8 * Theme.S;
        }
    }
    public static Drawing.Drawing2D.GraphicsPath Round(Drawing.RectangleF r, float rad)
    {
        var p = new Drawing.Drawing2D.GraphicsPath();
        float d = Math.Max(1, rad * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>더블 버퍼 그림 판 (단면도·시계열·경로도).</summary>
sealed class Canvas : WinForms.Panel
{
    public Canvas() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Drawing.Color.White; Dock = WinForms.DockStyle.Fill; }
    protected override void OnScroll(WinForms.ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
}

/// <summary>침수 해석 대시보드 (관리자 화면): 핵심 지표 · 모델 3D 스냅샷 · 물 흐름 단면도(시간 재생) · 바깥/실내 수심 시계열 ·
/// 객체 속성 표(선택·확대·수정) · 웹 계산 결과 · 정답 비교 · 경로도. 입력은 Revit FL_ 매개변수, 시간 계산은 판정 서버(엔진)가 한다.</summary>
public sealed class DashboardForm : WinForms.Form
{
    static DashboardForm? _open;
    readonly DashboardHandler _h = new();
    readonly ExternalEvent _ev;
    readonly string _webId;
    DashData _d = new();
    WebResult? _w;
    string _addr = "", _webErr = "";
    bool _colorOn;
    double _t;                                              // 단면도·시계열의 현재 시각 (판정 시각 기준 분)
    WebResult? _wNone, _wPlan;                              // 같은 기준 시각의 '차수판 없음' / '차수판 있음(설계안)' 계산 — _w는 보고 있는 쪽
    bool _withBarrier = true;
    readonly WinForms.Button _btnNone = new(), _btnPlan = new();
    JsonElement? _plan;                                     // 차수판 설계 (/api/revit/barrier-plan): 설계 수위 · 위치별 높이 · 설치 전후 검증
    string _planErr = "";

    readonly HeaderBar _head = new();
    readonly KpiCard[] _kpi = Enumerable.Range(0, 6).Select(_ => new KpiCard()).ToArray();
    readonly WinForms.PictureBox _snap = new() { Dock = WinForms.DockStyle.Fill, SizeMode = WinForms.PictureBoxSizeMode.Zoom, BackColor = Drawing.Color.FromArgb(246, 248, 251) };
    readonly WinForms.Label _snapNote = new() { Dock = WinForms.DockStyle.Bottom, Height = Theme.LineH(8f) + Theme.P(4), ForeColor = Theme.Muted, Font = Theme.F(8f), TextAlign = Drawing.ContentAlignment.MiddleLeft };
    readonly Canvas _section = new();
    readonly Canvas _chart = new();
    readonly Canvas _graph = new() { AutoScroll = true };
    readonly WinForms.TrackBar _slider = new() { AutoSize = false, Width = Theme.P(230), Height = Theme.P(26), TickStyle = WinForms.TickStyle.None, Minimum = 0, Maximum = 100 };
    readonly WinForms.Label _clock = new() { AutoSize = true, Font = Theme.F(10f, Drawing.FontStyle.Bold), ForeColor = Theme.Accent, Margin = new WinForms.Padding(4, 6, 4, 0) };
    readonly WinForms.Button _play = new();
    readonly WinForms.Timer _timer = new() { Interval = 60 };
    readonly WinForms.DataGridView _grid = Grid(editable: true);
    readonly WinForms.DataGridView _webGrid = Grid();
    readonly WinForms.DataGridView _gradeGrid = Grid();
    readonly WinForms.DataGridView _aGrid = Grid();
    readonly WinForms.DataGridView _barGrid = Grid();
    readonly WinForms.DataGridView _barVerify = Grid();
    readonly WinForms.Label _barHead = new() { Dock = WinForms.DockStyle.Top, AutoSize = false, Height = 2 * Theme.LineH(9.5f) + Theme.P(14), Padding = new WinForms.Padding(10, 6, 10, 4),
                                               Font = Theme.F(9.5f), ForeColor = Theme.Text, BackColor = Drawing.Color.FromArgb(255, 246, 232) };
    readonly WinForms.Label _barNote = new() { Dock = WinForms.DockStyle.Bottom, AutoSize = false, Height = 4 * Theme.LineH(9f) + Theme.P(10), Padding = new WinForms.Padding(10, 4, 10, 4),
                                               Font = Theme.F(9f), ForeColor = Theme.Muted, BackColor = Drawing.Color.White };
    readonly WinForms.TextBox _warn = new() { Multiline = true, ReadOnly = true, Dock = WinForms.DockStyle.Fill, ScrollBars = WinForms.ScrollBars.Vertical, BorderStyle = WinForms.BorderStyle.None, BackColor = Drawing.Color.White, Font = Theme.F(9.5f) };
    readonly WinForms.ComboBox _roleFilter = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 110 };
    readonly WinForms.ComboBox _confFilter = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 90 };
    static readonly DateTime ReplayFrom = new(2022, 8, 8, 18, 0, 0);       // 2022-08-08 재생 18:00 ~ 다음날 02:00, 목록은 5분 간격
    const int ReplayMinutes = 8 * 60, ReplayItemMin = 5;
    readonly WinForms.ComboBox _webMode = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 210 };
    readonly WinForms.TabControl _tabs = new() { Dock = WinForms.DockStyle.Fill, Font = Theme.F(9.5f), Padding = new Drawing.Point(14, 5) };
    readonly WinForms.TabPage _gradeTab = new("정답 비교 (테스트 모델)");
    readonly WinForms.TabPage _warnTab = new("검증 경고");

    public static void Open(UIApplication app, string webId)
    {
        if (_open != null && !_open.IsDisposed) { _open.Close(); }
        _open = new DashboardForm(app, webId);
        _open.Show(new RevitOwner(app.MainWindowHandle));
    }

    sealed class RevitOwner(IntPtr h) : WinForms.IWin32Window { public IntPtr Handle { get; } = h; }

    static WinForms.DataGridView Grid(bool editable = false)
    {
        var g = new WinForms.DataGridView
        {
            Dock = WinForms.DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, ReadOnly = !editable,
            AutoSizeColumnsMode = WinForms.DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = WinForms.DataGridViewSelectionMode.FullRowSelect,
            BackgroundColor = Drawing.Color.White, BorderStyle = WinForms.BorderStyle.None, CellBorderStyle = WinForms.DataGridViewCellBorderStyle.SingleHorizontal,
            GridColor = Theme.Line, EnableHeadersVisualStyles = false, ColumnHeadersHeight = Theme.LineH(9f, Drawing.FontStyle.Bold) + Theme.P(12), Font = Theme.F(9f),
            ColumnHeadersHeightSizeMode = WinForms.DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        g.ColumnHeadersDefaultCellStyle = new WinForms.DataGridViewCellStyle
        {
            BackColor = Drawing.Color.FromArgb(236, 241, 249), ForeColor = Theme.Text, Font = Theme.F(9f, Drawing.FontStyle.Bold),
            SelectionBackColor = Drawing.Color.FromArgb(236, 241, 249), Padding = new WinForms.Padding(4, 0, 4, 0),
        };
        g.ColumnHeadersBorderStyle = WinForms.DataGridViewHeaderBorderStyle.None;
        g.DefaultCellStyle.SelectionBackColor = Drawing.Color.FromArgb(214, 228, 252);
        g.DefaultCellStyle.SelectionForeColor = Theme.Text;
        g.DefaultCellStyle.Padding = new WinForms.Padding(4, 0, 4, 0);
        g.RowTemplate.Height = Theme.LineH(9f) + Theme.P(9);
        g.AlternatingRowsDefaultCellStyle.BackColor = Drawing.Color.FromArgb(249, 250, 252);
        return g;
    }

    DashboardForm(UIApplication app, string webId)
    {
        _webId = webId;
        _ev = ExternalEvent.Create(_h);
        Text = $"침수 해석 대시보드 — {webId}";
        Width = 1500; Height = 980; StartPosition = WinForms.FormStartPosition.CenterScreen;
        AutoScaleMode = WinForms.AutoScaleMode.Dpi;
        Font = Theme.F(9f);
        BackColor = Theme.Bg;
        MinimumSize = new Drawing.Size(1100, 720);

        // 도구 막대
        var bar = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Top, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink, BackColor = Drawing.Color.White,
                                                 Padding = new WinForms.Padding(10, 6, 10, 6), WrapContents = true };
        WinForms.Button B(string t, Action a, bool primary = false)
        {
            var b = new WinForms.Button
            {
                Text = t, AutoSize = true, FlatStyle = WinForms.FlatStyle.Flat, Padding = new WinForms.Padding(10, 3, 10, 3), Margin = new WinForms.Padding(0, 0, 6, 0),
                BackColor = primary ? Theme.Accent : Drawing.Color.White, ForeColor = primary ? Drawing.Color.White : Theme.Text, Font = Theme.F(9f, primary ? Drawing.FontStyle.Bold : Drawing.FontStyle.Regular),
                Cursor = WinForms.Cursors.Hand,
            };
            b.FlatAppearance.BorderColor = primary ? Theme.Accent : Theme.Line;
            b.Click += (_, _) => a();
            bar.Controls.Add(b);
            return b;
        }
        B("AI 재판정", () => Run(ui => { var s = AnalyzeCommand.Run(ui.ActiveUIDocument.Document, new[] { _webId }); TaskDialog.Show("침수위험 — AI 재판정", s); }), primary: true);
        B("웹에 반영 · 3D 보기", () => Run(ui => ExportCommand.ShowReport(ExportCommand.ExportAll(ui.ActiveUIDocument.Document))));
        B("색상 표시 켜기/끄기", () => Run(ui =>
        {
            var doc = ui.ActiveUIDocument.Document;
            int n;
            using (var t = new Transaction(doc, "침수위험: 색상 표시")) { t.Start(); n = ColorView.Apply(doc, _webId, !_colorOn, _d.InletOpenings); t.Commit(); }
            _colorOn = !_colorOn;
            if (_colorOn)
            {
                var v = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().First(x => x.Name == ColorView.ViewName);
                ui.ActiveUIDocument.ActiveView = v;
            }
            Log.Info($"색상 표시 {(_colorOn ? "켬" : "끔")}: {n}개");
            Snapshot(ui);
        }));
        B("차수판 설계 실행", () => Run(ui =>
        {
            if (BarrierCommand.RunFor(ui.ActiveUIDocument, _webId))
                BeginInvoke(async () => { await FetchWeb(); await FetchBarrier(); });
            Snapshot(ui);
        }));
        B("검토 완료 표시", () => Run(ui =>
        {
            var doc = ui.ActiveUIDocument.Document;
            using var t = new Transaction(doc, "침수위험: 검토 완료 표시"); t.Start();
            foreach (var w in GenerateCommand.BuildingWalls(doc, _webId)) SharedParams.SetBool(w, "FL_관리자검토완료", !_d.Reviewed);
            t.Commit();
        }));
        B("새로고침", () => { Run(_ => { }); _ = FetchWeb(); _ = FetchBarrier(); });
        bar.Controls.Add(new WinForms.Label { Text = "   기준 시각", AutoSize = true, ForeColor = Theme.Muted, Margin = new WinForms.Padding(8, 7, 4, 0) });
        _webMode.Items.Add("실시간");
        for (int k = 0; k <= ReplayMinutes / ReplayItemMin; k++) _webMode.Items.Add($"2022-08-08 재생 {ReplayFrom.AddMinutes(ReplayItemMin * k):HH:mm}");
        _webMode.SelectedIndex = 1 + 160 / ReplayItemMin;                // 20:40 (웹 재생 기본과 같게)
        _webMode.SelectedIndexChanged += async (_, _) => await FetchWeb();
        _webMode.Margin = new WinForms.Padding(0, 3, 0, 0);
        _webMode.HandleCreated += (_, _) =>                             // 화면 배율·글꼴에 맞춰 가장 긴 항목이 다 보이게
        {
            int w = _webMode.Items.Cast<object>().Max(o => WinForms.TextRenderer.MeasureText(o.ToString(), _webMode.Font).Width);
            _webMode.Width = _webMode.DropDownWidth = w + WinForms.SystemInformation.VerticalScrollBarWidth + Theme.P(14);
        };
        bar.Controls.Add(_webMode);
        bar.Controls.Add(new WinForms.Label { Text = "   보기", AutoSize = true, ForeColor = Theme.Muted, Margin = new WinForms.Padding(8, 7, 4, 0) });
        foreach (var (btn, text, val) in new[] { (_btnNone, "차수판 없음", false), (_btnPlan, "차수판 있음 (설계안)", true) })
        {
            btn.Text = text; btn.AutoSize = true; btn.FlatStyle = WinForms.FlatStyle.Flat; btn.Cursor = WinForms.Cursors.Hand;
            btn.Padding = new WinForms.Padding(10, 3, 10, 3); btn.Margin = new WinForms.Padding(0, 0, 0, 0); btn.Font = Theme.F(9f, Drawing.FontStyle.Bold);
            btn.Click += (_, _) => SetBarrierView(val);
            bar.Controls.Add(btn);
        }
        StyleToggle();

        // 핵심 지표
        int kpiH = Theme.P(9) + Theme.LineH(9f) + Theme.LineH(17f, Drawing.FontStyle.Bold) + 2 * Theme.LineH(8.5f) + Theme.P(12);   // 제목 · 값 · 설명 두 줄
        var kpis = new WinForms.TableLayoutPanel { Dock = WinForms.DockStyle.Top, Height = kpiH + Theme.P(10), ColumnCount = 6, RowCount = 1, Padding = new WinForms.Padding(5, 5, 5, 0), BackColor = Theme.Bg };
        string[] caps = { "판정 구조 (AI)", "바깥 최고 수심", "시나리오 A · 창·문 유입", "시나리오 B · 세대 문 막힘", "차수판 (설계 수위 기준)", "AI 확신도" };
        for (int i = 0; i < 6; i++)
        {
            kpis.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 100f / 6));
            _kpi[i].Caption = caps[i];
            kpis.Controls.Add(_kpi[i], i, 0);
        }

        // 가운데: 스냅샷 | 단면도 | 시계열
        var snapCard = new Card("모델 3D", "Revit 현재 모델");
        var snapBtn = ToolButton("스냅샷 갱신"); snapBtn.Click += (_, _) => Run(Snapshot, reload: false);
        snapCard.Tools.Controls.Add(snapBtn);
        var legend = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Bottom, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink, BackColor = Drawing.Color.White };
        foreach (var (label, c) in ColorView.Legend)
        {
            legend.Controls.Add(new WinForms.Label { Width = 11, Height = 11, BackColor = Drawing.Color.FromArgb(c.Red, c.Green, c.Blue), Margin = new WinForms.Padding(2, 5, 3, 0) });
            legend.Controls.Add(new WinForms.Label { Text = label, AutoSize = true, Font = Theme.F(8f), ForeColor = Theme.Muted, Margin = new WinForms.Padding(0, 3, 8, 0) });
        }
        snapCard.Body.Controls.Add(_snap); snapCard.Body.Controls.Add(_snapNote); snapCard.Body.Controls.Add(legend);

        var secCard = new Card("물 흐름 단면도", "지면 → 출입구 → 계단 → 복도 → 세대 문");
        _play.Text = "▶ 재생"; StyleTool(_play);
        _play.Click += (_, _) => TogglePlay();
        secCard.Tools.Controls.AddRange(new WinForms.Control[] { _clock, _slider, _play });
        secCard.Body.Controls.Add(_section);

        var chartCard = new Card("수심 시계열", "바깥(건물 앞) · 실내 노드");
        chartCard.Body.Controls.Add(_chart);

        var mid = new WinForms.TableLayoutPanel { Dock = WinForms.DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Bg, Padding = new WinForms.Padding(5, 0, 5, 0) };
        mid.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 27));
        mid.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 43));
        mid.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 30));
        mid.Controls.Add(snapCard, 0, 0); mid.Controls.Add(secCard, 1, 0); mid.Controls.Add(chartCard, 2, 0);

        // 아래: 표 탭
        var tableTab = new WinForms.TabPage("객체 속성 (AI 판정 · 수정 가능)") { BackColor = Drawing.Color.White };
        var filters = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Top, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink, Padding = new WinForms.Padding(4, 4, 4, 4), BackColor = Drawing.Color.White };
        filters.Controls.Add(new WinForms.Label { Text = "역할", AutoSize = true, Margin = new WinForms.Padding(4, 7, 2, 0) });
        filters.Controls.Add(_roleFilter);
        filters.Controls.Add(new WinForms.Label { Text = "확신도", AutoSize = true, Margin = new WinForms.Padding(10, 7, 2, 0) });
        filters.Controls.Add(_confFilter);
        filters.Controls.Add(new WinForms.Label { Text = "행 클릭 = Revit에서 선택·확대 · 값을 고치면 매개변수에 기록하고 '관리자확정' (AI 재판정이 덮어쓰지 않음) · 주황 = 확신도 낮음",
                                                  AutoSize = true, Margin = new WinForms.Padding(14, 7, 0, 0), ForeColor = Theme.Muted });
        _roleFilter.Items.AddRange(new object[] { "전체", "저류노드", "계단", "연결", "문", "제외" }); _roleFilter.SelectedIndex = 0;
        _confFilter.Items.AddRange(new object[] { "전체", "높음", "중간", "낮음" }); _confFilter.SelectedIndex = 0;
        _roleFilter.SelectedIndexChanged += (_, _) => FillGrid(); _confFilter.SelectedIndexChanged += (_, _) => FillGrid();
        tableTab.Controls.Add(_grid); tableTab.Controls.Add(filters);

        var webTab = new WinForms.TabPage("웹 계산 결과 (시나리오 A·B)") { BackColor = Drawing.Color.White };
        var webBar = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Top, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink, Padding = new WinForms.Padding(4), BackColor = Drawing.Color.White };
        var ingest = ToolButton("예전 파일로 반영…"); ingest.Click += async (_, _) => await Ingest();
        webBar.Controls.Add(ingest);
        webBar.Controls.Add(new WinForms.Label { Text = "시각 = 기준 시각에서 몇 분 뒤 (음수 = 이미 지남) · 계산: 판정 서버 엔진 (시나리오 A 개구부 월류 / 시나리오 B 노드 저류·문 앞 막힘)",
                                                 AutoSize = true, ForeColor = Theme.Muted, Margin = new WinForms.Padding(10, 7, 0, 0) });
        webTab.Controls.Add(_webGrid); webTab.Controls.Add(webBar);
        var aTab = new WinForms.TabPage("개구부 · 차수판") { BackColor = Drawing.Color.White };
        aTab.Controls.Add(_aGrid);
        var graphTab = new WinForms.TabPage("경로도") { BackColor = Drawing.Color.White };
        graphTab.Controls.Add(_graph);
        _gradeTab.BackColor = Drawing.Color.White; _gradeTab.Controls.Add(_gradeGrid);
        _warnTab.BackColor = Drawing.Color.White; _warnTab.Padding = new WinForms.Padding(10); _warnTab.Controls.Add(_warn);
        var barTab = new WinForms.TabPage("차수판 설계") { BackColor = Drawing.Color.White };
        var barSplit = new WinForms.SplitContainer { Dock = WinForms.DockStyle.Fill, SplitterWidth = 6, BackColor = Theme.Line };
        barSplit.Panel1.BackColor = barSplit.Panel2.BackColor = Drawing.Color.White;
        barSplit.Panel1.Controls.Add(_barGrid);
        barSplit.Panel2.Controls.Add(_barVerify);
        barTab.Controls.Add(barSplit); barTab.Controls.Add(_barHead); barTab.Controls.Add(_barNote);
        bool barSized = false;
        barTab.Layout += (_, _) => { if (!barSized && barSplit.Width > 400) { barSplit.SplitterDistance = (int)(barSplit.Width * 0.64); barSized = true; } };
        _tabs.TabPages.AddRange(new[] { tableTab, webTab, barTab, aTab, graphTab });
        var tabCard = new WinForms.Panel { Dock = WinForms.DockStyle.Fill, Padding = new WinForms.Padding(10, 4, 10, 10), BackColor = Theme.Bg };
        tabCard.Controls.Add(_tabs);

        var split = new WinForms.SplitContainer { Dock = WinForms.DockStyle.Fill, Orientation = WinForms.Orientation.Horizontal, SplitterWidth = 6, BackColor = Theme.Bg };
        split.Panel1.Controls.Add(mid); split.Panel2.Controls.Add(tabCard);

        Controls.Add(split); Controls.Add(kpis); Controls.Add(bar); Controls.Add(_head);
        Shown += (_, _) => { split.SplitterDistance = Math.Max(300, (int)(split.Height * 0.56)); };

        _section.Paint += (_, e) => DrawSection(e.Graphics, _section.ClientSize);
        _chart.Paint += (_, e) => DrawChart(e.Graphics, _chart.ClientSize);
        _graph.Paint += (_, e) => DrawGraph(e.Graphics);
        _slider.Scroll += (_, _) => SetTime(SliderToT(_slider.Value), fromSlider: true);
        _timer.Tick += (_, _) =>
        {
            if (_w == null) return;
            var (t0, t1) = TimeRange();
            var next = _t + Math.Max(1, (t1 - t0) / 160);
            if (next > t1) { TogglePlay(); return; }
            SetTime(next);
        };
        FormClosed += (_, _) => _timer.Stop();
        _grid.CellClick += (_, e) => { if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is Row r) Run(ui => Select(ui, r.Id), reload: false); };
        _grid.CellEndEdit += (_, e) => OnEdit(e.RowIndex, e.ColumnIndex);
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty && _grid.CurrentCell is WinForms.DataGridViewCheckBoxCell) _grid.CommitEdit(WinForms.DataGridViewDataErrorContexts.Commit); };
        _grid.CellValueChanged += (_, e) => { if (e.RowIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "확정") OnEdit(e.RowIndex, e.ColumnIndex); };
        Show(app.ActiveUIDocument.Document);
        Shown += async (_, _) =>
        {
            Run(Snapshot, reload: false);
            await LoadAddress();
            await FetchWeb();
            await FetchBarrier();
        };
    }

    static WinForms.Button ToolButton(string text) { var b = new WinForms.Button { Text = text }; StyleTool(b); return b; }
    static void StyleTool(WinForms.Button b)
    {
        b.AutoSize = true; b.FlatStyle = WinForms.FlatStyle.Flat; b.BackColor = Drawing.Color.White; b.ForeColor = Theme.Text;
        b.FlatAppearance.BorderColor = Theme.Line; b.Margin = new WinForms.Padding(4, 0, 0, 0); b.Font = Theme.F(8.5f); b.Cursor = WinForms.Cursors.Hand;
    }

    void Run(Action<UIApplication> a, bool reload = true)
    {
        _h.Enqueue(a);
        if (reload) _h.Enqueue(ui => { var d = DashData.Load(ui.ActiveUIDocument.Document, _webId); BeginInvoke(() => Bind(d)); });
        _ev.Raise();
    }

    void Show(Document doc) => Bind(DashData.Load(doc, _webId));

    // ---------- 모델 스냅샷 (Revit 3D 뷰 → PNG) ----------
    void Snapshot(UIApplication ui)
    {
        var doc = ui.ActiveUIDocument.Document;
        var views = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(v => !v.IsTemplate).ToList();
        var jib = _d.Jibun;
        var v = (_colorOn ? views.FirstOrDefault(x => x.Name == ColorView.ViewName) : null)
                ?? views.FirstOrDefault(x => jib != "" && x.Name == $"SF 건물 3D {jib}")
                ?? views.FirstOrDefault(x => x.Name.StartsWith("SF 건물 3D"))
                ?? views.FirstOrDefault(x => x.Name == ColorView.ViewName)
                ?? (ui.ActiveUIDocument.ActiveView as View3D) ?? views.FirstOrDefault();
        if (v == null) { BeginInvoke(() => _snapNote.Text = "3D 뷰가 없음 — [가져오기]로 건물을 불러오세요"); return; }
        var dir = Path.Combine(Path.GetTempPath(), "SillimFlood", "snap", DateTime.Now.ToString("HHmmssfff"));
        Directory.CreateDirectory(dir);
        var opt = new ImageExportOptions
        {
            ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(dir, "snap"), FitDirection = FitDirectionType.Horizontal,
            HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG, ImageResolution = ImageResolution.DPI_150,
            ZoomType = ZoomFitType.FitToPage, PixelSize = 1400,
        };
        opt.SetViewsAndSheets(new List<ElementId> { v.Id });
        doc.ExportImage(opt);
        var png = Directory.GetFiles(dir, "*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
        if (png == null) { BeginInvoke(() => _snapNote.Text = "스냅샷을 만들지 못함"); return; }
        var bytes = File.ReadAllBytes(png);
        var name = v.Name;
        BeginInvoke(() =>
        {
            var old = _snap.Image;
            _snap.Image = new Drawing.Bitmap(new MemoryStream(bytes));
            old?.Dispose();
            _snapNote.Text = $"뷰 '{name}' · {DateTime.Now:HH:mm:ss}";
        });
    }

    // ---------- 제목 · 지표 ----------
    string AddressText() => _addr != "" ? _addr : _d.Jibun != "" ? $"서울특별시 관악구 신림동 {_d.Jibun}" : "주소 확인 중…";

    void UpdateHeader()
    {
        _head.Title = AddressText();
        _head.Sub = $"웹_ID {_d.WebId}   ·   기준지표면 표고 {_d.Datum}   ·   AI 판정 {(_d.AnalyzedAt == "" ? "없음" : $"{_d.AnalyzedAt.Replace('T', ' ')} ({_d.Model})")}";
        _head.Pills.Clear();
        if (_d.AutoType != "") _head.Pills.Add(($"테스트 모델 · 유형 {_d.AutoType} · 시드 {_d.AutoSeed}", Drawing.Color.FromArgb(170, 120, 255)));
        _head.Pills.Add((_withBarrier ? (_wPlan != null ? "보기: 차수판 있음 (설계안)" : "보기: 차수판 설계안 계산 못 함") : "보기: 차수판 없음", _withBarrier ? Theme.Barrier : Theme.Danger));
        _head.Pills.Add((_w == null ? (_webErr != "" ? "판정 서버 연결 안 됨" : "판정 서버 확인 중") : "판정 서버 연결됨", _w == null ? Theme.Warn : Theme.Safe));
        _head.Pills.Add((_d.Reviewed ? "관리자 검토 완료" : "관리자 검토 전", _d.Reviewed ? Theme.Safe : Theme.Warn));
        _head.Invalidate();
        Text = $"침수 해석 대시보드 — {AddressText()}";
    }

    async Task LoadAddress()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bid = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/lookup?gid={_webId}")).RootElement.GetProperty("bid").GetInt32();
            var b = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/building/{bid}?mode=live")).RootElement;
            var addr = b.GetProperty("address").GetString() ?? "";
            if (b.TryGetProperty("road", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("road", out var road) && road.GetString() is { Length: > 0 } rs)
                addr += $"  (도로명 {rs}{(r.TryGetProperty("building", out var bn) && bn.GetString() is { Length: > 0 } bs ? $" · {bs}" : "")})";
            _addr = addr;
        }
        catch (Exception ex)
        {
            Log.Warn($"대시보드 주소 조회 실패 ({_webId}): {ex.Message}");
            if (_d.Jibun == "") _addr = "주소 모름 (판정 서버가 꺼져 있음)";
        }
        if (!IsDisposed) UpdateHeader();
    }

    void Bind(DashData d)
    {
        _d = d;
        UpdateHeader();
        FillGrid();
        FillGrade();
        FillOpenings();
        _warn.Text = d.Warnings != "" ? d.Warnings : "AI 판정 검증에서 오류·경고 없음";
        if (d.Warnings != "") { if (!_tabs.TabPages.Contains(_warnTab)) _tabs.TabPages.Add(_warnTab); } else _tabs.TabPages.Remove(_warnTab);
        UpdateKpis();
        _section.Invalidate(); _chart.Invalidate(); _graph.Invalidate();
    }

    void UpdateKpis()
    {
        var sc = _d.Scenario;
        int nodes = sc?["nodes"]?.AsArray().Count ?? 0, links = sc?["links"]?.AsArray().Count ?? 0, doors = sc?["doors"]?.AsArray().Count ?? 0;
        _kpi[0].Set(sc == null ? "판정 없음" : $"노드 {nodes} · 연결 {links}", sc == null ? "[AI 재판정]을 누르세요" : $"판정 대상 세대 문 {doors}개", sc == null ? Theme.Muted : Theme.Accent);

        if (_w != null && _w.HD.Length > 0)
        {
            var (pt, pd) = _w.Peak();
            _kpi[1].Set($"{pd:0.00} m", $"{_w.Clock(pt)} 최고 (기준 {_w.Origin:HH:mm} · 60분 예측 포함)", pd >= 0.3 ? Theme.Danger : pd >= 0.1 ? Theme.Warn : Theme.Safe);
        }
        else _kpi[1].Set("-", _webErr != "" ? "판정 서버에 연결하지 못함" : "불러오는 중…", Theme.Muted);

        string T(JsonElement x) => x.ValueKind == JsonValueKind.Number ? $"{x.GetDouble():+0.0;-0.0}분" : "";
        if (_w != null && _w.Raw.TryGetProperty("scenario_a", out var a) && a.ValueKind == JsonValueKind.Object)
        {
            bool fl = a.GetProperty("flooded").GetBoolean();
            var first = a.TryGetProperty("first_opening", out var fo) && fo.ValueKind == JsonValueKind.String ? fo.GetString() : "";
            _kpi[2].Set(fl ? $"유입 {T(a.GetProperty("t_A_flood_min"))}" : "유입 없음",
                        fl ? $"처음 넘는 개구부 {first}" : $"개구부 {a.GetProperty("openings").GetArrayLength()}곳 모두 안전 · {(a.GetProperty("barrier_any").GetBoolean() ? "차수판 있음" : "차수판 없음")}",
                        fl ? Theme.Danger : Theme.Safe);
        }
        else _kpi[2].Set("-", "자료 없음", Theme.Muted);

        if (_w != null && _w.Raw.TryGetProperty("scenario_b", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("t_block_min", out var tb))
        {
            bool blocked = tb.ValueKind == JsonValueKind.Number;
            var fd = b.TryGetProperty("first_blocked_door", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : "";
            var tin = b.GetProperty("t_inflow_min");
            _kpi[3].Set(blocked ? $"막힘 {T(tb)}" : tin.ValueKind == JsonValueKind.Number ? "유입 · 막힘 없음" : "유입 없음",
                        blocked ? $"{fd} 문 앞 수심 ≥ 막힘 기준 · 유입 {T(tin)}" : tin.ValueKind == JsonValueKind.Number ? $"유입 {T(tin)} · 문 앞 막힘 기준 미달" : "바깥 물이 유입구 턱을 넘지 않음",
                        blocked ? Theme.Danger : tin.ValueKind == JsonValueKind.Number ? Theme.Warn : Theme.Safe);
        }
        else _kpi[3].Set("-", "웹에 시나리오 B 자료 없음 — [웹에 반영]", Theme.Muted);
        // 반대 보기와 비교 (차수판 효과)
        var other = _w == _wNone ? _wPlan : _wNone;
        if (_w != null && other != null && other != _w)
        {
            string lab = _w == _wNone ? "차수판 있으면" : "차수판 없으면";
            if (_w.A is JsonElement a1 && other.A is JsonElement a2)
            {
                var t2 = a2.GetProperty("t_A_flood_min");
                _kpi[2].Sub += $"\n{lab}: {(t2.ValueKind == JsonValueKind.Number ? $"유입 {T(t2)}" : "유입 없음")}";
            }
            if (_w.B is JsonElement b1 && other.B is JsonElement b2 && b1.TryGetProperty("t_block_min", out var x1) && b2.TryGetProperty("t_block_min", out var x2))
            {
                string diff = x1.ValueKind == JsonValueKind.Number && x2.ValueKind == JsonValueKind.Number ? $" ({x2.GetDouble() - x1.GetDouble():+0;-0}분)" : "";
                _kpi[3].Sub += $"\n{lab}: {(x2.ValueKind == JsonValueKind.Number ? $"막힘 {T(x2)}{diff}" : "막히지 않음")}";
            }
            _kpi[2].Invalidate(); _kpi[3].Invalidate();
        }

        BarrierKpi();
        int hi = _d.Rows.Count(r => r.Conf == "높음"), md = _d.Rows.Count(r => r.Conf == "중간"), lo = _d.Rows.Count(r => r.Conf == "낮음");
        int tot = hi + md + lo;
        _kpi[5].Set(tot == 0 ? "-" : $"{100.0 * hi / tot:0}% 높음", tot == 0 ? "AI 판정 없음" : $"높음 {hi} · 중간 {md} · 낮음 {lo}  (관리자 확정 {_d.Rows.Count(r => r.Locked)})",
                    tot == 0 ? Theme.Muted : lo > 0 ? Theme.Warn : Theme.Safe);

    }

    // ---------- 차수판 설계 ----------
    async Task FetchBarrier()
    {
        _barHead.Text = "차수판 설계 계산 중… (2022-08-08 재생 전체에서 건물 앞 최고 수심을 찾습니다)";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var r = await http.PostAsync($"{AnalyzeCommand.Server}/api/revit/barrier-plan",
                new StringContent(new JsonObject { ["web_id"] = _webId }.ToJsonString(), Encoding.UTF8, "application/json"));
            var body = await r.Content.ReadAsStringAsync();
            if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)r.StatusCode} {body}");
            _plan = JsonDocument.Parse(body).RootElement.Clone();
            _planErr = "";
        }
        catch (Exception ex) { _plan = null; _planErr = ex.Message; Log.Warn($"대시보드 차수판 설계 조회 실패 ({_webId}): {ex.Message}"); }
        if (IsDisposed) return;
        FillBarrier();
        UpdateKpis();
        _chart.Invalidate();
    }

    static double? Num(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>차수판 설계 높이 = 설계 수위(재생 전체 최고 수심) + 여유고 (지면 기준, m).</summary>
    double? DesignTop() => _plan is JsonElement p && p.TryGetProperty("design", out var d) && Num(d, "peak_depth_m") is double pk ? pk + (Num(d, "freeboard_m") ?? 0) : null;

    void BarrierKpi()
    {
        if (_plan is not JsonElement p) { _kpi[4].Set("-", _planErr != "" ? "판정 서버에서 계산하지 못함" : "계산 중…", Theme.Muted); return; }
        var items = p.GetProperty("items").EnumerateArray().ToList();
        int need = items.Count(i => (Num(i, "required_m") ?? 0) > 0);
        int ok = items.Count(i => (Num(i, "required_m") ?? 0) > 0 && (Num(i, "existing_barrier_m") ?? 0) >= (Num(i, "required_m") ?? 0) - 1e-6);
        int shortN = items.Count(i => (Num(i, "short_m") ?? 0) > 0);
        var d = p.GetProperty("design");
        var sub = $"최고 수심 {Num(d, "peak_depth_m"):0.00} m + 여유고 {Num(d, "freeboard_m"):0.00} m · 필요 {need}곳 중 충분 {ok}곳";
        if (need == 0) _kpi[4].Set("필요 없음", sub, Theme.Safe);
        else if (shortN > 0) _kpi[4].Set($"높이 부족 {shortN}곳", sub + " · 최대 높이 초과", Theme.Danger);
        else if (ok < need) _kpi[4].Set($"설치 필요 {need - ok}곳", sub, Theme.Warn);
        else _kpi[4].Set($"{ok}곳 모두 충분", sub, Theme.Safe);
    }

    void FillBarrier()
    {
        SetCols(_barGrid, ("구분", 34), ("위치", 52), ("종류", 60), ("턱 (m)", 44), ("기존 (m)", 46), ("필요 (m)", 46), ("계획 (m)", 46), ("윗변 (m)", 46),
                ("부족 (m)", 46), ("상태", 90), ("설치 방식", 90), ("대피로", 40), ("수압 (kN/m)", 50), ("관리 주체", 100));
        SetCols(_barVerify, ("검증 (설치 전 → 후)", 120), ("설치 전", 70), ("설치 후", 70), ("효과", 70));
        if (_plan is not JsonElement p)
        {
            _barHead.Text = _planErr != "" ? $"판정 서버({AnalyzeCommand.Server})에서 차수판 설계를 계산하지 못함: {_planErr}" : "계산 중…";
            _barNote.Text = "";
            return;
        }
        var d = p.GetProperty("design");
        DateTime.TryParse(d.TryGetProperty("origin", out var o) ? o.GetString() : "", out var origin);
        DateTime.TryParse(d.TryGetProperty("peak_at", out var pa) ? pa.GetString() : "", out var peakAt);
        double peak = Num(d, "peak_depth_m") ?? 0, fb = Num(d, "freeboard_m") ?? 0;
        _barHead.Text = $"설계 기준: {d.GetProperty("storm").GetString()} 전체에서 건물 앞 수심이 가장 높을 때 — 최고 {peak:0.00} m ({peakAt:HH:mm}) + 여유고 {fb:0.00} m " +
                        $"= 설계 높이 {peak + fb:0.00} m (지면 기준, {Num(d, "step_m"):0.00} m 단위로 올림)\r\n" +
                        $"차수판 윗변을 이 높이보다 높게 · 최대 높이: 대피로(출입구) {Num(d, "max_egress_m"):0.00} m, 창 {Num(d, "max_window_m"):0.00} m (임시값) · 개구부 자료 {d.GetProperty("openings_source").GetString()}";
        foreach (var it in p.GetProperty("items").EnumerateArray())
        {
            string M(string k) => Num(it, k) is double v ? $"{v:0.00}" : "-";
            int i = _barGrid.Rows.Add(it.GetProperty("category").GetString() == "A" ? "A" : "B", it.GetProperty("id").GetString(), it.GetProperty("kind_ko").GetString(),
                M("crest_m"), M("existing_barrier_m"), M("required_m"), M("plan_m"), M("top_m"), (Num(it, "short_m") ?? 0) > 0 ? M("short_m") : "-",
                it.GetProperty("status").GetString(), it.GetProperty("mount").GetString(), it.GetProperty("egress").GetBoolean() ? "예" : "", M("load_kn_per_m"), it.GetProperty("owner").GetString());
            var st = it.GetProperty("status").GetString() ?? "";
            var c = _barGrid.Rows[i].Cells["상태"];
            c.Style.Font = Theme.F(9f, Drawing.FontStyle.Bold);
            c.Style.ForeColor = st.Contains("초과") ? Theme.Danger : st.Contains("설치") ? Theme.Warn : Theme.Safe;
            if ((Num(it, "short_m") ?? 0) > 0) { _barGrid.Rows[i].Cells["부족 (m)"].Style.ForeColor = Theme.Danger; _barGrid.Rows[i].DefaultCellStyle.BackColor = Drawing.Color.FromArgb(255, 240, 236); }
        }
        if (p.TryGetProperty("verify", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            string Clock(JsonElement x) => x.ValueKind == JsonValueKind.Number ? (origin == default ? $"{x.GetDouble():+0}분" : origin.AddMinutes(x.GetDouble()).ToString("HH:mm")) : "없음";
            var fa = v.GetProperty("a_flooded_before").GetArrayLength(); var fa2 = v.GetProperty("a_flooded_after").GetArrayLength();
            int k = _barVerify.Rows.Add("A · 물이 넘는 창·문", $"{fa}곳", $"{fa2}곳", fa > fa2 ? $"{fa - fa2}곳 막음" : fa == 0 ? "원래 안전" : "변화 없음");
            _barVerify.Rows[k].Cells["효과"].Style.ForeColor = fa2 == 0 ? Theme.Safe : Theme.Danger;
            if (v.TryGetProperty("b", out var b) && b.ValueKind == JsonValueKind.Object)
            {
                var be = b.GetProperty("before"); var af = b.GetProperty("after");
                foreach (var (key, label) in new[] { ("t_inflow_min", "B · 지하 유입 시작"), ("t_arrive_min", "B · 세대 문 앞 도달"), ("t_block_min", "B · 세대 문 막힘") })
                {
                    var x0 = be.GetProperty(key); var x1 = af.GetProperty(key);
                    string eff = x1.ValueKind != JsonValueKind.Number ? (x0.ValueKind == JsonValueKind.Number ? "막음" : "-")
                               : x0.ValueKind == JsonValueKind.Number ? (x1.GetDouble() - x0.GetDouble() > 0.5 ? $"{x1.GetDouble() - x0.GetDouble():0}분 늦춤" : "변화 없음") : "-";
                    int r = _barVerify.Rows.Add(label, Clock(x0), Clock(x1), eff);
                    _barVerify.Rows[r].Cells["효과"].Style.ForeColor = eff == "막음" || eff.EndsWith("늦춤") ? Theme.Safe : eff == "변화 없음" ? Theme.Danger : Theme.Muted;
                }
            }
            else _barVerify.Rows.Add("B · 시나리오 B 자료 없음", "", "", "");
            foreach (WinForms.DataGridViewRow row in _barVerify.Rows) row.Cells["효과"].Style.Font = Theme.F(9f, Drawing.FontStyle.Bold);
        }
        _barNote.Text = string.Join("\r\n", p.GetProperty("summary").EnumerateArray().Select(x => "· " + x.GetString())) +
                        "\r\n[차수판 설계 실행] = 계획 확인 창에서 고른 위치에 Revit 차수판을 놓고 웹에 다시 반영";
    }

    // ---------- 표 ----------
    static readonly string[] Cols = { "요소ID", "종류", "역할", "ID", "표고(m)", "총면적(m²)", "제외(m²)", "유효(m²)", "폭(m)", "턱·막힘(m)", "덮개·열림", "확신도", "확정", "근거" };

    void FillGrid()
    {
        _grid.Columns.Clear();
        foreach (var c in Cols)
        {
            WinForms.DataGridViewColumn col = c == "확정" ? new WinForms.DataGridViewCheckBoxColumn() : new WinForms.DataGridViewTextBoxColumn();
            col.Name = c; col.HeaderText = c;
            col.FillWeight = c switch { "근거" => 340, "ID" => 130, "종류" or "역할" => 70, "확정" => 40, "덮개·열림" => 80, _ => 60 };
            col.MinimumWidth = c == "근거" ? 200 : 50;
            col.ReadOnly = c is "요소ID" or "종류" or "역할" or "ID" or "제외(m²)" or "총면적(m²)" or "확신도" or "근거";
            _grid.Columns.Add(col);
        }
        var rf = _roleFilter.SelectedItem as string ?? "전체";
        var cf = _confFilter.SelectedItem as string ?? "전체";
        foreach (var r in _d.Rows.Where(r => (rf == "전체" || r.Role == rf) && (cf == "전체" || r.Conf == cf)))
        {
            int i = _grid.Rows.Add(r.Id, r.Kind, r.Role, r.Fid, r.Elev, r.Total, r.Excl, r.Eff, r.Width, r.Crest, r.CoverOrSwing, r.Conf, r.Locked, r.Reason);
            _grid.Rows[i].Tag = r;
            var role = _grid.Rows[i].Cells["역할"];
            role.Style.ForeColor = r.Role switch { "저류노드" => Theme.Accent, "계단" or "연결" => Drawing.Color.FromArgb(200, 120, 0), "문" => Theme.Danger, _ => Theme.Muted };
            role.Style.Font = Theme.F(9f, Drawing.FontStyle.Bold);
            var conf = _grid.Rows[i].Cells["확신도"];
            conf.Style.ForeColor = r.Conf switch { "높음" => Theme.Safe, "중간" => Theme.Warn, "낮음" => Theme.Danger, _ => Theme.Muted };
            if (r.Conf == "낮음" || r.CoverOrSwing == "불확실" || r.CoverOrSwing == "미상")
                _grid.Rows[i].DefaultCellStyle.BackColor = Drawing.Color.FromArgb(255, 238, 220);
        }
    }

    static void SetCols(WinForms.DataGridView g, params (string Name, int Weight)[] cols)
    {
        g.Columns.Clear();
        using var hf = Theme.F(9f, Drawing.FontStyle.Bold);
        foreach (var (n, w) in cols)
            g.Columns.Add(new WinForms.DataGridViewTextBoxColumn { Name = n, HeaderText = n, FillWeight = w, SortMode = WinForms.DataGridViewColumnSortMode.NotSortable,
                                                                   MinimumWidth = WinForms.TextRenderer.MeasureText(n, hf).Width + Theme.P(14) });
    }

    static void Badge(WinForms.DataGridViewCell c, bool? ok, string? text = null)
    {
        c.Value = text ?? (ok == true ? "✔ 일치" : ok == false ? "✘ 다름" : "—");
        c.Style.ForeColor = ok == true ? Theme.Safe : ok == false ? Theme.Danger : Theme.Muted;
        c.Style.Font = Theme.F(9f, Drawing.FontStyle.Bold);
    }

    void FillGrade()
    {
        if (_d.GradingJson is not JsonElement g) { _tabs.TabPages.Remove(_gradeTab); return; }
        if (!_tabs.TabPages.Contains(_gradeTab)) _tabs.TabPages.Add(_gradeTab);
        SetCols(_gradeGrid, ("항목", 160), ("AI 판정", 120), ("자동 생성 정답", 120), ("결과", 70));
        foreach (var r in DashData.GradeRows(g))
        {
            int i = _gradeGrid.Rows.Add(r.Item, r.Ai, r.Truth, "");
            Badge(_gradeGrid.Rows[i].Cells["결과"], r.Ok);
        }
    }

    void FillOpenings()
    {
        SetCols(_aGrid, ("구분", 40), ("개구부 · 하단 · 폭 · 차수판", 400));
        foreach (var s in _d.OpeningsA) _aGrid.Rows.Add(s.StartsWith("[웹") ? "웹 입력" : s.StartsWith("창") ? "창" : "문", s);
        if (_d.OpeningsA.Count == 0) _aGrid.Rows.Add("-", "가져온 지표수 입구(창·문)가 없음");
    }

    void FillWebGrid()
    {
        SetCols(_webGrid, ("시나리오", 60), ("대상", 120), ("조건", 150), ("유입 · 도달", 80), ("침수 · 막힘", 80), ("상태", 70));
        if (_w == null) { _webGrid.Rows.Add("-", _webErr != "" ? $"판정 서버({AnalyzeCommand.Server})에 연결하지 못함: {_webErr}" : "불러오는 중…", "", "", "", ""); return; }
        string T(JsonElement x) => x.ValueKind == JsonValueKind.Number ? $"{x.GetDouble():+0.0;-0.0}분" : "미도달";
        void State(int i, bool bad, bool warn = false) => Badge(_webGrid.Rows[i].Cells["상태"], null, bad ? "위험" : warn ? "주의" : "안전");
        var r = _w.Raw;
        if (r.TryGetProperty("scenario_a", out var a) && a.ValueKind == JsonValueKind.Object)
            foreach (var o in a.GetProperty("openings").EnumerateArray())
            {
                var tf = o.GetProperty("t_A_flood_min");
                var cond = $"하단 {o.GetProperty("sill_elev_m").GetDouble():0.00} m" +
                           (o.TryGetProperty("barrier_installed", out var bi) && bi.GetBoolean() ? $" · 차수판 윗변 {o.GetProperty("barrier_top_elev_m").GetDouble():0.00} m" : "");
                int i = _webGrid.Rows.Add("A · 개구부", o.GetProperty("id").GetString(), cond, "", T(tf), "");
                Badge(_webGrid.Rows[i].Cells["상태"], null, tf.ValueKind == JsonValueKind.Number ? "침수" : "안전");
                _webGrid.Rows[i].Cells["상태"].Style.ForeColor = tf.ValueKind == JsonValueKind.Number ? Theme.Danger : Theme.Safe;
            }
        if (r.TryGetProperty("scenario_b", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("doors", out var ds))
        {
            int i = _webGrid.Rows.Add("B · 유입구", "건물 출입구", "바깥 수위 > 유입구 턱", T(b.GetProperty("t_inflow_min")), "", "");
            Badge(_webGrid.Rows[i].Cells["상태"], null, b.GetProperty("t_inflow_min").ValueKind == JsonValueKind.Number ? "유입" : "없음");
            _webGrid.Rows[i].Cells["상태"].Style.ForeColor = b.GetProperty("t_inflow_min").ValueKind == JsonValueKind.Number ? Theme.Warn : Theme.Safe;
            foreach (var d in ds.EnumerateArray())
            {
                var blk = d.GetProperty("t_block_min");
                int k = _webGrid.Rows.Add("B · 세대 문", $"{d.GetProperty("id").GetString()} {d.GetProperty("unit").GetString()} @{d.GetProperty("node").GetString()}",
                    $"{d.GetProperty("swing").GetString()} · 막힘 기준 {d.GetProperty("block_depth_m").GetDouble():0.00} m", T(d.GetProperty("t_arrive_min")), T(blk), "");
                Badge(_webGrid.Rows[k].Cells["상태"], null, blk.ValueKind == JsonValueKind.Number ? "막힘" : d.GetProperty("t_arrive_min").ValueKind == JsonValueKind.Number ? "물 도달" : "안전");
                _webGrid.Rows[k].Cells["상태"].Style.ForeColor = blk.ValueKind == JsonValueKind.Number ? Theme.Danger : d.GetProperty("t_arrive_min").ValueKind == JsonValueKind.Number ? Theme.Warn : Theme.Safe;
            }
        }
        else _webGrid.Rows.Add("B", "웹에 시나리오 B 자료 없음 — [웹에 반영 · 3D 보기] 후 새로고침", "", "", "", "");
    }

    /// <summary>표에서 고친 값 → 매개변수 (+ FL_관리자확정 = 예).</summary>
    void OnEdit(int row, int col)
    {
        if (row < 0 || _grid.Rows[row].Tag is not Row r) return;
        var name = _grid.Columns[col].Name;
        var text = Convert.ToString(_grid.Rows[row].Cells[col].Value)?.Trim() ?? "";
        var isDoor = r.Role == "문";
        string? param = name switch
        {
            "표고(m)" when r.Role == "저류노드" => "FL_바닥표고_m",
            "유효(m²)" => "FL_유효면적_m2",
            "폭(m)" => "FL_폭B_m",
            "턱·막힘(m)" => isDoor ? "FL_막힘기준수심_m" : "FL_턱상단표고_m",
            "덮개·열림" => isDoor ? "FL_열림방향" : "FL_상부덮개",
            "확정" => SharedParams.FlLocked,
            _ => null,
        };
        if (param == null) return;
        JsonElement val;
        if (param == SharedParams.FlLocked) val = JsonDocument.Parse(_grid.Rows[row].Cells[col].Value is true ? "true" : "false").RootElement;
        else if (param.EndsWith("_m") || param.EndsWith("_m2"))
        {
            if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
            { WinForms.MessageBox.Show($"숫자를 입력하세요: {text}"); return; }
            val = JsonDocument.Parse(v.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement;
        }
        else
        {
            var allowed = isDoor ? new[] { "바깥여닫이", "안여닫이", "미상" } : new[] { "있음", "없음", "부분", "불확실" };
            if (!allowed.Contains(text)) { WinForms.MessageBox.Show($"허용값: {string.Join(" / ", allowed)}"); return; }
            val = JsonDocument.Parse(JsonSerializer.Serialize(text)).RootElement;
        }
        var id = r.Id;
        Run(ui =>
        {
            var doc = ui.ActiveUIDocument.Document;
            using var t = new Transaction(doc, "침수위험: 대시보드 수정"); t.Start();
            var e = doc.GetElement(new ElementId(id));
            SharedParams.SetFl(e, param, val);
            if (param == "FL_열림방향")                          // 열림 방향을 바꾸면 막힘 기준도 같이 (G-12: 0.26 / 0.47, 미상 0.26)
                SharedParams.SetFl(e, "FL_막힘기준수심_m", JsonDocument.Parse(text == "안여닫이" ? "0.47" : "0.26").RootElement);
            if (param != SharedParams.FlLocked) SharedParams.SetBool(e, SharedParams.FlLocked, true);
            t.Commit();
            Log.Info($"대시보드 수정 {id} {param} = {val}");
        });
    }

    static void Select(UIApplication ui, long id)
    {
        var uidoc = ui.ActiveUIDocument;
        var eid = new ElementId(id);
        uidoc.Selection.SetElementIds(new List<ElementId> { eid });
        try { uidoc.ShowElements(eid); } catch (Exception ex) { Log.Warn("확대 실패: " + ex.Message); }
    }

    // ---------- 시간 ----------
    (double T0, double T1) TimeRange()
    {
        if (_w == null) return (0, 60);
        double t1 = _w.HT.Length > 0 ? _w.HT[^1] : 60;
        double t0 = Math.Max(_w.HT.Length > 0 ? _w.HT[0] : -120, -180);           // 3시간 전부터 (너무 길면 단면 변화가 안 보임)
        return (t0, t1);
    }
    double SliderToT(int v) { var (a, b) = TimeRange(); return a + (b - a) * v / 100.0; }

    void SetTime(double t, bool fromSlider = false)
    {
        var (a, b) = TimeRange();
        _t = Math.Clamp(t, a, b);
        if (!fromSlider) _slider.Value = (int)Math.Round(Math.Clamp((_t - a) / Math.Max(1e-6, b - a) * 100, 0, 100));
        _clock.Text = _w == null ? "" : $"{_w.Clock(_t)}  ({_t:+0;-0}분)";
        _section.Invalidate(); _chart.Invalidate();
    }

    void TogglePlay()
    {
        if (_timer.Enabled) { _timer.Stop(); _play.Text = "▶ 재생"; return; }
        if (_w == null) return;
        var (a, b) = TimeRange();
        if (_t >= b - 0.5) SetTime(a);
        _timer.Start(); _play.Text = "■ 멈춤";
    }

    void StyleToggle()
    {
        foreach (var (btn, on, c) in new[] { (_btnNone, !_withBarrier, Theme.Danger), (_btnPlan, _withBarrier, Theme.Barrier) })
        {
            btn.BackColor = on ? c : Drawing.Color.White;
            btn.ForeColor = on ? Drawing.Color.White : Theme.Muted;
            btn.FlatAppearance.BorderColor = on ? c : Theme.Line;
        }
    }

    /// <summary>차수판 없음 / 있음(설계안) 보기 전환 — 두 계산은 이미 받아 두었으므로 바로 바뀐다.</summary>
    void SetBarrierView(bool with)
    {
        _withBarrier = with;
        StyleToggle();
        _w = with ? (_wPlan ?? _wNone) : _wNone;
        FillWebGrid();
        UpdateHeader();
        UpdateKpis();
        _section.Invalidate(); _chart.Invalidate();
    }

    async Task FetchWeb()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var lk = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/lookup?gid={_webId}")).RootElement;
            var bid = lk.GetProperty("bid").GetInt32();
            var q = "mode=live";
            if (_webMode.SelectedIndex > 0)                              // 재생 단계 = 18:00부터 분 ÷ 서버 재생 간격 (서버 설정이 바뀌어도 같은 시각)
            {
                var cfg = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/config")).RootElement;
                int stepMin = cfg.TryGetProperty("replay_step_minutes", out var sm) ? sm.GetInt32() : 10;
                q = $"mode=replay&step={(_webMode.SelectedIndex - 1) * ReplayItemMin / stepMin}";
            }
            async Task<WebResult> Get(string barrier) =>
                WebResult.Parse(JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/scenario/{bid}?{q}&barrier={barrier}")).RootElement);
            _wNone = await Get("none");
            try { _wPlan = await Get("plan"); }
            catch (Exception ex) { _wPlan = null; Log.Warn($"차수판 설계안 계산 실패 ({_webId}): {ex.Message}"); }
            _w = _withBarrier ? (_wPlan ?? _wNone) : _wNone;
            _webErr = "";
        }
        catch (Exception ex) { _w = _wNone = _wPlan = null; _webErr = ex.Message; Log.Warn($"대시보드 웹 결과 조회 실패 ({_webId}): {ex.Message}"); }
        if (IsDisposed) return;
        FillWebGrid();
        UpdateHeader();
        UpdateKpis();
        if (_w != null) SetTime(_w.HD.Length > 0 ? Math.Max(TimeRange().T0, _w.Peak().T) : 0);   // 처음엔 바깥 수심이 가장 높을 때
        else { _section.Invalidate(); _chart.Invalidate(); }
    }

    async Task Ingest()
    {
        using var d = new WinForms.OpenFileDialog { Filter = "교환 파일 (*.json)|*.json", Title = "웹에 반영할 내보낸 파일" };
        if (d.ShowDialog(this) != WinForms.DialogResult.OK) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var body = new JsonObject { ["path"] = d.FileName }.ToJsonString();
            var r = await http.PostAsync($"{AnalyzeCommand.Server}/api/revit/ingest", new StringContent(body, Encoding.UTF8, "application/json"));
            WinForms.MessageBox.Show(r.IsSuccessStatusCode ? "웹에 반영했습니다 (spaces.json · scenarios.json)." : $"반영 실패 {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
            await FetchWeb();
        }
        catch (Exception ex) { WinForms.MessageBox.Show("반영 실패: " + ex.Message); }
    }

    // ---------- 그림: 공통 ----------
    static void Prep(Drawing.Graphics g)
    {
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = Drawing.Text.TextRenderingHint.ClearTypeGridFit;
    }

    static void Center(Drawing.Graphics g, string s, Drawing.Font f, Drawing.Brush b, float cx, float y)
    {
        var w = g.MeasureString(s, f).Width;
        g.DrawString(s, f, b, cx - w / 2, y);
    }

    /// <summary>GROUND에서 연결을 따라가며 (연결, 하류 노드) 순서. 닿지 않는 노드는 뒤에.</summary>
    List<(JsonNode? Link, JsonNode? Node)> FlowOrder()
    {
        var sc = _d.Scenario!;
        var nodes = sc["nodes"]!.AsArray().Select(n => n!).ToList();
        var links = sc["links"]!.AsArray().Select(n => n!).ToList();
        var seq = new List<(JsonNode?, JsonNode?)>();
        var seen = new HashSet<string>();
        var cur = "GROUND";
        while (true)
        {
            var l = links.FirstOrDefault(x => (string?)x["from"] == cur && !seen.Contains((string?)x["to"] ?? ""));
            if (l == null) break;
            var to = (string?)l["to"] ?? "";
            seen.Add(to);
            seq.Add((l, nodes.FirstOrDefault(n => (string?)n["id"] == to)));
            cur = to;
        }
        foreach (var n in nodes.Where(n => !seen.Contains((string?)n["id"] ?? ""))) seq.Add((null, n));
        return seq;
    }

    // ---------- 그림: 물 흐름 단면도 ----------
    void DrawSection(Drawing.Graphics g, Drawing.Size size)
    {
        Prep(g);
        g.Clear(Drawing.Color.White);
        g.ScaleTransform(Theme.S, Theme.S);                                  // 100% 기준 좌표로 그리고 화면 배율만큼 키움
        size = new Drawing.Size((int)(size.Width / Theme.S), (int)(size.Height / Theme.S));
        using var f8 = Theme.FP(8f); using var f9 = Theme.FP(9f); using var f9b = Theme.FP(9f, Drawing.FontStyle.Bold); using var f10b = Theme.FP(10f, Drawing.FontStyle.Bold);
        using var muted = new Drawing.SolidBrush(Theme.Muted); using var text = new Drawing.SolidBrush(Theme.Text);
        if (_d.Scenario == null) { g.DrawString("AI 판정 결과가 없습니다 — [AI 재판정]을 누르면 물 흐름 단면도가 그려집니다.", f9, muted, 14, 14); return; }
        var seq = FlowOrder();
        var doors = _d.Scenario["doors"]!.AsArray().Select(n => n!).ToList();
        double F(JsonNode? n, string k) => n?[k] is JsonNode v ? (double)v : double.NaN;
        // 높이 범위
        var floors = seq.Where(s => s.Node != null).Select(s => F(s.Node, "floor_elev_m")).Where(z => !double.IsNaN(z)).ToList();
        double zMin = Math.Min(-0.5, (floors.Count > 0 ? floors.Min() : -1.5) - 0.45);
        double hOut = _w?.Outside(_t) ?? 0, hPeak = _w?.Peak().D ?? 0;
        double zMax = Math.Max(1.4, Math.Max(hPeak + 0.4, (floors.Count > 0 ? floors.Max() : 0) + 1.2));
        float L = 54, R = size.Width - 14, T = 34, B = size.Height - 46;
        if (R - L < 200 || B - T < 120) return;
        float Y(double z) => (float)(B - (z - zMin) / (zMax - zMin) * (B - T - 56) );   // 위 56px = 연결 이름 띠
        float Yc(double z) => Math.Max(Y(z), T + 52);                          // 방 윗면은 그림 영역 안으로
        // 가로 배치: 바깥 | (연결 | 노드)…
        float outW = (R - L) * 0.16f;
        var widths = new List<float>();
        float unit = 0;
        foreach (var (l, n) in seq)
        {
            widths.Add(l == null ? 0 : (string?)l["type"] == "계단" ? 1.4f : 0.45f);
            widths.Add(n == null ? 0 : (float)Math.Clamp(Math.Sqrt(Math.Max(4, F(n, "area_effective_m2"))) / 2.2, 1.2, 3.2));
        }
        unit = (R - L - outW) / Math.Max(1, widths.Sum());
        // 하늘 · 땅
        using (var sky = new Drawing.Drawing2D.LinearGradientBrush(new Drawing.RectangleF(L, T - 10, R - L, Y(0) - T + 10), Drawing.Color.FromArgb(232, 241, 252), Drawing.Color.White, 90f))
            g.FillRectangle(sky, L, T - 10, R - L, Y(0) - T + 10);
        using (var earth = new Drawing.Drawing2D.HatchBrush(Drawing.Drawing2D.HatchStyle.WideDownwardDiagonal, Drawing.Color.FromArgb(196, 178, 150), Theme.Earth))
            g.FillRectangle(earth, L, Y(0), R - L, B - Y(0) + 10);
        // 바깥 물
        using var water = new Drawing.SolidBrush(Drawing.Color.FromArgb(150, Theme.Water));
        using var waterLine = new Drawing.Pen(Drawing.Color.FromArgb(30, 100, 200), 1.6f);
        if (hOut > 0.002)
        {
            g.FillRectangle(water, L, Y(hOut), outW, Y(0) - Y(hOut));
            g.DrawLine(waterLine, L, Y(hOut), L + outW, Y(hOut));
        }
        g.DrawString("건물 앞 도로", f9b, text, L + 6, Y(0) + 6);
        g.DrawString($"바깥 수심 {hOut:0.00} m", f9b, new Drawing.SolidBrush(Drawing.Color.FromArgb(25, 90, 190)), L + 6, Math.Min(Y(hOut), Y(0)) - 20);
        using var concrete = new Drawing.SolidBrush(Theme.Concrete);
        using var room = new Drawing.SolidBrush(Theme.Room);
        using var edge = new Drawing.Pen(Drawing.Color.FromArgb(90, 98, 112), 1.4f);
        using var barrierB = new Drawing.SolidBrush(Theme.Barrier);
        using var linkText = new Drawing.SolidBrush(Drawing.Color.FromArgb(170, 95, 0));
        float x = L + outW;
        double prevFloor = 0, prevLevel = hOut > 0.002 ? hOut : double.NegativeInfinity;   // 바로 앞(상류) 공간의 수면 표고 — 처음은 바깥
        int k = 0, li = 0;
        using var leader = new Drawing.Pen(Drawing.Color.FromArgb(200, 150, 80)) { DashStyle = Drawing.Drawing2D.DashStyle.Dot };
        void LinkLabel(string t1, string t2, float cx, float targetY)          // 연결 이름은 위쪽 띠에 (번갈아 두 줄) + 점선 지시선
        {
            float ly = T - 4 + (li++ % 2) * 28;
            Center(g, t1, f8, linkText, cx, ly);
            Center(g, t2, f8, muted, cx, ly + 12);
            if (targetY > ly + 28) g.DrawLine(leader, cx, ly + 26, cx, targetY - 2);
        }
        foreach (var (l, n) in seq)
        {
            float lw = widths[k++] * unit, nw = widths[k++] * unit;
            if (l != null)
            {
                var type = (string?)l["type"] ?? "";
                double crest = F(l, "crest_elev_m"), bar = _w?.Bar("links", (string?)l["id"] ?? "") ?? (double.IsNaN(F(l, "barrier_m")) ? 0 : F(l, "barrier_m"));
                double nf = n != null ? F(n, "floor_elev_m") : prevFloor;
                if (type == "계단")
                {
                    double top = double.IsNaN(F(l, "top_elev_m")) ? prevFloor : F(l, "top_elev_m"), bot = double.IsNaN(F(l, "bottom_elev_m")) ? nf : F(l, "bottom_elev_m");
                    using var rp = new Drawing.Drawing2D.GraphicsPath();
                    rp.AddPolygon(new[] { new Drawing.PointF(x, Y(top)), new Drawing.PointF(x + lw, Y(bot)), new Drawing.PointF(x + lw, Yc(Math.Max(bot, 0) + 2.4)), new Drawing.PointF(x, Yc(Math.Max(top, 0) + 2.4)) });
                    var clip = g.Clip; g.SetClip(new Drawing.RectangleF(L, T - 10, R - L, B - T + 20)); g.FillPath(room, rp); g.Clip = clip;
                    // 계단 위 물: 엔진과 같이 계단을 경사판으로 보고, 하류 노드 수면이 계단을 잠근 만큼 채움 (stair_submergence)
                    double dn = n != null ? _w?.Node((string?)n["id"] ?? "", _t) ?? 0 : 0, wl = nf + dn;
                    if (dn > 0.002 && wl > bot && top > bot)
                    {
                        double frac = Math.Min(1, (top - wl) / (top - bot));
                        float xw = x + lw * (float)Math.Max(0, frac);
                        var wp = new List<Drawing.PointF> { new(x + lw, Y(wl)), new(x + lw, Y(bot)) };
                        if (wl < top) wp.Add(new(xw, Y(wl)));
                        else { wp.Add(new(x, Y(top))); wp.Add(new(x, Y(wl))); }
                        g.FillPolygon(water, wp.ToArray());
                        g.DrawLine(waterLine, wl < top ? xw : x, Y(wl), x + lw, Y(wl));
                        double sub = F(l, "plan_area_m2") * Math.Min(1, (wl - bot) / (top - bot));
                        if (!double.IsNaN(sub) && sub > 0.05)
                            using (var wb = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 80, 180)))
                                Center(g, $"잠긴 계단 +{sub:0.0} m²", f8, wb, (Math.Max(xw, x) + x + lw) / 2, Y(wl) - 14);
                    }
                    // 계단 디딤 (톱니)
                    int steps = Math.Max(3, (int)Math.Round((top - bot) / 0.18));
                    using var sp = new Drawing.Drawing2D.GraphicsPath();
                    var tp = new List<Drawing.PointF> { new(x, Y(top)) };
                    for (int i = 0; i < steps; i++)
                    {
                        float x1 = x + lw * (i + 1) / steps; double z1 = top - (top - bot) * (i + 1) / steps;
                        tp.Add(new(x1, Y(top - (top - bot) * i / steps))); tp.Add(new(x1, Y(z1)));
                    }
                    tp.Add(new(x + lw, Y(bot) + 10)); tp.Add(new(x, Y(top) + 10));
                    sp.AddPolygon(tp.ToArray());
                    g.FillPath(concrete, sp);
                    LinkLabel($"{(string?)l["id"]} 계단", $"폭 {F(l, "width_m"):0.00} m", x + lw / 2, Y((top + bot) / 2) - 4);
                }
                else
                {
                    // 유입구·턱: 턱 블록 (+ 차수판)
                    double baseZ = type == "유입구" ? Math.Min(0, nf) : Math.Min(prevFloor, nf);
                    if (type != "유입구") g.FillRectangle(room, x, Yc(baseZ + 2.4), lw, Y(baseZ) - Yc(baseZ + 2.4));   // 실내 턱: 방 공간을 이어서
                    g.FillRectangle(concrete, x, Y(crest), lw, Y(baseZ) - Y(crest) + 8);
                    g.DrawRectangle(edge, x, Y(crest), lw, Y(baseZ) - Y(crest));
                    // 턱 위 물: 양쪽이 다 턱(+차수판)보다 높으면 낮은 쪽 수면까지 이어지고, 한쪽만 높으면 넘쳐 흐르는 얇은 물 (월류 수심 ≈ 2/3 H)
                    double top = crest + bar;
                    double dn = n != null ? _w?.Node((string?)n["id"] ?? "", _t) ?? 0 : 0, dnL = dn > 0.002 ? nf + dn : double.NegativeInfinity;
                    double hi = Math.Max(prevLevel, dnL), lo = Math.Min(prevLevel, dnL);
                    double wlk = lo > top ? lo : hi > top ? top + (hi - top) * 2 / 3 : double.NaN;
                    if (!double.IsNaN(wlk))
                    {
                        g.FillRectangle(water, x, Y(wlk), lw, Y(top) - Y(wlk));
                        g.DrawLine(waterLine, x, Y(wlk), x + lw, Y(wlk));
                    }
                    if (bar > 0) { g.FillRectangle(barrierB, x + lw * 0.3f, Y(crest + bar), lw * 0.4f, Y(crest) - Y(crest + bar)); }
                    LinkLabel($"{(string?)l["id"]} {type}", $"턱 {crest:0.00} m" + (bar > 0 ? $" +차수판 {bar:0.00}" : ""), x + lw / 2, Y(crest + bar));
                }
                x += lw;
            }
            if (n != null)
            {
                double fz = F(n, "floor_elev_m");
                var id = (string?)n["id"] ?? "";
                // 방 (바닥 ~ 바닥 + 2.4m)
                g.FillRectangle(room, x, Yc(fz + 2.4), nw, Y(fz) - Yc(fz + 2.4));
                // 물
                double d = _w?.Node(id, _t) ?? 0;
                if (d > 0.002)
                {
                    g.FillRectangle(water, x, Y(fz + d), nw, Y(fz) - Y(fz + d));
                    g.DrawLine(waterLine, x, Y(fz + d), x + nw, Y(fz + d));
                }
                // 바닥 슬래브 · 천장선
                g.FillRectangle(concrete, x, Y(fz), nw, 9);
                using (var thin = new Drawing.Pen(Drawing.Color.FromArgb(200, 205, 214)) { DashStyle = Drawing.Drawing2D.DashStyle.Dash })
                    g.DrawLine(thin, x, Yc(fz + 2.4), x + nw, Yc(fz + 2.4));
                // 세대 문
                var nd = doors.Where(q => (string?)q["node"] == id).ToList();
                for (int i = 0; i < nd.Count; i++)
                {
                    var q = nd[i];
                    double blk = double.IsNaN(F(q, "block_depth_m")) ? 0.26 : F(q, "block_depth_m");
                    double du = _w?.Unit((string?)q["id"] ?? "", _t) ?? 0;          // 세대 안 (문틈 누수)
                    bool blocked = d - du >= blk;                                     // 서버와 같게: 문 앞과 세대 안 수위차
                    float dw = 12, dx = x + nw * (i + 1) / (nd.Count + 1) - dw / 2;
                    var rr = new Drawing.RectangleF(dx, Yc(fz + 2.05), dw, Y(fz) - Yc(fz + 2.05));
                    using (var db = new Drawing.SolidBrush(Drawing.Color.FromArgb(blocked ? 90 : 35, Theme.Danger))) g.FillRectangle(db, rr);
                    using (var dp = new Drawing.Pen(Theme.Danger, blocked ? 2.4f : 1.3f)) g.DrawRectangle(dp, rr.X, rr.Y, rr.Width, rr.Height);
                    using (var bl = new Drawing.Pen(Theme.Danger, 1.2f) { DashStyle = Drawing.Drawing2D.DashStyle.Dash })
                        g.DrawLine(bl, dx - 7, Y(fz + blk), dx + dw + 7, Y(fz + blk));
                    using var idB = new Drawing.SolidBrush(Theme.Danger);
                    Center(g, (string?)q["id"] ?? "", f8, idB, dx + dw / 2, rr.Y - 14);
                    if (blocked) Center(g, "막힘", f9b, idB, dx + dw / 2, rr.Y - 29);
                    if (du > 0.005)
                        using (var ub = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 80, 180)))
                            Center(g, $"세대 안 {du * 100:0}cm", f8, ub, dx + dw / 2, Y(fz) - 14);
                }
                // 이름 · 표고 · 수심
                Center(g, $"{id} {(string?)n["name"]}", f9b, text, x + nw / 2, Y(fz) + 12);
                Center(g, $"바닥 {fz:0.00} m · {F(n, "area_effective_m2"):0.0} m²", f8, muted, x + nw / 2, Y(fz) + 27);
                if (d > 0.01)
                    using (var wb = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 80, 180)))
                        g.DrawString($"수심 {d:0.00} m", f8, wb, x + 3, Y(fz + d) - 14);
                prevFloor = fz;
                prevLevel = d > 0.002 ? fz + d : double.NegativeInfinity;
                x += nw;
            }
        }
        // 지면선 · 높이 눈금
        using (var gl = new Drawing.Pen(Drawing.Color.FromArgb(120, 95, 60), 2f)) g.DrawLine(gl, L, Y(0), L + outW, Y(0));
        using var tick = new Drawing.Pen(Theme.Line);
        for (double z = Math.Ceiling(zMin * 2) / 2; z <= zMax; z += 0.5)
        {
            g.DrawLine(tick, L - 5, Y(z), L, Y(z));
            var s = Math.Abs(z) < 1e-9 ? "지면 0" : $"{z:0.0}";
            g.DrawString(s, f8, muted, L - 8 - g.MeasureString(s, f8).Width, Y(z) - 7);
        }
        g.DrawString("표고 (m, 지면 = 0)", f8, muted, 6, 8);
        // 범례
        float lx = R - 330, lyy = 8;
        void Leg(Drawing.Color c, string s) { using var b = new Drawing.SolidBrush(c); g.FillRectangle(b, lx, lyy + 3, 12, 10); g.DrawString(s, f8, muted, lx + 15, lyy); lx += g.MeasureString(s, f8).Width + 26; }
        Leg(Drawing.Color.FromArgb(150, Theme.Water), "물"); Leg(Theme.Concrete, "바닥·턱·계단"); Leg(Theme.Barrier, "차수판"); Leg(Theme.Danger, "세대 문 (점선 = 막힘 기준)");
        if (_w == null) g.DrawString("판정 서버 결과가 없어 물은 표시하지 않음", f8, muted, L, B + 26);
        else g.DrawString($"기준 {_w.Origin:yyyy-MM-dd HH:mm} · 현재 {_w.Clock(_t)} — ▶ 재생으로 시간에 따라 물이 차오르는 과정을 봅니다", f8, muted, L, B + 26);
    }

    // ---------- 그림: 수심 시계열 ----------
    void DrawChart(Drawing.Graphics g, Drawing.Size size)
    {
        Prep(g);
        g.Clear(Drawing.Color.White);
        g.ScaleTransform(Theme.S, Theme.S);                                  // 100% 기준 좌표로 그리고 화면 배율만큼 키움
        size = new Drawing.Size((int)(size.Width / Theme.S), (int)(size.Height / Theme.S));
        using var f8 = Theme.FP(8f); using var f8b = Theme.FP(8f, Drawing.FontStyle.Bold); using var f9 = Theme.FP(9f);
        using var muted = new Drawing.SolidBrush(Theme.Muted);
        if (_w == null || _w.HT.Length == 0) { g.DrawString(_webErr != "" ? "판정 서버에 연결하지 못했습니다." : "불러오는 중…", f9, muted, 14, 14); return; }
        var (t0, t1) = TimeRange();
        // 기준선들 (지면 기준 m): 유입구 턱 · 개구부 하단 · 차수판 윗변
        var refs = new List<(double Z, string Label, Drawing.Color C)>();
        if (_d.Scenario != null)
            foreach (var l in _d.Scenario["links"]!.AsArray().Where(x => (string?)x!["from"] == "GROUND"))
            {
                double crest = (double?)l!["crest_elev_m"] ?? 0, bar = _w.Bar("links", (string?)l["id"] ?? "") ?? (double?)l["barrier_m"] ?? 0;
                refs.Add((crest + bar, $"{(string?)l["id"]} 유입구 턱{(bar > 0 ? "+차수판" : "")} {crest + bar:0.00}", Drawing.Color.FromArgb(200, 120, 0)));
            }
        if (_w.Raw.TryGetProperty("scenario_a", out var a) && a.ValueKind == JsonValueKind.Object)
            foreach (var o in a.GetProperty("openings").EnumerateArray().Take(3))
            {
                bool hasBar = o.TryGetProperty("barrier_installed", out var bi) && bi.GetBoolean();
                double z = hasBar ? o.GetProperty("barrier_top_elev_m").GetDouble() : o.GetProperty("sill_elev_m").GetDouble();
                refs.Add((z, $"{o.GetProperty("id").GetString()} {(hasBar ? "차수판 윗변" : "개구부 하단")} {z:0.00}", Theme.Danger));
            }
        if (DesignTop() is double dt) refs.Add((dt, $"차수판 설계 높이 (최고 수심+여유고) {dt:0.00}", Theme.Barrier));
        double yMax = Math.Max(0.5, Math.Max(_w.HD.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max(), _w.ND.Values.SelectMany(v => v).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max()));
        yMax = Math.Max(yMax, refs.Select(r => r.Z).Where(z => z < yMax * 1.8 + 0.3).DefaultIfEmpty(0).Max());
        yMax = Math.Ceiling(yMax * 1.15 * 10) / 10;
        float L = 44, R = size.Width - 12, T = 34, B = size.Height - 34;
        if (R - L < 120 || B - T < 80) return;
        float X(double t) => (float)(L + (t - t0) / (t1 - t0) * (R - L));
        float Y(double v) => (float)(B - v / yMax * (B - T));
        using var grid = new Drawing.Pen(Drawing.Color.FromArgb(236, 239, 244));
        double step = yMax > 2 ? 0.5 : yMax > 1 ? 0.25 : 0.1;
        for (double v = 0; v <= yMax + 1e-9; v += step)
        {
            g.DrawLine(grid, L, Y(v), R, Y(v));
            var s = $"{v:0.0#}";
            g.DrawString(s, f8, muted, L - 6 - g.MeasureString(s, f8).Width, Y(v) - 7);
        }
        for (double t = Math.Ceiling(t0 / 30) * 30; t <= t1; t += 30)
        {
            g.DrawLine(grid, X(t), T, X(t), B);
            Center(g, _w.Clock(t), f8, muted, X(t), B + 4);
        }
        // 미래(예측) 구간 음영
        using (var fut = new Drawing.SolidBrush(Drawing.Color.FromArgb(246, 248, 252))) g.FillRectangle(fut, X(0), T, R - X(0), B - T);
        using (var nowP = new Drawing.Pen(Theme.Muted, 1f) { DashStyle = Drawing.Drawing2D.DashStyle.Dash }) g.DrawLine(nowP, X(0), T, X(0), B);
        g.DrawString("기준 시각 → 예측", f8, muted, X(0) + 4, T + 2);
        var used = new List<float>();                                    // 가까운 기준선끼리 글자가 겹치지 않게: 위 → 아래 → 더 아래
        foreach (var (z, label, c) in refs.OrderByDescending(r => r.Z))
        {
            if (z > yMax) continue;
            using var p = new Drawing.Pen(c, 1.2f) { DashStyle = Drawing.Drawing2D.DashStyle.Dash };
            g.DrawLine(p, L, Y(z), R, Y(z));
            using var b = new Drawing.SolidBrush(c);
            float ry = Y(z) - 14;
            while (used.Any(u => Math.Abs(u - ry) < 13)) ry += 13;
            used.Add(ry);
            g.DrawString(label, f8, b, L + 4, ry);
        }
        // 바깥 수심 (면 + 선)
        var pts = Enumerable.Range(0, _w.HT.Length).Where(i => _w.HT[i] >= t0 && !double.IsNaN(_w.HD[i])).Select(i => new Drawing.PointF(X(_w.HT[i]), Y(_w.HD[i]))).ToList();
        if (pts.Count > 1)
        {
            using var area = new Drawing.Drawing2D.GraphicsPath();
            area.AddLines(pts.ToArray()); area.AddLine(pts[^1], new Drawing.PointF(pts[^1].X, B)); area.AddLine(new Drawing.PointF(pts[^1].X, B), new Drawing.PointF(pts[0].X, B));
            using var ab = new Drawing.SolidBrush(Drawing.Color.FromArgb(50, Theme.Water)); g.FillPath(ab, area);
            using var lp = new Drawing.Pen(Theme.Water, 2.4f); g.DrawLines(lp, pts.ToArray());
        }
        // 실내 노드 수심
        int si = 0;
        var legend = new List<(string, Drawing.Color, bool)> { ("바깥(건물 앞)", Theme.Water, false) };
        var otherW = _w == _wNone ? _wPlan : _wNone;
        if (otherW != null && otherW != _w)
        {
            using var op = new Drawing.Pen(Drawing.Color.FromArgb(150, 160, 170, 185), 1.4f) { DashStyle = Drawing.Drawing2D.DashStyle.Dash };
            foreach (var (_, d) in otherW.ND)
            {
                var np = Enumerable.Range(0, Math.Min(otherW.RT.Length, d.Length)).Where(i => otherW.RT[i] >= t0 && !double.IsNaN(d[i])).Select(i => new Drawing.PointF(X(otherW.RT[i]), Y(d[i]))).ToList();
                if (np.Count > 1) g.DrawLines(op, np.ToArray());
            }
        }
        foreach (var (id, d) in _w.ND)
        {
            var c = Theme.Series[si++ % Theme.Series.Length];
            var np = Enumerable.Range(0, Math.Min(_w.RT.Length, d.Length)).Where(i => _w.RT[i] >= t0 && !double.IsNaN(d[i])).Select(i => new Drawing.PointF(X(_w.RT[i]), Y(d[i]))).ToList();
            if (np.Count > 1) { using var p = new Drawing.Pen(c, 1.8f); g.DrawLines(p, np.ToArray()); }
            legend.Add(($"실내 {id}", c, true));
        }
        if (otherW != null && otherW != _w) legend.Add((_w == _wNone ? "차수판 있으면 (점선)" : "차수판 없으면 (점선)", Drawing.Color.FromArgb(160, 170, 185), true));
        // 최고점
        var (pt, pd) = _w.Peak();
        if (pt >= t0)
        {
            using var pb = new Drawing.SolidBrush(Theme.Danger);
            g.FillEllipse(pb, X(pt) - 4, Y(pd) - 4, 8, 8);
            var s = $"최고 {pd:0.00} m ({_w.Clock(pt)})";
            g.DrawString(s, f8b, pb, Math.Min(X(pt) + 6, R - g.MeasureString(s, f8b).Width), Y(pd) - 16);
        }
        // 현재 시각
        using (var cur = new Drawing.Pen(Theme.Accent, 1.6f)) g.DrawLine(cur, X(_t), T, X(_t), B);
        var hv = _w.Outside(_t);
        using (var cb = new Drawing.SolidBrush(Theme.Accent)) { g.FillEllipse(cb, X(_t) - 4, Y(hv) - 4, 8, 8); }
        // 범례
        float lx = L, ly = 8;
        foreach (var (s, c, dash) in legend)
        {
            using var p = new Drawing.Pen(c, 2.4f);
            g.DrawLine(p, lx, ly + 7, lx + 16, ly + 7);
            g.DrawString(s, f8, muted, lx + 19, ly);
            lx += g.MeasureString(s, f8).Width + 30;
        }
        g.DrawString("수심 (m)", f8, muted, 4, T - 16);
    }

    /// <summary>경로도: GROUND → 연결 → 노드, 노드 아래에 판정 대상 문. 글자 폭을 재서 상자·간격을 정하므로 겹치지 않고, 넓으면 가로 스크롤.</summary>
    void DrawGraph(Drawing.Graphics g)
    {
        Prep(g);
        g.TranslateTransform(_graph.AutoScrollPosition.X, _graph.AutoScrollPosition.Y);
        var sc = _d.Scenario;
        using var font = Theme.F(9f);
        using var bold = Theme.F(9f, Drawing.FontStyle.Bold);
        if (sc == null) { g.DrawString("AI 판정 결과(FL_ 매개변수)가 없습니다 — [AI 재판정]을 누르세요.", font, Drawing.Brushes.DimGray, 10, 10); return; }
        var nodes = sc["nodes"]!.AsArray().Select(n => n!).ToList();
        var links = sc["links"]!.AsArray().Select(n => n!).ToList();
        var doors = sc["doors"]!.AsArray().Select(n => n!).ToList();
        var order = new List<string> { "GROUND" };
        order.AddRange(nodes.Select(n => (string)n["id"]!).OrderBy(x => x));
        string Title(string id) => id == "GROUND" ? "GROUND" : $"{id} {(string?)nodes.First(x => (string)x["id"]! == id)["name"]}";
        string Sub(string id)
        {
            if (id == "GROUND") return "바깥 지표 (h_ext)";
            var n = nodes.First(x => (string)x["id"]! == id);
            return $"바닥 {(double?)n["floor_elev_m"]:0.00} m · As {(double?)n["area_effective_m2"]:0.0} m²";
        }
        string LinkTop(JsonNode l) => $"{(string?)l["id"]} {(string?)l["type"]}";
        string LinkSub(JsonNode l) => $"폭 {(double?)l["width_m"]:0.00} · 턱 {(double?)l["crest_elev_m"]:0.00} m";
        string DoorText(JsonNode d) => $"{(string?)d["id"]} {(string?)d["unit"]} · {(string?)d["swing"] ?? "미상"} · 막힘 {(double?)d["block_depth_m"]:0.00} m";
        float W(string t, Drawing.Font f) => g.MeasureString(t, f).Width;
        float lineH = g.MeasureString("가", font).Height;
        float boxW = order.Max(id => Math.Max(W(Title(id), bold), W(Sub(id), font))) + 18;
        float boxH = lineH * 2 + 12;
        float gap = Math.Max(70, links.Select(l => Math.Max(W(LinkTop(l), font), W(LinkSub(l), font))).DefaultIfEmpty(0).Max() + 30);
        float doorW = doors.Select(d => W("└ " + DoorText(d), font)).DefaultIfEmpty(0).Max();
        float colW = Math.Max(boxW, doorW);
        float x0 = 14, y0 = 14 + lineH * 2 + 8;
        var pos = new Dictionary<string, Drawing.RectangleF>();
        float x = x0;
        foreach (var id in order) { pos[id] = new Drawing.RectangleF(x, y0, boxW, boxH); x += Math.Max(boxW + gap, colW + 24); }
        using var nodeBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(222, 233, 252));
        using var groundBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(232, 232, 232));
        using var border = new Drawing.Pen(Drawing.Color.FromArgb(120, 130, 150));
        using var pen = new Drawing.Pen(Drawing.Color.FromArgb(80, 80, 80), 1.6f) { CustomEndCap = new Drawing.Drawing2D.AdjustableArrowCap(4, 5) };
        using var linkBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(150, 30, 40));
        foreach (var id in order)
        {
            var r = pos[id];
            using var path = HeaderBar.Round(r, 6);
            g.FillPath(id == "GROUND" ? groundBrush : nodeBrush, path);
            g.DrawPath(border, path);
            g.DrawString(Title(id), bold, Drawing.Brushes.Black, r.X + 8, r.Y + 5);
            g.DrawString(Sub(id), font, Drawing.Brushes.DimGray, r.X + 8, r.Y + 6 + lineH);
        }
        foreach (var l in links)
        {
            string from = (string?)l["from"] ?? "", to = (string?)l["to"] ?? "";
            if (!pos.ContainsKey(from) || !pos.ContainsKey(to)) continue;
            var a = pos[from]; var b = pos[to];
            float ly = a.Y + a.Height / 2;
            bool fwd = b.X > a.X;
            float sx = fwd ? a.Right : a.Left, ex = fwd ? b.Left : b.Right;
            g.DrawLine(pen, sx, ly, ex, ly);
            float cx = (sx + ex) / 2;
            var t1 = LinkTop(l); var t2 = LinkSub(l);
            g.DrawString(t1, font, linkBrush, cx - W(t1, font) / 2, a.Y - lineH * 2 - 4);
            g.DrawString(t2, font, linkBrush, cx - W(t2, font) / 2, a.Y - lineH - 2);
        }
        float maxY = y0 + boxH;
        foreach (var grp in doors.GroupBy(d => (string?)d!["node"] ?? ""))
        {
            if (!pos.TryGetValue(grp.Key, out var r)) continue;
            float dy = r.Bottom + 8;
            foreach (var d in grp)
            {
                var sw = (string?)d!["swing"] ?? "미상";
                g.DrawString("└ " + DoorText(d), font, sw == "미상" ? Drawing.Brushes.DarkOrange : Drawing.Brushes.SaddleBrown, r.X, dy);
                dy += lineH + 2;
            }
            maxY = Math.Max(maxY, dy);
        }
        var need = new Drawing.Size((int)(x + 10), (int)(maxY + 10));
        if (_graph.AutoScrollMinSize != need) _graph.AutoScrollMinSize = need;
    }
}
