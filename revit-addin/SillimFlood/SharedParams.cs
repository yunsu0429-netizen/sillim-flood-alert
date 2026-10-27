using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;

namespace SillimFlood;

/// <summary>공유 매개변수: 공유 매개변수 파일 하나(%APPDATA%\SillimFlood\SillimFlood_SharedParams.txt)에 정의하고
/// 벽·일반 모델·창·문에 인스턴스 매개변수로 바인딩. 이미 있는 이름은 다시 만들지 않는다.</summary>
public static class SharedParams
{
    public const string Group = "침수위험";
    public const string WebId = "웹_ID";            // Revit 요소와 웹 자료를 잇는 유일한 고리 (건물 gid)
    public const string NodeId = "노드ID";
    public const string Kind = "공간유형";
    public const string Storage = "저류공간여부";
    public const string Next = "연결대상ID";
    public const string Entry = "진입점";            // none / surface / sewer
    public const string Sill = "문턱높이";
    public const string Width = "입구폭";
    public const string HasBarrier = "차수판여부";
    public const string BarrierH = "차수판높이";
    public const string CheckValve = "체크밸브";       // 있음 / 없음 / 모름
    public const string Area = "바닥면적";
    public const string FloorZ = "바닥높이";
    public const string SpillH = "넘침높이";
    public const string Occupied = "사는곳";
    public const string DrainCda = "배수구CdA_m2";
    public const string Assumed = "가정값";
    public const string OriginP = "원점";
    public const string NodesJson = "공간망자료";      // 형상 없는 공간망 노드(계단실·세대·하수 역류)를 JSON으로 외곽 벽에 보관

    // 관리 화면(지형·건물 매스) 전용
    public const string Jibun = "지번";
    public const string Banjiha = "반지하여부";
    public const string GradeP = "침수등급";
    public const string ScoreP = "위험점수";
    public const string TFloodP = "유입예상분";
    public const string VulnerableP = "평상시취약";
    public const string Bid = "건물번호";            // 판정 서버 배열 번호 (등급 갱신용, 자료버전과 함께 확인)
    public const string DatasetP = "자료버전";        // 판정 서버 건물 총수 — 다르면 등급 갱신을 거부
    public const string GradeAt = "등급기준";         // 등급의 기준(실시간 시각 / 재생 시각)
    public const string GaugeUtil = "하수관용량대비";

    public const string TagValue = "WebImport";       // Comments 꼬리표: 건물 1동 가져오기로 만든 요소
    public const string SiteTag = "WebSite";          // Comments 꼬리표: 관리 화면(지형·건물 매스)으로 만든 요소
    public const string AutoTag = "SFAutoGen";        // Comments 꼬리표: 테스트용 반지하 자동 생성으로 만든 요소 (삭제 대상)

    // 시나리오 분석 (docs/scenario_contract.md §4) — 기존 매개변수와 겹치지 않는 새 항목만 FL_ 접두어
    public const string FlAuto = "FL_자동생성";
    public const string FlAutoType = "FL_자동생성유형";   // A / B / C
    public const string FlAutoSeed = "FL_자동생성시드";

    static readonly (string Name, ForgeTypeId Spec)[] Defs =
    {
        (WebId, SpecTypeId.String.Text), (NodeId, SpecTypeId.String.Text), (Kind, SpecTypeId.String.Text),
        (Storage, SpecTypeId.Boolean.YesNo), (Next, SpecTypeId.String.Text), (Entry, SpecTypeId.String.Text),
        (Sill, SpecTypeId.Length), (Width, SpecTypeId.Length), (HasBarrier, SpecTypeId.Boolean.YesNo),
        (BarrierH, SpecTypeId.Length), (CheckValve, SpecTypeId.String.Text), (Area, SpecTypeId.Area),
        (FloorZ, SpecTypeId.Length), (SpillH, SpecTypeId.Length), (Occupied, SpecTypeId.Boolean.YesNo),
        (DrainCda, SpecTypeId.Number), (Assumed, SpecTypeId.String.Text), (OriginP, SpecTypeId.String.Text),
        (NodesJson, SpecTypeId.String.Text),
        (Jibun, SpecTypeId.String.Text), (Banjiha, SpecTypeId.Boolean.YesNo), (GradeP, SpecTypeId.String.Text),
        (ScoreP, SpecTypeId.Number), (TFloodP, SpecTypeId.Number), (VulnerableP, SpecTypeId.Boolean.YesNo),
        (Bid, SpecTypeId.String.Text), (DatasetP, SpecTypeId.String.Text), (GradeAt, SpecTypeId.String.Text),
        (GaugeUtil, SpecTypeId.Number),
    };

    /// <summary>AI 판정 매개변수 (docs/scenario_contract.md §4). 이름 끝 _m = 길이, _m2 = 면적 — 값 쓰기도 이 규칙으로 변환.</summary>
    public static readonly string[] FlText =
    {
        "FL_AI분석일시", "FL_AI분석모델", "FL_검토메모", "FL_객체역할", "FL_AI판단근거", "FL_AI확신도", "FL_노드ID", "FL_노드명",
        "FL_상부덮개", "FL_연결ID", "FL_연결유형", "FL_상류노드ID", "FL_하류노드ID", "FL_유입구문유무", "FL_문ID", "FL_세대명",
        "FL_문앞노드ID", "FL_열림방향",
    };
    public static readonly string[] FlLen =
        { "FL_기준지표면표고_m", "FL_바닥표고_m", "FL_폭B_m", "FL_턱상단표고_m", "FL_상단표고_m", "FL_하단표고_m", "FL_막힘기준수심_m",
          "FL_차수판높이_m" };
    public static readonly string[] FlArea =
        { "FL_총면적_m2", "FL_제외면적_m2", "FL_유효면적_m2", "FL_강우노출면적_m2", "FL_계단투영면적_m2" };
    public static readonly string[] FlYesNo = { "FL_시나리오B_대상", "FL_관리자검토완료", "FL_관리자확정", "FL_판정대상" };
    public const string FlLocked = "FL_관리자확정";

    static readonly (string Name, ForgeTypeId Spec)[] FlDefs =
        new (string, ForgeTypeId)[] { (FlAuto, SpecTypeId.Boolean.YesNo), (FlAutoType, SpecTypeId.String.Text), (FlAutoSeed, SpecTypeId.String.Text) }
        .Concat(FlText.Select(n => (n, SpecTypeId.String.Text))).Concat(FlLen.Select(n => (n, SpecTypeId.Length)))
        .Concat(FlArea.Select(n => (n, SpecTypeId.Area))).Concat(FlYesNo.Select(n => (n, SpecTypeId.Boolean.YesNo))).ToArray();

    /// <summary>JSON 값 하나를 이름 규칙(단위)에 맞춰 쓴다. 반환: 썼는지.</summary>
    public static bool SetFl(Element e, string name, System.Text.Json.JsonElement v)
    {
        var p = e.LookupParameter(name);
        if (p == null || p.IsReadOnly) return false;
        switch (v.ValueKind)
        {
            case System.Text.Json.JsonValueKind.True: case System.Text.Json.JsonValueKind.False: return p.Set(v.GetBoolean() ? 1 : 0);
            case System.Text.Json.JsonValueKind.Number:
                var d = v.GetDouble();
                return name.EndsWith("_m2") ? p.Set(Coords.M2(d)) : name.EndsWith("_m") ? p.Set(Coords.M(d)) : p.Set(d);
            case System.Text.Json.JsonValueKind.String: return p.Set(v.GetString() ?? "");
            default: return false;
        }
    }

    /// <summary>시나리오 매개변수는 바닥·벽·문·계단·일반 모델에 바인딩 (기존 매개변수 바인딩은 그대로).</summary>
    static readonly BuiltInCategory[] FlCats =
    {
        BuiltInCategory.OST_Floors, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_GenericModel,
    };

    /// <summary>프로젝트에 바인딩된 공유 매개변수의 ElementId (뷰 필터·일람표용).</summary>
    public static ElementId IdOf(Document doc, string name) =>
        new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>()
            .FirstOrDefault(e => e.Name == name)?.Id ?? throw new InvalidOperationException("공유 매개변수 없음: " + name);

    static readonly BuiltInCategory[] Cats =
        { BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Floors };

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SillimFlood", "SillimFlood_SharedParams.txt");

    /// <summary>트랜잭션 안에서 호출. 정의·바인딩이 없을 때만 만든다. 반환: 새로 바인딩한 개수.</summary>
    public static int Ensure(Document doc) => Bind(doc, Defs, Cats);

    /// <summary>트랜잭션 안에서 호출. 시나리오 분석용 FL_ 매개변수.</summary>
    public static int EnsureScenario(Document doc) => Bind(doc, FlDefs, FlCats);

    static int Bind(Document doc, (string Name, ForgeTypeId Spec)[] defs, BuiltInCategory[] bics)
    {
        Application app = doc.Application;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (!File.Exists(FilePath)) File.WriteAllText(FilePath, "");
        var prev = app.SharedParametersFilename;
        app.SharedParametersFilename = FilePath;
        try
        {
            DefinitionFile file = app.OpenSharedParameterFile() ?? throw new InvalidOperationException("공유 매개변수 파일을 열 수 없음: " + FilePath);
            DefinitionGroup group = file.Groups.get_Item(Group) ?? file.Groups.Create(Group);
            var cats = app.Create.NewCategorySet();
            foreach (var bic in bics) cats.Insert(Category.GetCategory(doc, bic));
            int added = 0;
            foreach (var (name, spec) in defs)
            {
                Definition def = group.Definitions.get_Item(name)
                                 ?? group.Definitions.Create(new ExternalDefinitionCreationOptions(name, spec) { Visible = true });
                if (Bound(doc, name) is var (bd, eb) && bd != null)
                {
                    // 이미 바인딩됨: 빠진 범주만 더한다 (예전 프로젝트는 창·문 범주 없이 바인딩되어 있음)
                    var missing = bics.Select(b => Category.GetCategory(doc, b)).Where(c => c != null && !eb!.Categories.Contains(c)).ToList();
                    if (missing.Count == 0) continue;
                    foreach (var c in missing) eb!.Categories.Insert(c);
                    if (!doc.ParameterBindings.ReInsert(bd, eb, GroupTypeId.Data))
                        throw new InvalidOperationException($"매개변수 범주 추가 실패: {name}");
                    added++;
                    continue;
                }
                if (!doc.ParameterBindings.Insert(def, app.Create.NewInstanceBinding(cats), GroupTypeId.Data))
                    throw new InvalidOperationException($"매개변수 바인딩 실패: {name}");
                added++;
            }
            Log.Info($"공유 매개변수 확인: 새로 바인딩 {added}개 ({FilePath})");
            return added;
        }
        finally
        {
            if (!string.IsNullOrEmpty(prev)) app.SharedParametersFilename = prev;
        }
    }

    static (Definition? Def, ElementBinding? Binding) Bound(Document doc, string name)
    {
        var it = doc.ParameterBindings.ForwardIterator();
        while (it.MoveNext())
            if (it.Key is Definition d && d.Name == name) return (d, it.Current as ElementBinding);
        return (null, null);
    }

    // ---- 값 읽기·쓰기 (단위 변환 포함)
    public static void SetText(Element e, string name, string? v)
    {
        var p = e.LookupParameter(name);
        if (p != null && !p.IsReadOnly) p.Set(v ?? "");
    }

    public static void SetBool(Element e, string name, bool? v)
    {
        var p = e.LookupParameter(name);
        if (p != null && !p.IsReadOnly && v.HasValue) p.Set(v.Value ? 1 : 0);
    }

    public static void SetLenM(Element e, string name, double? meters)
    {
        var p = e.LookupParameter(name);
        if (p != null && !p.IsReadOnly && meters.HasValue) p.Set(Coords.M(meters.Value));
    }

    public static void SetAreaM2(Element e, string name, double? sqm)
    {
        var p = e.LookupParameter(name);
        if (p != null && !p.IsReadOnly && sqm.HasValue) p.Set(Coords.M2(sqm.Value));
    }

    public static void SetNum(Element e, string name, double? v)
    {
        var p = e.LookupParameter(name);
        if (p != null && !p.IsReadOnly && v.HasValue) p.Set(v.Value);
    }

    public static string? Text(Element e, string name)
    {
        var s = e.LookupParameter(name)?.AsString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public static bool? Bool(Element e, string name)
    {
        var p = e.LookupParameter(name);
        return p == null || !p.HasValue ? null : p.AsInteger() == 1;
    }

    public static double? LenM(Element e, string name)
    {
        var p = e.LookupParameter(name);
        return p == null || !p.HasValue ? null : Math.Round(Coords.ToM(p.AsDouble()), 4);
    }

    public static double? AreaM2(Element e, string name)
    {
        var p = e.LookupParameter(name);
        return p == null || !p.HasValue ? null : Math.Round(Coords.ToM2(p.AsDouble()), 3);
    }

    public static double? Num(Element e, string name)
    {
        var p = e.LookupParameter(name);
        return p == null || !p.HasValue ? null : p.AsDouble();
    }

    public static string? Comments(Element e) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();

    public static void Tag(Element e, string value = TagValue) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(value);

}
