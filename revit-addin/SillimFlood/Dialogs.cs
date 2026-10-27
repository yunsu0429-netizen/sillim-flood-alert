using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

static class Dialogs
{
    /// <summary>Revit 기본 오류창은 한 줄짜리라 원인을 못 찾으므로 전체 예외(ex.ToString())를 보여준다.</summary>
    public static void ShowException(string title, Exception ex)
    {
        var td = new TaskDialog("침수위험 — " + title)
        {
            MainInstruction = ex.Message,
            ExpandedContent = ex.ToString(),
            FooterText = "로그: " + Log.FilePath,
        };
        td.Show();
    }

    public static string? OpenJson(string title)
    {
        var d = new FileOpenDialog("교환 파일 (*.json)|*.json") { Title = title };
        if (d.Show() != ItemSelectionDialogResult.Confirmed) return null;
        return ModelPathUtils.ConvertModelPathToUserVisiblePath(d.GetSelectedModelPath());
    }

    static string LastKeyPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "last_import.txt");

    /// <summary>가져올 건물: 신림동 지번(또는 gid)을 입력 → 판정 서버에서 바로. '파일에서…' = 예전처럼 교환 파일 고르기.
    /// 반환: (입력값, 파일에서) — 취소면 (null, false). 마지막 입력값을 기억해 다음에 채워 둔다.</summary>
    public static (string? Key, bool FromFile) AskBuilding()
    {
        string last = "";
        try { if (File.Exists(LastKeyPath)) last = File.ReadAllText(LastKeyPath).Trim(); } catch (IOException) { }
        using var f = new System.Windows.Forms.Form
        {
            Text = "침수위험 — 가져오기 (웹 → Revit)", FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink, AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi,
            Font = new System.Drawing.Font("맑은 고딕", 9.5f), Padding = new System.Windows.Forms.Padding(12),
        };
        var col = new System.Windows.Forms.FlowLayoutPanel
        {
            FlowDirection = System.Windows.Forms.FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = System.Windows.Forms.DockStyle.Fill,
        };
        col.Controls.Add(new System.Windows.Forms.Label { Text = "신림동 지번 (예: 419-1, 254-189) 또는 건물 고유 ID", AutoSize = true });
        var box = new System.Windows.Forms.TextBox { Text = last, Width = 360 };
        col.Controls.Add(box);
        col.Controls.Add(new System.Windows.Forms.Label
        {
            Text = $"판정 서버({AnalyzeCommand.Server})에서 웹의 최신 자료(외곽선·개구부·공간망)를 바로 가져옵니다.",
            AutoSize = true, MaximumSize = new System.Drawing.Size(380, 0), ForeColor = System.Drawing.Color.DimGray,
        });
        var bar = new System.Windows.Forms.FlowLayoutPanel { AutoSize = true, Margin = new System.Windows.Forms.Padding(0, 10, 0, 0) };
        var ok = new System.Windows.Forms.Button { Text = "가져오기", AutoSize = true, DialogResult = System.Windows.Forms.DialogResult.OK };
        var file = new System.Windows.Forms.Button { Text = "파일에서…", AutoSize = true, DialogResult = System.Windows.Forms.DialogResult.Retry };
        var cancel = new System.Windows.Forms.Button { Text = "취소", AutoSize = true, DialogResult = System.Windows.Forms.DialogResult.Cancel };
        bar.Controls.AddRange(new System.Windows.Forms.Control[] { ok, file, cancel });
        col.Controls.Add(bar);
        f.Controls.Add(col);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        f.Shown += (_, _) => { box.Focus(); box.SelectAll(); };
        var r = f.ShowDialog();
        if (r == System.Windows.Forms.DialogResult.Retry) return (null, true);
        var key = box.Text.Trim();
        if (r != System.Windows.Forms.DialogResult.OK || key == "") return (null, false);
        try { Directory.CreateDirectory(Path.GetDirectoryName(LastKeyPath)!); File.WriteAllText(LastKeyPath, key); } catch (IOException) { }
        return (key, false);
    }

    public sealed record OpeningSpec(bool Window, double WidthM, double HeightM, double SillM, double BarrierM);

    /// <summary>창·문 배치 설정: 종류, 폭·높이, 바깥 지면 기준 문턱 높이, 차수판 높이(0 = 없음). 취소면 null.</summary>
    public static OpeningSpec? AskOpening()
    {
        using var f = new System.Windows.Forms.Form
        {
            Text = "침수위험 — 창·문 배치", FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink, AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi,
            Font = new System.Drawing.Font("맑은 고딕", 9.5f), Padding = new System.Windows.Forms.Padding(12),
        };
        var grid = new System.Windows.Forms.TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = System.Windows.Forms.DockStyle.Fill };
        System.Windows.Forms.NumericUpDown Num(decimal v, decimal max) => new()
            { DecimalPlaces = 2, Increment = 0.05m, Minimum = 0, Maximum = max, Value = v, Width = 120 };
        var kind = new System.Windows.Forms.ComboBox { DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList, Width = 120 };
        kind.Items.AddRange(new object[] { "창", "출입문" });
        kind.SelectedIndex = 0;
        var w = Num(1.2m, 6); var h = Num(1.0m, 4); var sill = Num(0.30m, 3); var bar = Num(0m, 2);
        kind.SelectedIndexChanged += (_, _) =>
        {
            bool win = kind.SelectedIndex == 0;
            w.Value = win ? 1.2m : 0.9m; h.Value = win ? 1.0m : 2.1m; sill.Value = win ? 0.30m : 0.0m;
        };
        void Row(string label, System.Windows.Forms.Control c)
        {
            grid.Controls.Add(new System.Windows.Forms.Label { Text = label, AutoSize = true, Anchor = System.Windows.Forms.AnchorStyles.Left, Margin = new System.Windows.Forms.Padding(0, 6, 10, 0) });
            grid.Controls.Add(c);
        }
        Row("종류", kind);
        Row("폭 (m)", w);
        Row("높이 (m)", h);
        Row("문턱 높이 — 바깥 지면 위 (m)", sill);
        Row("차수판 높이 (m, 없으면 0)", bar);
        var note = new System.Windows.Forms.Label
        {
            Text = "확인을 누른 뒤 가져온 건물의 외곽 벽을 누르는 곳마다 놓입니다 (Esc = 끝). 놓은 뒤 특성 창에서 고칠 수 있습니다.",
            AutoSize = true, MaximumSize = new System.Drawing.Size(360, 0), ForeColor = System.Drawing.Color.DimGray, Margin = new System.Windows.Forms.Padding(0, 10, 0, 0),
        };
        grid.Controls.Add(note);
        grid.SetColumnSpan(note, 2);
        var bar2 = new System.Windows.Forms.FlowLayoutPanel { AutoSize = true, Margin = new System.Windows.Forms.Padding(0, 10, 0, 0) };
        var ok = new System.Windows.Forms.Button { Text = "확인", AutoSize = true, DialogResult = System.Windows.Forms.DialogResult.OK };
        var cancel = new System.Windows.Forms.Button { Text = "취소", AutoSize = true, DialogResult = System.Windows.Forms.DialogResult.Cancel };
        bar2.Controls.AddRange(new System.Windows.Forms.Control[] { ok, cancel });
        grid.Controls.Add(bar2);
        grid.SetColumnSpan(bar2, 2);
        f.Controls.Add(grid);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        if (f.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
        return new OpeningSpec(kind.SelectedIndex == 0, (double)Math.Max(w.Value, 0.3m), (double)Math.Max(h.Value, 0.3m), (double)sill.Value, (double)bar.Value);
    }

    public static string? SaveJson(string title, string defaultName)
    {
        var d = new FileSaveDialog("교환 파일 (*.json)|*.json") { Title = title, InitialFileName = defaultName };
        if (d.Show() != ItemSelectionDialogResult.Confirmed) return null;
        return ModelPathUtils.ConvertModelPathToUserVisiblePath(d.GetSelectedModelPath());
    }
}

static class ProjectDocs
{
    /// <summary>열린 프로젝트가 있으면 그것. 없으면 새 프로젝트 — NewProjectDocument만으로는 창이 안 뜨므로
    /// 임시 파일로 SaveAs → 닫기 → OpenAndActivateDocument로 다시 열어야 사용자 눈에 보인다.</summary>
    public static Document ActiveOrNew(UIApplication uiapp)
    {
        var cur = uiapp.ActiveUIDocument?.Document;
        if (cur != null && !cur.IsFamilyDocument) return cur;
        var app = uiapp.Application;
        var template = FindProjectTemplate(app);
        Log.Info("새 프로젝트 생성: " + template);
        var doc = app.NewProjectDocument(template);
        var dir = Path.Combine(Path.GetTempPath(), "SillimFlood");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"침수위험_{DateTime.Now:yyyyMMdd_HHmmss}.rvt");
        doc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
        doc.Close(false);
        Log.Info("임시 저장 후 다시 열기: " + path);
        return uiapp.OpenAndActivateDocument(path).Document;
    }

    static string FindProjectTemplate(Autodesk.Revit.ApplicationServices.Application app)
    {
        if (File.Exists(app.DefaultProjectTemplate)) return app.DefaultProjectTemplate;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", $"RVT {app.VersionNumber}", "Templates");
        foreach (var name in new[] { "DefaultKORKOR.rte", "Default_M_KOR.rte", "Default_M_ENU.rte" })
        {
            var hit = Directory.Exists(root) ? Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault() : null;
            if (hit != null) return hit;
        }
        throw new FileNotFoundException("프로젝트 템플릿을 찾지 못함: " + root);
    }
}
