using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SillimFlood;

/// <summary>웹 뷰어용 모델 (schema sillim-flood-model/1, src/revit/model_store.py와 같은 형식).
/// 가져온 건물 주변의 벽·바닥(경사 바닥 = 계단)·문·창·계단·판정 표시 객체를 요소마다 삼각형 메시 + 속성으로 담는다.
/// 좌표 = 건물 기준 m (가져오기 원점, 높이 0 = 지면) — Revit 내부 좌표가 이미 건물 기준이라 단위만 바꾼다.
/// 넣지 않는 것: 관리 화면(지형·건물 매스) 요소, 정답 파일.</summary>
public static class ModelExport
{
    public const string Schema = "sillim-flood-model/1";

    static readonly (BuiltInCategory Cat, string Kind)[] Cats =
    {
        (BuiltInCategory.OST_Walls, "wall"), (BuiltInCategory.OST_Floors, "floor"), (BuiltInCategory.OST_Doors, "door"),
        (BuiltInCategory.OST_Windows, "window"), (BuiltInCategory.OST_Stairs, "stair"), (BuiltInCategory.OST_GenericModel, "marker"),
    };

    /// <summary>뷰어에 보여 줄 공유 매개변수 (값이 있는 것만).</summary>
    static readonly string[] Props =
        new[] { SharedParams.NodeId, SharedParams.Kind, SharedParams.Entry, SharedParams.HasBarrier, SharedParams.BarrierH, SharedParams.Assumed }
        .Concat(SharedParams.FlText).Concat(SharedParams.FlLen).Concat(SharedParams.FlArea).Concat(SharedParams.FlYesNo).ToArray();

    public static JsonObject Build(Document doc, string webId)
    {
        var walls = GenerateCommand.BuildingWalls(doc, webId);
        if (walls.Count == 0) throw new InvalidOperationException($"{webId}: 가져온 외곽 벽이 없음");
        var bbs = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        double pad = Coords.M(4.5);
        double x0 = bbs.Min(b => b!.Min.X) - pad, x1 = bbs.Max(b => b!.Max.X) + pad, y0 = bbs.Min(b => b!.Min.Y) - pad, y1 = bbs.Max(b => b!.Max.Y) + pad;
        bool Near(Element e) => e.get_BoundingBox(null) is { } b && b.Max.X > x0 && b.Min.X < x1 && b.Max.Y > y0 && b.Min.Y < y1;
        var opt = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };

        var elements = new JsonArray();
        var inlets = Openings.Placed(doc, webId).Select(fi => fi.Id).ToHashSet();   // 웹에 지표수 입구로 가는 창·문
        var counts = new Dictionary<string, int>();
        foreach (var (cat, kind) in Cats)
        {
            foreach (var e in new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType().Where(Near))
            {
                var source = Source(e, webId);
                if (source == null) continue;                                       // 관리 화면·다른 건물 요소
                if (kind == "marker" && source is not ("판정 표시" or "차수판")) continue;   // 일반 모델은 판정 표시·차수판만
                var (v, f) = Tessellate(e, opt);
                if (f.Count == 0) continue;
                var bb = e.get_BoundingBox(null)!;
                var props = new JsonObject();
                foreach (var name in Props)
                    if (Value(e, name) is { } val) props[name] = val;
                if (ImportCommand.HostedSillM(e) is { } sill) props["문턱높이_m"] = sill;
                if (ImportCommand.HostedWidthM(e) is { } width) props["폭_m"] = width;
                if (inlets.Contains(e.Id)) props["웹_유입구"] = true;
                var k = source == "차수판" ? "barrier" : kind == "floor" && bb.Max.Z - bb.Min.Z > Coords.M(0.3) && IsSloped(e) ? "ramp" : kind;
                elements.Add(new JsonObject
                {
                    ["id"] = e.Id.Value.ToString(), ["kind"] = k, ["type"] = TypeName(doc, e), ["source"] = source,
                    ["z"] = new JsonArray(R(Coords.ToM(bb.Min.Z)), R(Coords.ToM(bb.Max.Z))), ["props"] = props,
                    ["v"] = new JsonArray(v.Select(x => (JsonNode)x).ToArray()), ["f"] = new JsonArray(f.Select(x => (JsonNode)x).ToArray()),
                });
                counts[k] = counts.GetValueOrDefault(k) + 1;
            }
        }
        var model = new JsonObject
        {
            ["schema"] = Schema, ["web_id"] = webId, ["exported_at"] = DateTime.Now.ToString("s"), ["units"] = "m",
            ["note"] = "좌표는 건물 기준 m (평면 원점 = 건물 외곽 중심, 높이 0 = 지면). v = [x,y,z,...], f = 삼각형 꼭짓점 번호",
            ["revit_file"] = Path.GetFileName(doc.PathName),
            ["outline"] = new JsonArray(walls.Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0))
                .Select(p => (JsonNode)new JsonArray(R(Coords.ToM(p.X)), R(Coords.ToM(p.Y)))).ToArray()),
            ["counts"] = new JsonObject(counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))),
            ["elements"] = elements,
        };
        if (ScenarioFromParams.Build(doc, webId) is { } sb) model["scenario_b"] = sb;
        model["reviewed"] = walls.Any(w => SharedParams.Bool(w, "FL_관리자검토완료") == true);
        return model;
    }

    /// <summary>요소 출처. null = 이 건물 모델에 넣지 않음.</summary>
    static string? Source(Element e, string webId)
    {
        var c = SharedParams.Comments(e) ?? "";
        if (c == SharedParams.SiteTag) return null;
        if (c == SharedParams.TagValue) return SharedParams.Text(e, SharedParams.WebId) == webId ? "가져오기" : null;
        if (c.StartsWith(SharedParams.AutoTag + ":")) return c == $"{SharedParams.AutoTag}:{webId}" ? "자동 생성" : null;
        if (c.StartsWith(AnalyzeCommand.MarkerTag + ":")) return c == $"{AnalyzeCommand.MarkerTag}:{webId}" ? "판정 표시" : null;
        if (c.StartsWith(BarrierCommand.Tag + ":")) return c == $"{BarrierCommand.Tag}:{webId}" ? "차수판" : null;
        return "직접 모델링";
    }

    static bool IsSloped(Element e) =>
        e is Floor f && HostObjectUtils.GetTopFaces(f).Select(r => f.GetGeometryObjectFromReference(r) as PlanarFace)
            .Any(p => p != null && Math.Abs(p.FaceNormal.Z) < 0.999);

    static string TypeName(Document doc, Element e) =>
        e is FamilyInstance fi ? $"{fi.Symbol.Family.Name} : {fi.Symbol.Name}" : doc.GetElement(e.GetTypeId())?.Name ?? e.Name;

    static JsonNode? Value(Element e, string name)
    {
        var p = e.LookupParameter(name);
        if (p == null || !p.HasValue) return null;
        switch (p.StorageType)
        {
            case StorageType.String:
                var s = p.AsString();
                return string.IsNullOrWhiteSpace(s) ? null : s;
            case StorageType.Integer:
                return p.Definition.GetDataType() == SpecTypeId.Boolean.YesNo ? p.AsInteger() == 1 : p.AsInteger();
            case StorageType.Double:
                var t = p.Definition.GetDataType();
                return t == SpecTypeId.Length ? R(Coords.ToM(p.AsDouble())) : t == SpecTypeId.Area ? R(Coords.ToM2(p.AsDouble())) : R(p.AsDouble());
            default:
                return null;
        }
    }

    /// <summary>요소 형상 → 꼭짓점(건물 기준 m, mm 반올림)과 삼각형 번호. 패밀리 인스턴스는 변환을 곱해 펼친다.</summary>
    static (List<double> v, List<int> f) Tessellate(Element e, Options opt)
    {
        var v = new List<double>();
        var f = new List<int>();
        void AddMesh(Mesh m, Transform t)
        {
            int b = v.Count / 3;
            foreach (var q in m.Vertices)
            {
                var p = t.OfPoint(q);
                v.Add(R(Coords.ToM(p.X))); v.Add(R(Coords.ToM(p.Y))); v.Add(R(Coords.ToM(p.Z)));
            }
            for (int k = 0; k < m.NumTriangles; k++)
            {
                var tr = m.get_Triangle(k);
                f.Add(b + (int)tr.get_Index(0)); f.Add(b + (int)tr.get_Index(1)); f.Add(b + (int)tr.get_Index(2));
            }
        }
        void Add(GeometryElement g, Transform t)
        {
            foreach (var o in g)
            {
                switch (o)
                {
                    case Solid s when s.Faces.Size > 0:
                        foreach (Face face in s.Faces)
                            if (face.Triangulate() is { } m) AddMesh(m, t);
                        break;
                    case Mesh m:
                        AddMesh(m, t);
                        break;
                    case GeometryInstance gi:
                        Add(gi.GetSymbolGeometry(), t.Multiply(gi.Transform));
                        break;
                }
            }
        }
        if (e.get_Geometry(opt) is { } ge) Add(ge, Transform.Identity);
        return (v, f);
    }

    static double R(double x) => Math.Round(x, 3);
}

/// <summary>판정 서버(localhost) 호출 — 실패해도 예외 대신 (성공, 사람이 읽을 결과).</summary>
public static class Server
{
    public static (bool Ok, string Message) Post(string path, string json)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            var r = http.PostAsync($"{AnalyzeCommand.Server}{path}", new StringContent(json, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return r.IsSuccessStatusCode ? (true, "완료") : (false, $"서버가 거부 {(int)r.StatusCode}: {body}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"판정 서버({AnalyzeCommand.Server})에 연결하지 못함");
        }
    }

    /// <summary>기본 브라우저로 웹 대시보드를 열고 그 건물의 Revit 모델 뷰어를 바로 띄운다 (?gid=…&amp;revit=1).</summary>
    public static void OpenViewer(string webId)
    {
        var url = $"{AnalyzeCommand.Server}/?gid={Uri.EscapeDataString(webId)}&revit=1";
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"브라우저 열기 실패 {url}: {ex.Message}"); TaskDialog.Show("침수위험", "브라우저에서 이 주소를 여세요:\n" + url); }
    }
}
