using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>관리자가 직접 놓은 창·문 → 웹 공간망의 지표수 입구 노드.
/// 가져온 건물의 외곽 벽에 호스트된 창·문(카테고리 창·문, [창·문 배치]로 만든 것이든 아무 창·문 패밀리든)이 대상이다.
/// 반지하 자동 생성(SFAutoGen) 문은 제외 (실내 세대 문). 하나라도 놓였으면 웹에서 온 창·출입구 입력을 이것으로 바꾼다.
/// 문턱 = 실제 놓인 높이(레벨 + 창턱 높이, 지면 0 기준), 폭 = 유형 폭, 차수판 = 공유 매개변수 '차수판여부'·'차수판높이'.</summary>
public static class Openings
{
    public static List<FamilyInstance> Placed(Document doc, string webId)
    {
        var wallIds = GenerateCommand.BuildingWalls(doc, webId).Select(w => w.Id).ToHashSet();
        return new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
            .Where(fi => fi.Category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows)
            .Where(fi => fi.Host != null && wallIds.Contains(fi.Host.Id))
            .Where(fi => SharedParams.Comments(fi) is not { } c || !c.StartsWith(SharedParams.AutoTag + ":"))
            .OrderBy(fi => fi.Id.Value).ToList();
    }

    public static bool IsWindow(FamilyInstance fi) => fi.Category?.BuiltInCategory == BuiltInCategory.OST_Windows;

    /// <summary>놓인 창·문마다 웹으로 가는 노드 ID (내보내기와 차수판 설계가 같은 ID를 쓰도록 한 곳에서).
    /// '노드ID' 매개변수가 있으면 그것, 없으면 window1·door1… (놓인 순서), 형상 없는 노드 ID와 겹치면 뒤에 요소 번호.</summary>
    public static List<(FamilyInstance Fi, string Id)> Ids(List<Node> nodes, List<FamilyInstance> placed)
    {
        var used = nodes.Where(n => n.Entry != "surface").Select(n => n.Id).ToHashSet();
        var out_ = new List<(FamilyInstance, string)>();
        int kw = 0, kd = 0;
        foreach (var fi in placed)
        {
            var id = SharedParams.Text(fi, SharedParams.NodeId) ?? (IsWindow(fi) ? $"window{++kw}" : $"door{++kd}");
            while (!used.Add(id)) id += "_" + fi.Id.Value;
            out_.Add((fi, id));
        }
        return out_;
    }

    /// <summary>놓인 창·문이 있으면 웹에서 온 지표수 입구 노드를 이것들로 바꾼 노드 목록. 없으면 그대로.
    /// 물이 가는 곳(연결대상ID): 매개변수에 적었으면 그것, 아니면 창 → 사람이 사는 칸(세대), 문 → 흐름의 첫 칸(계단실 등).</summary>
    public static List<Node> Merge(List<Node> nodes, List<FamilyInstance> placed)
    {
        if (placed.Count == 0) return nodes;
        var storage = nodes.Where(n => n.IsStorage).ToList();
        var ids = storage.Select(n => n.Id).ToHashSet();
        var targeted = storage.Select(n => n.Next).Where(n => n != null).ToHashSet();
        var occupied = storage.FirstOrDefault(n => n.Occupied == true) ?? storage.LastOrDefault();
        var head = storage.FirstOrDefault(n => !targeted.Contains(n.Id)) ?? storage.FirstOrDefault();
        var outNodes = nodes.Where(n => n.Entry != "surface").ToList();
        foreach (var (fi, id) in Ids(nodes, placed))
        {
            bool win = IsWindow(fi);
            var next = SharedParams.Text(fi, SharedParams.Next);
            if (next == null || !ids.Contains(next)) next = win ? occupied?.Id : head?.Id;
            var n = new Node
            {
                Id = id, Kind = SharedParams.Text(fi, SharedParams.Kind) ?? (win ? "창문" : "출입문"), Entry = "surface", Next = next,
                SillM = ImportCommand.HostedSillM(fi), WidthM = ImportCommand.HostedWidthM(fi), Assumed = new List<string>(),
            };
            if (SharedParams.Bool(fi, SharedParams.HasBarrier) == true) n.BarrierM = SharedParams.LenM(fi, SharedParams.BarrierH);
            if (fi.Location is LocationPoint lp)
                n.Position = new Pos { X = Math.Round(Coords.ToM(lp.Point.X), 3), Y = Math.Round(Coords.ToM(lp.Point.Y), 3) };
            outNodes.Add(n);
        }
        return outNodes;
    }
}
