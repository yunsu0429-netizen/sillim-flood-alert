using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace SillimFlood;

/// <summary>가져오기 때 웹(판정 서버)에 저장된 그 건물의 Revit 모델(ModelExport, 웹 3D 뷰어에 보이는 것)을 네이티브 요소로 다시 만든다.
/// 외곽 벽은 가져오기가 이미 만들므로 빼고, 지하 바닥·경사 바닥(계단)·내부 벽·세대 문·창·출입문·판정 표시·차수판을 만든다.
/// 웹 모델에는 삼각형 형상과 속성만 있으므로 모양은 형상에서 되살린다 (평평한 바닥 = 볼록 외곽, 경사 바닥·벽·문 = 최소 외접 사각형).
/// 속성(FL_ 판정 값, 공간유형, 차수판 등)은 그대로 다시 쓴다. 출처별 Comments 꼬리표를 다시 붙여 삭제·재판정·재배치가 이어지게 한다.
/// 같은 건물을 다시 가져오면 이전에 다시 만든 요소를 지우고 새로 만든다. 꼬리표 없는 직접 모델링 지하 요소가 이미 있으면 '직접 모델링' 요소는 건너뜀.</summary>
public static class ModelImport
{
    const string WebTag = "SFWeb";                       // 다시 만든 '직접 모델링' 요소

    record El(string Id, string Kind, string Source, double Z0, double Z1, List<(double X, double Y, double Z)> V, JsonObject Props)
    {
        public List<(double X, double Y)> XY => V.Select(p => (p.X, p.Y)).ToList();
        public string? T(string k) => Props[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        public double? N(string k) => Props[k] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        public bool B(string k) => Props[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    /// <summary>판정 서버의 그 건물 모델. 없거나 서버가 꺼져 있으면 null.</summary>
    public static JsonObject? Fetch(string webId)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var r = http.GetAsync($"{AnalyzeCommand.Server}/api/revit/model/{Uri.EscapeDataString(webId)}").GetAwaiter().GetResult();
            if (!r.IsSuccessStatusCode) return null;
            return JsonNode.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult())?.AsObject();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warn("웹 모델을 받지 못함: " + ex.Message);
            return null;
        }
    }

    static string? TagOf(string source, string webId) => source switch
    {
        "자동 생성" => $"{SharedParams.AutoTag}:{webId}",
        "판정 표시" => $"{AnalyzeCommand.MarkerTag}:{webId}",
        "차수판" => $"{BarrierCommand.Tag}:{webId}",
        "직접 모델링" => $"{WebTag}:{webId}",
        _ => null,
    };

    public static string Rebuild(Document doc, string webId, JsonObject model)
    {
        var els = new List<El>();
        foreach (var n in model["elements"]!.AsArray())
        {
            var o = n!.AsObject();
            var src = o["source"]!.GetValue<string>();
            var kind = o["kind"]!.GetValue<string>();
            if (src == "가져오기" && kind == "wall") continue;               // 외곽 벽은 가져오기가 만듦
            if (kind == "stair") continue;                                    // Revit 계단 객체는 지원 안 함 (경사 바닥만)
            var v = o["v"]!.AsArray().Select(x => x!.GetValue<double>()).ToList();
            var pts = Enumerable.Range(0, v.Count / 3).Select(i => (v[3 * i], v[3 * i + 1], v[3 * i + 2])).ToList();
            var z = o["z"]!.AsArray();
            els.Add(new El(o["id"]!.GetValue<string>(), kind, src, z[0]!.GetValue<double>(), z[1]!.GetValue<double>(), pts,
                           o["props"] as JsonObject ?? new JsonObject()));
        }
        if (els.Count == 0) return "웹 모델: 다시 만들 지하 요소 없음";

        var walls0 = GenerateCommand.BuildingWalls(doc, webId);
        var notes = new List<string>();
        if (HasUntaggedBasement(doc, walls0) && els.Any(e => e.Source == "직접 모델링"))
        {
            els.RemoveAll(e => e.Source == "직접 모델링");
            notes.Add("프로젝트에 직접 그린 지하 요소가 있어 웹의 '직접 모델링' 요소는 다시 만들지 않음");
        }

        // ① 패밀리 (읽기는 트랜잭션 밖)
        var tpl = FamilyFactory.FindTemplate(doc.Application);
        var fam = new Dictionary<string, Family>();
        Family Get(string name, Func<Family> make) =>
            fam.TryGetValue(name, out var f) ? f : fam[name] = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                .FirstOrDefault(x => x.Name == name) ?? make();
        foreach (var e in els)
        {
            var (_, u0, u1, _, _) = Geometry2D.MinAreaRect(e.XY);
            double w = Math.Max(0.3, e.N("폭_m") ?? (u1 - u0)), h = Math.Max(0.3, e.Z1 - (e.N("문턱높이_m") ?? e.Z0));
            if (e.Kind is "door" or "window")
            {
                bool win = e.Kind == "window";
                var name = $"SF_{(win ? "창" : "문")}_{Math.Round(w * 1000):0}x{Math.Round(h * 1000):0}";
                if (!fam.ContainsKey(name)) fam[name] = FamilyFactory.Hosted(doc, win, name, w, h);
            }
            else if (e.Kind == "marker")
                Get(AnalyzeCommand.MarkerFamily, () => FamilyFactory.CreateAndLoad(doc, tpl, AnalyzeCommand.MarkerFamily, 0.3, 0.3, 0.3));
            else if (e.Kind == "barrier")
            {
                var name = $"SF_차수판_{Math.Round((u1 - u0) * 1000):0}x{Math.Round((e.Z1 - e.Z0) * 1000):0}";
                Get(name, () => FamilyFactory.CreateAndLoad(doc, tpl, name, u1 - u0, 0.06, e.Z1 - e.Z0));
            }
        }

        // ② 요소 만들기
        var made = new Dictionary<string, int>();
        void Count(string k) => made[k] = made.GetValueOrDefault(k) + 1;
        using var t = new Transaction(doc, "침수위험: 웹 모델 불러오기");
        t.SetFailureHandlingOptions(t.GetFailureHandlingOptions().SetFailuresPreprocessor(new GenerateCommand.AutoResolveJoins()));
        t.Start();
        SharedParams.Ensure(doc);
        SharedParams.EnsureScenario(doc);
        var tags = new[] { "자동 생성", "판정 표시", "차수판", "직접 모델링" }.Select(s => TagOf(s, webId)!).ToHashSet();
        var old = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => SharedParams.Comments(e) is { } c && tags.Contains(c)).Select(e => e.Id).ToList();
        if (old.Count > 0) { doc.Delete(old); notes.Add($"이전 요소 {old.Count}개를 지우고 다시 만듦"); }
        var ground = Levels.Ensure(doc, "SF 지면", 0);
        var floorType = doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType);
        var wallType = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
        var floors = new Dictionary<El, Floor>();
        var inner = new List<Wall>();

        foreach (var e in els.Where(e => e.Kind is "floor" or "ramp"))
        {
            var f = e.Kind == "ramp" ? Ramp(doc, e, GenerateCommand.StairFloorType(doc, floorType), ground) : Flat(doc, e, floorType, ground);
            if (f == null) { notes.Add($"바닥 {e.Id}을 만들지 못함"); continue; }
            Stamp(f, e, webId);
            floors[e] = f;
            Count(e.Kind == "ramp" ? "경사 바닥(계단)" : "바닥");
        }
        foreach (var e in els.Where(e => e.Kind == "wall"))
        {
            var (c, dir, _) = Axis(e);                                       // 중심 ± 긴 변의 절반 = 벽 중심선 양 끝
            if (dir.GetLength() < Coords.M(0.1)) continue;
            XYZ a = c - dir / 2, b = c + dir / 2;
            var w = Wall.Create(doc, Line.CreateBound(a, b), wallType, ground.Id, Coords.M(e.Z1 - e.Z0), Coords.M(e.Z0), false, false);
            GenerateCommand.NoAutoJoin(w);
            Stamp(w, e, webId);
            inner.Add(w);
            Count("내부 벽");
        }
        doc.Regenerate();
        var lowest = floors.Values.Select(f => f.get_BoundingBox(null)).Where(b => b != null).Select(b => b!.Min.Z).DefaultIfEmpty(double.NaN).Min();
        if (!double.IsNaN(lowest)) GenerateCommand.FitOutlineWalls(doc, walls0, lowest);   // 외곽 벽 아래끝을 지하 바닥 밑까지
        doc.Regenerate();

        var ring = walls0.Select(w => ((LocationCurve)w.Location).Curve.GetEndPoint(0)).Select(p => (Coords.ToM(p.X), Coords.ToM(p.Y))).ToList();
        FamilySymbol? unitDoor = null;
        foreach (var e in els.Where(e => e.Kind is "door" or "window"))
        {
            bool win = e.Kind == "window", inlet = e.B("웹_유입구") || e.Source == "가져오기";
            var (center, dir, _) = Axis(e);
            var host = Nearest(inlet ? walls0 : inner.Concat(walls0), center);
            if (host == null) { notes.Add($"{(win ? "창" : "문")} {e.Id}: 붙일 벽 없음"); continue; }
            var line = (Line)((LocationCurve)host.Location).Curve;
            var p = line.Project(new XYZ(center.X, center.Y, line.GetEndPoint(0).Z))?.XYZPoint ?? center;
            double sill = e.N("문턱높이_m") ?? e.Z0, w = Math.Max(0.3, e.N("폭_m") ?? Coords.ToM(dir.GetLength()));
            FamilySymbol sym;
            bool unit = !inlet && !win;
            if (unit)
            {
                unitDoor ??= GenerateCommand.DoorSymbol(doc);
                sym = unitDoor != null ? GenerateCommand.SizedDoor(doc, unitDoor, w)
                    : (FamilySymbol)doc.GetElement(fam[$"SF_문_{Math.Round(w * 1000):0}x{Math.Round(Math.Max(0.3, e.Z1 - sill) * 1000):0}"].GetFamilySymbolIds().First());
            }
            else
                sym = (FamilySymbol)doc.GetElement(fam[$"SF_{(win ? "창" : "문")}_{Math.Round(w * 1000):0}x{Math.Round(Math.Max(0.3, e.Z1 - sill) * 1000):0}"].GetFamilySymbolIds().First());
            if (!sym.IsActive) sym.Activate();
            var inst = doc.Create.NewFamilyInstance(new XYZ(p.X, p.Y, ground.Elevation), sym, host, ground, StructuralType.NonStructural);
            inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.Set(Coords.M(sill));
            doc.Regenerate();
            if (inlet)
            {
                var fo = inst.FacingOrientation;                              // 바깥을 향하게
                if (Geometry2D.Inside(ring, Coords.ToM(p.X) + fo.X * 0.5, Coords.ToM(p.Y) + fo.Y * 0.5)) inst.flipFacing();
            }
            else if (unit) MatchSwing(doc, inst, e, floors, ground, sill);
            Stamp(inst, e, webId);
            Count(win ? "창" : inlet ? "출입문" : "세대 문");
        }
        foreach (var e in els.Where(e => e.Kind is "marker" or "barrier"))
        {
            var (c, dir, _) = Axis(e);
            var name = e.Kind == "marker" ? AnalyzeCommand.MarkerFamily
                : $"SF_차수판_{Math.Round(Coords.ToM(dir.GetLength()) * 1000):0}x{Math.Round((e.Z1 - e.Z0) * 1000):0}";
            if (!fam.TryGetValue(name, out var f)) continue;
            var sym = (FamilySymbol)doc.GetElement(f.GetFamilySymbolIds().First());
            if (!sym.IsActive) sym.Activate();
            var p0 = new XYZ(c.X, c.Y, ground.Elevation);
            var inst = doc.Create.NewFamilyInstance(p0, sym, ground, StructuralType.NonStructural);
            inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)?.Set(Coords.M(e.Z0));
            if (e.Kind == "barrier") ElementTransformUtils.RotateElement(doc, inst.Id, Line.CreateBound(p0, p0 + XYZ.BasisZ), Math.Atan2(dir.Y, dir.X));
            Stamp(inst, e, webId);
            if (e.Kind == "barrier") SharedParams.SetText(inst, SharedParams.WebId, webId);
            Count(e.Kind == "marker" ? "판정 표시" : "차수판");
        }
        // 문 없는 출입구(AI 판정의 유입구, 문 없음): 외곽 벽에 개구부를 다시 뚫는다 (표시 객체 위치, 턱 높이부터 2.1m)
        foreach (var e in els.Where(e => e.Kind == "marker" && e.T("FL_연결유형") == "유입구" && e.T("FL_유입구문유무") == "없음"))
        {
            var (c, _, _) = Axis(e);
            var host = Nearest(walls0, c);
            if (host == null) continue;
            var line = (Line)((LocationCurve)host.Location).Curve;
            var p = line.Project(new XYZ(c.X, c.Y, line.GetEndPoint(0).Z))?.XYZPoint ?? c;
            var d = line.Direction.Normalize() * Coords.M((e.N("FL_폭B_m") ?? 1.0) / 2);
            double zc = Coords.M(e.N("FL_턱상단표고_m") ?? e.Z0);
            try
            {
                var op = doc.Create.NewOpening(host, new XYZ(p.X - d.X, p.Y - d.Y, zc), new XYZ(p.X + d.X, p.Y + d.Y, zc + Coords.M(2.1)));
                Count("출입구 개구부");
            }
            catch (Exception ex) { notes.Add($"출입구 개구부 {e.Id}: {ex.Message}"); }
        }
        if (els.Any(e => e.Source == "자동 생성"))
            foreach (var w in walls0) SharedParams.SetBool(w, SharedParams.FlAuto, true);
        t.Commit();
        var sum = "웹 모델에서 다시 만든 요소: " + (made.Count == 0 ? "없음" : string.Join(", ", made.Select(kv => $"{kv.Key} {kv.Value}")));
        Log.Info(sum + (notes.Count > 0 ? " / " + string.Join(" / ", notes) : ""));
        return sum + (notes.Count > 0 ? "\n참고: " + string.Join(" / ", notes) : "");
    }

    /// <summary>요소 형상의 최소 외접 사각형: 가운데(지면 높이), 긴 변 방향 벡터(길이 = 긴 변), 짧은 변 길이(m).</summary>
    static (XYZ Center, XYZ Dir, double ShortM) Axis(El e)
    {
        var (ang, u0, u1, v0, v1) = Geometry2D.MinAreaRect(e.XY);
        (double, double) XY(double u, double v) => (u * Math.Cos(ang) - v * Math.Sin(ang), u * Math.Sin(ang) + v * Math.Cos(ang));
        var (ax, ay) = XY(u0, (v0 + v1) / 2);
        var (bx, by) = XY(u1, (v0 + v1) / 2);
        return (Coords.Local((ax + bx) / 2, (ay + by) / 2), Coords.Local(bx - ax, by - ay), v1 - v0);
    }

    static Floor? Flat(Document doc, El e, ElementId type, Level lv)
    {
        var hull = Geometry2D.Hull(e.XY);
        if (hull.Count < 3) return null;
        var loop = new CurveLoop();
        for (int i = 0; i < hull.Count; i++)
        {
            var a = Coords.Local(hull[i].X, hull[i].Y);
            var b = Coords.Local(hull[(i + 1) % hull.Count].X, hull[(i + 1) % hull.Count].Y);
            if (a.DistanceTo(b) > Coords.M(0.01)) loop.Append(Line.CreateBound(a, b));
        }
        var f = Floor.Create(doc, new List<CurveLoop> { loop }, type, lv.Id);
        f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(Coords.M(e.Z1));
        return f;
    }

    /// <summary>경사 바닥: 최소 외접 사각형, 높은 끝 = 가장 높은 꼭짓점들이 모인 쪽. 윗면 높이는 판정 값(상단·하단 표고)이 있으면 그것.</summary>
    static Floor? Ramp(Document doc, El e, ElementId type, Level lv)
    {
        var (ang, u0, u1, v0, v1) = Geometry2D.MinAreaRect(e.XY);
        if (u1 - u0 < 0.1) return null;
        var uv = e.V.Select(p => (U: p.X * Math.Cos(ang) + p.Y * Math.Sin(ang), p.Z)).ToList();
        double hiU = uv.Where(q => q.Z >= e.Z1 - 0.02).Average(q => q.U);
        bool highAtU1 = Math.Abs(hiU - u1) < Math.Abs(hiU - u0);
        double uHigh = highAtU1 ? u1 : u0, uLow = highAtU1 ? u0 : u1;
        double zHigh = e.N("FL_상단표고_m") ?? e.Z1;
        double zLow = e.N("FL_하단표고_m") ?? uv.Where(q => Math.Abs(q.U - uLow) < 0.05).Select(q => q.Z).DefaultIfEmpty(e.Z0).Max();
        (double, double) XY(double u, double v) => (u * Math.Cos(ang) - v * Math.Sin(ang), u * Math.Sin(ang) + v * Math.Cos(ang));
        var loop = new CurveLoop();
        var c = new[] { XY(u0, v0), XY(u1, v0), XY(u1, v1), XY(u0, v1) }.Select(q => Coords.Local(q.Item1, q.Item2)).ToList();
        for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(c[i], c[(i + 1) % 4]));
        double vm = (v0 + v1) / 2;
        var (lx, ly) = XY(uLow, vm);
        var (hx, hy) = XY(uHigh, vm);
        var f = Floor.Create(doc, new List<CurveLoop> { loop }, type, lv.Id, false, Line.CreateBound(Coords.Local(lx, ly), Coords.Local(hx, hy)),
                             (zHigh - zLow) / (u1 - u0));
        f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(Coords.M(zLow));
        return f;
    }

    static Wall? Nearest(IEnumerable<Wall> walls, XYZ p)
    {
        Wall? best = null;
        double bd = Coords.M(0.6);
        foreach (var w in walls)
        {
            var c = ((LocationCurve)w.Location).Curve;
            var d = c.Distance(new XYZ(p.X, p.Y, c.GetEndPoint(0).Z));
            if (d < bd) { bd = d; best = w; }
        }
        return best;
    }

    /// <summary>세대 문 열림 방향을 판정 값(FL_열림방향)에 맞춘다: 바깥여닫이 = 문 앞 노드(복도) 쪽으로 열림.</summary>
    static void MatchSwing(Document doc, FamilyInstance inst, El e, Dictionary<El, Floor> floors, Level ground, double sill)
    {
        var swing = e.T("FL_열림방향");
        var node = e.T("FL_문앞노드ID");
        if (swing is not ("바깥여닫이" or "안여닫이") || node == null) return;
        var nf = floors.FirstOrDefault(kv => kv.Key.T("FL_노드ID") == node).Key;
        if (nf == null || inst.Location is not LocationPoint lp) return;
        var hull = Geometry2D.Hull(nf.XY);
        var cen = Coords.Local(hull.Average(q => q.X), hull.Average(q => q.Y));
        var view = GenerateCommand.CheckView(doc, ground, sill);
        int side = GenerateCommand.SwingSide(inst, view, out _);
        var fo = inst.FacingOrientation;
        bool facingNode = fo.X * (cen.X - lp.Point.X) + fo.Y * (cen.Y - lp.Point.Y) > 0;
        if ((facingNode == (side > 0)) != (swing == "바깥여닫이")) { inst.flipFacing(); doc.Regenerate(); }
    }

    /// <summary>꼬리표·출처 표시와 웹 모델의 속성을 그대로 다시 쓴다.</summary>
    static void Stamp(Element el, El e, string webId)
    {
        if (TagOf(e.Source, webId) is { } tag) SharedParams.Tag(el, tag);
        if (e.Source == "자동 생성") SharedParams.SetBool(el, SharedParams.FlAuto, true);
        foreach (var (k, v) in e.Props)
        {
            if (v is not JsonValue jv) continue;
            if (k.StartsWith("FL_"))
            {
                using var jd = JsonDocument.Parse(jv.ToJsonString());
                SharedParams.SetFl(el, k, jd.RootElement);
            }
            else if (k is SharedParams.Kind or SharedParams.NodeId or SharedParams.Entry or SharedParams.Assumed && jv.TryGetValue<string>(out var s))
                SharedParams.SetText(el, k, s);
            else if (k == SharedParams.HasBarrier && jv.TryGetValue<bool>(out var b))
                SharedParams.SetBool(el, k, b);
            else if (k == SharedParams.BarrierH && jv.TryGetValue<double>(out var d))
                SharedParams.SetLenM(el, k, d);
        }
    }

    /// <summary>꼬리표 없는(사람이 직접 그린) 지하 바닥·벽·문이 이 건물 근처에 있는지.</summary>
    static bool HasUntaggedBasement(Document doc, List<Wall> walls)
    {
        var bb = walls.Select(w => w.get_BoundingBox(null)).Where(b => b != null).ToList();
        if (bb.Count == 0) return false;
        double pad = Coords.M(3.5);
        double x0 = bb.Min(b => b!.Min.X) - pad, x1 = bb.Max(b => b!.Max.X) + pad, y0 = bb.Min(b => b!.Min.Y) - pad, y1 = bb.Max(b => b!.Max.Y) + pad;
        return new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => e.Category?.BuiltInCategory is BuiltInCategory.OST_Floors or BuiltInCategory.OST_Walls or BuiltInCategory.OST_Doors)
            .Where(e => string.IsNullOrEmpty(SharedParams.Comments(e)))
            .Any(e => e.get_BoundingBox(null) is { } b && b.Min.Z < -Coords.M(0.05) && b.Max.X > x0 && b.Min.X < x1 && b.Max.Y > y0 && b.Min.Y < y1);
    }
}
