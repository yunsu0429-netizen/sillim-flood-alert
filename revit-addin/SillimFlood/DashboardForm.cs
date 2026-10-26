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
        foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType()      // 시나리오 A: 가져온 개구부(지표수 입구)
                     .Where(e => SharedParams.Comments(e) == SharedParams.TagValue && SharedParams.Text(e, SharedParams.WebId) == webId &&
                                 SharedParams.Text(e, SharedParams.Entry) == "surface"))
        {
            var sill = SharedParams.LenM(e, SharedParams.Sill) ?? 0;
            var has = SharedParams.Bool(e, SharedParams.HasBarrier) == true;
            var bh = SharedParams.LenM(e, SharedParams.BarrierH) ?? 0;
            d.OpeningsA.Add($"{SharedParams.Text(e, SharedParams.Kind) ?? SharedParams.Text(e, SharedParams.NodeId)}: 하단 {sill:0.00} m · 차수판 {(has ? $"{bh:0.00} m → 윗변 {sill + bh:0.00} m" : "없음")}");
        }
        var latest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "ai", $"{webId}_latest.json");
        if (File.Exists(latest))
        {
            using var j = JsonDocument.Parse(File.ReadAllText(latest));
            var res = j.RootElement.GetProperty("result");
            d.Warnings = string.Join("\r\n", res.GetProperty("errors").EnumerateArray().Select(x => "오류: " + x.GetString())
                .Concat(res.GetProperty("warnings").EnumerateArray().Select(x => "경고: " + x.GetString())));
            if (res.TryGetProperty("grading", out var g)) d.Grading = Pretty(g);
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
        string Ok(bool b) => b ? "✔ 일치" : "✘ 다름";
        if (g.TryGetProperty("node_count", out var n)) sb.AppendLine($"노드 수: AI {n.GetProperty("ai")} / 정답 {n.GetProperty("truth")}  {Ok(n.GetProperty("ok").GetBoolean())}");
        if (g.TryGetProperty("link_structure_ok", out var l)) sb.AppendLine($"연결 구조: {Ok(l.GetBoolean())}");
        if (g.TryGetProperty("target_doors", out var t))
            sb.AppendLine($"판정 대상 문: AI {t.GetProperty("ai")} / 정답 {t.GetProperty("truth")}  {Ok(t.GetProperty("ok").GetBoolean())}" +
                          (t.TryGetProperty("missed", out var m) && m.GetArrayLength() > 0 ? $"  (놓친 문 {string.Join(",", m.EnumerateArray())})" : ""));
        if (g.TryGetProperty("swing_correct", out var s)) sb.AppendLine($"열림 방향 정답: {s.GetString()}");
        if (g.TryGetProperty("effective_area_error_pct", out var a)) sb.AppendLine($"유효면적 오차(%, 높은 노드부터): {string.Join(" / ", a.EnumerateArray())}");
        if (g.TryGetProperty("crest_error_m", out var c)) sb.AppendLine($"턱 표고 오차(m): {string.Join(" / ", c.EnumerateArray())}");
        if (g.TryGetProperty("outside_steps_as_inlet_crest", out var o)) sb.AppendLine($"C형 바깥 오르는 단 → 유입구 턱: {Ok(o.GetBoolean())}");
        return sb.ToString();
    }
}

/// <summary>침수 해석 대시보드 (개발_프롬프트 Phase 4.1): 요약 · 시나리오 A · 시나리오 B 경로도 · 객체 속성 표(선택·확대·수정) · 정답 비교 · 웹 결과.
/// 입력 자료를 확인하는 화면 — 시간 계산은 웹(엔진 2)이 한다.</summary>
public sealed class DashboardForm : WinForms.Form
{
    static DashboardForm? _open;
    readonly DashboardHandler _h = new();
    readonly ExternalEvent _ev;
    readonly string _webId;
    DashData _d = new();
    bool _colorOn;

    readonly WinForms.Label _title = new() { AutoSize = true, Font = new Drawing.Font("맑은 고딕", 10.5f, Drawing.FontStyle.Bold), Margin = new WinForms.Padding(6, 6, 6, 2) };
    readonly WinForms.Label _status = new() { AutoSize = true, Margin = new WinForms.Padding(6, 0, 6, 6) };
    readonly WinForms.TextBox _scenA = new() { Multiline = true, ReadOnly = true, Dock = WinForms.DockStyle.Fill, ScrollBars = WinForms.ScrollBars.Vertical };
    readonly GraphPanel _graph = new() { Dock = WinForms.DockStyle.Fill, BackColor = Drawing.Color.White };
    readonly WinForms.DataGridView _grid = new() { Dock = WinForms.DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = WinForms.DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = WinForms.DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = Drawing.Color.White, BorderStyle = WinForms.BorderStyle.None };
    readonly WinForms.ComboBox _roleFilter = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 110 };
    readonly WinForms.ComboBox _confFilter = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 90 };
    readonly WinForms.TextBox _grading = new() { Multiline = true, ReadOnly = true, Dock = WinForms.DockStyle.Fill, Font = new Drawing.Font("맑은 고딕", 10f) };
    readonly WinForms.TextBox _web = new() { Multiline = true, ReadOnly = true, Dock = WinForms.DockStyle.Fill, ScrollBars = WinForms.ScrollBars.Vertical };
    readonly WinForms.ComboBox _webMode = new() { DropDownStyle = WinForms.ComboBoxStyle.DropDownList, Width = 200 };
    readonly WinForms.TabControl _tabs = new() { Dock = WinForms.DockStyle.Fill };
    readonly WinForms.TabPage _gradeTab = new("정답 비교");

    public static void Open(UIApplication app, string webId)
    {
        if (_open != null && !_open.IsDisposed) { _open.Close(); }
        _open = new DashboardForm(app, webId);
        _open.Show(new RevitOwner(app.MainWindowHandle));
    }

    sealed class RevitOwner(IntPtr h) : WinForms.IWin32Window { public IntPtr Handle { get; } = h; }

    DashboardForm(UIApplication app, string webId)
    {
        _webId = webId;
        _ev = ExternalEvent.Create(_h);
        Text = $"침수 해석 대시보드 — {webId}";
        Width = 1280; Height = 860; StartPosition = WinForms.FormStartPosition.CenterScreen;
        AutoScaleMode = WinForms.AutoScaleMode.Dpi;
        Font = new Drawing.Font("맑은 고딕", 9f);
        MinimumSize = new Drawing.Size(900, 600);

        WinForms.FlowLayoutPanel Bar(WinForms.DockStyle dock = WinForms.DockStyle.Fill) => new()
        {
            Dock = dock, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink, WrapContents = true,
            Padding = new WinForms.Padding(4, 2, 4, 2),
        };
        var buttons = Bar();
        WinForms.Button B(string t, Action a) { var b = new WinForms.Button { Text = t, AutoSize = true, Padding = new WinForms.Padding(6, 2, 6, 2) }; b.Click += (_, _) => a(); buttons.Controls.Add(b); return b; }
        B("AI 재판정", () => Run(ui => { var s = AnalyzeCommand.Run(ui.ActiveUIDocument.Document, new[] { _webId }); TaskDialog.Show("침수위험 — AI 재판정", s); }));
        B("검토 완료 표시", () => Run(ui =>
        {
            var doc = ui.ActiveUIDocument.Document;
            using var t = new Transaction(doc, "침수위험: 검토 완료 표시"); t.Start();
            foreach (var w in GenerateCommand.BuildingWalls(doc, _webId)) SharedParams.SetBool(w, "FL_관리자검토완료", !_d.Reviewed);
            t.Commit();
        }));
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
        }));
        B("웹으로 내보내기", () => Run(ui =>
        {
            var s = ExportCommand.ExportAll(ui.ActiveUIDocument.Document);
            if (s != null) TaskDialog.Show("침수위험 — 내보내기", s + "\n\n판정 서버가 켜져 있으면 '웹 결과' 탭의 [웹에 반영]으로 바로 반영할 수 있습니다.");
        }));
        B("새로고침", () => Run(_ => { }));
        var legend = Bar();
        legend.Controls.Add(new WinForms.Label { Text = "색상 표시 범례:", AutoSize = true, Margin = new WinForms.Padding(2, 5, 6, 0), ForeColor = Drawing.Color.DimGray });
        foreach (var (label, c) in ColorView.Legend)
        {
            legend.Controls.Add(new WinForms.Label { Width = 14, Height = 14, BackColor = Drawing.Color.FromArgb(c.Red, c.Green, c.Blue), Margin = new WinForms.Padding(4, 6, 3, 0) });
            legend.Controls.Add(new WinForms.Label { Text = label, AutoSize = true, Margin = new WinForms.Padding(0, 5, 10, 0) });
        }
        var header = new WinForms.FlowLayoutPanel { Dock = WinForms.DockStyle.Fill, AutoSize = true, AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink,
                                                    FlowDirection = WinForms.FlowDirection.TopDown, WrapContents = false, BackColor = Drawing.Color.FromArgb(244, 246, 249) };
        header.Controls.Add(_title); header.Controls.Add(_status);

        var main = new WinForms.SplitContainer { Dock = WinForms.DockStyle.Fill, Orientation = WinForms.Orientation.Horizontal, SplitterWidth = 6 };
        var upper = new WinForms.SplitContainer { Dock = WinForms.DockStyle.Fill, SplitterWidth = 6 };
        var aBox = new WinForms.GroupBox { Text = "시나리오 A — 개구부·차수판 (가져온 개구부)", Dock = WinForms.DockStyle.Fill, Padding = new WinForms.Padding(6) };
        aBox.Controls.Add(_scenA);
        var bBox = new WinForms.GroupBox { Text = "시나리오 B — 노드 경로도 (2D)", Dock = WinForms.DockStyle.Fill, Padding = new WinForms.Padding(6) };
        bBox.Controls.Add(_graph);
        upper.Panel1.Controls.Add(aBox); upper.Panel2.Controls.Add(bBox);
        main.Panel1.Controls.Add(upper);

        var tableTab = new WinForms.TabPage("객체 속성");
        var filters = Bar(WinForms.DockStyle.Top);
        filters.Controls.Add(new WinForms.Label { Text = "역할", AutoSize = true, Margin = new WinForms.Padding(4, 7, 2, 0) });
        filters.Controls.Add(_roleFilter);
        filters.Controls.Add(new WinForms.Label { Text = "확신도", AutoSize = true, Margin = new WinForms.Padding(10, 7, 2, 0) });
        filters.Controls.Add(_confFilter);
        filters.Controls.Add(new WinForms.Label { Text = "행 클릭 = Revit에서 선택·확대 · 값을 고치면 매개변수에 기록하고 '관리자확정'으로 표시 (AI 재판정이 덮어쓰지 않음)",
                                                  AutoSize = true, Margin = new WinForms.Padding(14, 7, 0, 0), ForeColor = Drawing.Color.DimGray });
        _roleFilter.Items.AddRange(new object[] { "전체", "저류노드", "계단", "연결", "문", "제외" }); _roleFilter.SelectedIndex = 0;
        _confFilter.Items.AddRange(new object[] { "전체", "높음", "중간", "낮음" }); _confFilter.SelectedIndex = 0;
        _roleFilter.SelectedIndexChanged += (_, _) => FillGrid(); _confFilter.SelectedIndexChanged += (_, _) => FillGrid();
        tableTab.Controls.Add(_grid); tableTab.Controls.Add(filters);
        _gradeTab.Controls.Add(_grading);
        var webTab = new WinForms.TabPage("웹 결과");
        var webBar = Bar(WinForms.DockStyle.Top);
        _webMode.Items.AddRange(new object[] { "실시간", "2022-08-08 재생 20:40" }); _webMode.SelectedIndex = 1;
        var fetch = new WinForms.Button { Text = "웹 계산 결과 불러오기", AutoSize = true };
        fetch.Click += async (_, _) => await FetchWeb();
        var ingest = new WinForms.Button { Text = "웹에 반영 (내보낸 파일)", AutoSize = true };
        ingest.Click += async (_, _) => await Ingest();
        webBar.Controls.AddRange(new WinForms.Control[] { _webMode, fetch, ingest });
        webTab.Controls.Add(_web); webTab.Controls.Add(webBar);
        _tabs.TabPages.AddRange(new[] { tableTab, webTab });
        main.Panel2.Controls.Add(_tabs);

        // 위에서부터: 요약 / (시나리오 A | 경로도) + 표 / 범례 / 버튼 — 요약·범례·버튼은 글자 크기(DPI)에 맞춰 높이가 자동으로 정해진다
        var root = new WinForms.TableLayoutPanel { Dock = WinForms.DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.AutoSize));
        root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.Percent, 100));
        root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.AutoSize));
        root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.AutoSize));
        root.Controls.Add(header, 0, 0); root.Controls.Add(main, 0, 1); root.Controls.Add(legend, 0, 2); root.Controls.Add(buttons, 0, 3);
        Controls.Add(root);
        Shown += (_, _) =>                                       // 창 크기가 정해진 뒤 비율로 나눔 (위 40% · 왼쪽 28%)
        {
            main.SplitterDistance = Math.Max(160, (int)(main.Height * 0.40));
            upper.SplitterDistance = Math.Max(220, (int)(upper.Width * 0.28));
        };
        Resize += (_, _) => { _title.MaximumSize = _status.MaximumSize = new Drawing.Size(Math.Max(300, ClientSize.Width - 20), 0); };
        _graph.Paint += (_, e) => DrawGraph(e.Graphics);
        _graph.Resize += (_, _) => _graph.Invalidate();
        _grid.CellClick += (_, e) => { if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is Row r) Run(ui => Select(ui, r.Id), reload: false); };
        _grid.CellEndEdit += (_, e) => OnEdit(e.RowIndex, e.ColumnIndex);
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty && _grid.CurrentCell is WinForms.DataGridViewCheckBoxCell) _grid.CommitEdit(WinForms.DataGridViewDataErrorContexts.Commit); };
        _grid.CellValueChanged += (_, e) => { if (e.RowIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "확정") OnEdit(e.RowIndex, e.ColumnIndex); };
        Show(app.ActiveUIDocument.Document);
    }

    void Run(Action<UIApplication> a, bool reload = true)
    {
        _h.Enqueue(a);
        if (reload) _h.Enqueue(ui => { var d = DashData.Load(ui.ActiveUIDocument.Document, _webId); BeginInvoke(() => Bind(d)); });
        _ev.Raise();
    }

    void Show(Document doc) => Bind(DashData.Load(doc, _webId));

    void Bind(DashData d)
    {
        _d = d;
        var nodes = d.Scenario?["nodes"]?.AsArray().Count ?? 0;
        var links = d.Scenario?["links"]?.AsArray().Count ?? 0;
        var doors = d.Scenario?["doors"]?.AsArray().Count ?? 0;
        var warnCount = d.Warnings.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        _title.Text = $"{(d.Jibun != "" ? $"신림동 {d.Jibun}  ·  " : "")}웹_ID {d.WebId}" + (d.AutoType != "" ? $"   [테스트 모델 · 유형 {d.AutoType} · 시드 {d.AutoSeed}]" : "");
        _status.Text = $"기준지표면 표고 {d.Datum}   ·   노드 {nodes} · 연결 {links} · 판정 대상 문 {doors}   ·   " +
                       $"AI 판정 {(d.AnalyzedAt == "" ? "없음" : $"{d.AnalyzedAt.Replace('T', ' ')} ({d.Model})")}   ·   관리자 검토 {(d.Reviewed ? "완료" : "전")}" +
                       (d.Warnings != "" ? $"\n⚠ {warnCount}건: " + d.Warnings.Replace("\r\n", "  |  ") : "");
        _status.ForeColor = warnCount > 0 ? Drawing.Color.FromArgb(150, 70, 0) : Drawing.Color.FromArgb(60, 60, 60);
        _scenA.Text = d.OpeningsA.Count > 0 ? string.Join("\r\n", d.OpeningsA) +
            "\r\n\r\n판정: 바깥 수위가 차수판 윗변(없으면 개구부 하단)을 넘는 첫 시각 → 웹 시나리오 분석에서 계산" : "가져온 지표수 입구가 없음";
        if (d.Grading != "")
        {
            if (!_tabs.TabPages.Contains(_gradeTab)) _tabs.TabPages.Add(_gradeTab);
            _grading.Text = $"테스트 모델 (유형 {d.AutoType}, 시드 {d.AutoSeed}) — AI 판정 결과 vs 자동 생성 정답\r\n\r\n" + d.Grading.Replace("\n", "\r\n");
        }
        else _tabs.TabPages.Remove(_gradeTab);
        FillGrid();
        _graph.Invalidate();
    }

    static readonly string[] Cols = { "요소ID", "종류", "역할", "ID", "표고(m)", "총면적(m²)", "제외(m²)", "유효(m²)", "폭(m)", "턱·막힘(m)", "덮개·열림", "확신도", "확정", "근거" };

    void FillGrid()
    {
        _grid.Columns.Clear();
        foreach (var c in Cols)
        {
            WinForms.DataGridViewColumn col = c == "확정" ? new WinForms.DataGridViewCheckBoxColumn() : new WinForms.DataGridViewTextBoxColumn();
            col.Name = c; col.HeaderText = c;
            col.FillWeight = c switch { "근거" => 340, "ID" => 120, "종류" or "역할" => 70, "확정" => 40, "덮개·열림" => 80, _ => 60 };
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
            if (r.Conf == "낮음" || r.CoverOrSwing == "불확실" || r.CoverOrSwing == "미상")
                _grid.Rows[i].DefaultCellStyle.BackColor = Drawing.Color.FromArgb(255, 236, 214);
        }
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

    /// <summary>경로도: GROUND → 연결 → 노드, 노드 아래에 판정 대상 문. 글자 폭을 재서 상자·간격을 정하므로 겹치지 않고, 넓으면 가로 스크롤.</summary>
    void DrawGraph(Drawing.Graphics g)
    {
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.TranslateTransform(_graph.AutoScrollPosition.X, _graph.AutoScrollPosition.Y);
        var sc = _d.Scenario;
        using var font = new Drawing.Font("맑은 고딕", 9f);
        using var bold = new Drawing.Font("맑은 고딕", 9f, Drawing.FontStyle.Bold);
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
        float colW = Math.Max(boxW, doorW) ;
        float x0 = 14, y0 = 14 + lineH * 2 + 8;                          // 상자 위에 연결 글자 두 줄 자리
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
            g.FillRectangle(id == "GROUND" ? groundBrush : nodeBrush, r);
            g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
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
            float cx = (sx + ex) / 2;                                    // 글자는 화살표 위, 두 상자 사이 가운데 (상자 위 빈 줄)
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

    async Task FetchWeb()
    {
        _web.Text = "불러오는 중…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var lk = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/lookup?gid={_webId}")).RootElement;
            var bid = lk.GetProperty("bid").GetInt32();
            var q = _webMode.SelectedIndex == 0 ? "mode=live" : "mode=replay&step=16";
            var r = JsonDocument.Parse(await http.GetStringAsync($"{AnalyzeCommand.Server}/api/scenario/{bid}?{q}")).RootElement;
            var sb = new StringBuilder($"판정 시각 {r.GetProperty("origin_time").GetString()} ({_webMode.SelectedItem}) — 시각은 판정 시각 기준 분 (음수 = 이미 지남)\r\n\r\n");
            string T(JsonElement x) => x.ValueKind == JsonValueKind.Null ? "미도달" : $"{x.GetDouble():0.0}분";
            if (r.TryGetProperty("scenario_a", out var a) && a.ValueKind == JsonValueKind.Object)
                sb.AppendLine($"시나리오 A: {(a.GetProperty("flooded").GetBoolean() ? "침수 " + T(a.GetProperty("t_A_flood_min")) : "침수 안 함")} · 개구부 자료 {a.GetProperty("opening_source").GetString()}");
            if (r.TryGetProperty("scenario_b", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("t_block_min", out var tb))
            {
                sb.AppendLine($"시나리오 B: 유입 {T(b.GetProperty("t_inflow_min"))} · 문 앞 도달 {T(b.GetProperty("t_arrive_min"))} · 문 막힘 {T(tb)} ({(b.GetProperty("first_blocked_door").ValueKind == JsonValueKind.Null ? "-" : b.GetProperty("first_blocked_door").GetString())})");
                foreach (var d in b.GetProperty("doors").EnumerateArray())
                    sb.AppendLine($"   {d.GetProperty("id").GetString()} {d.GetProperty("unit").GetString()} {d.GetProperty("swing").GetString()} — 도달 {T(d.GetProperty("t_arrive_min"))}, 막힘 {T(d.GetProperty("t_block_min"))}");
            }
            else sb.AppendLine("시나리오 B: 웹에 자료 없음 — [웹으로 내보내기] → [웹에 반영] 후 다시 불러오세요.");
            _web.Text = sb.ToString();
        }
        catch (Exception ex) { _web.Text = $"판정 서버({AnalyzeCommand.Server})에서 불러오지 못함: {ex.Message}"; }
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
            _web.Text = r.IsSuccessStatusCode ? "웹에 반영했습니다 (spaces.json · scenarios.json). [웹 계산 결과 불러오기]로 확인하세요." : $"반영 실패 {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}";
        }
        catch (Exception ex) { _web.Text = "반영 실패: " + ex.Message; }
    }
}

/// <summary>경로도용: 더블 버퍼 + 스크롤 (스크롤하면 다시 그림).</summary>
sealed class GraphPanel : WinForms.Panel
{
    public GraphPanel()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        ResizeRedraw = true;
    }

    protected override void OnScroll(WinForms.ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
}
