using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace SillimFlood;

/// <summary>웹 ↔ Revit 교환 파일 (schema sillim-flood-revit/1, src/revit/sync.py와 같은 형식). 길이 단위 m, 좌표는 건물 기준.</summary>
public sealed class ExchangeDoc
{
    public const string SchemaName = "sillim-flood-revit/1";

    [JsonPropertyName("schema")] public string Schema { get; set; } = SchemaName;
    [JsonPropertyName("web_id")] public string WebId { get; set; } = "";
    [JsonPropertyName("jibun")] public string? Jibun { get; set; }
    [JsonPropertyName("exported_at")] public string? ExportedAt { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("crs")] public string Crs { get; set; } = "EPSG:5186";
    [JsonPropertyName("units")] public string Units { get; set; } = "m";
    [JsonPropertyName("origin")] public Origin Origin { get; set; } = new();
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("building")] public BuildingInfo Building { get; set; } = new();
    [JsonPropertyName("nodes")] public List<Node> Nodes { get; set; } = new();
    /// <summary>시나리오 분석 자료 (docs/scenario_contract.md 건물 항목 모양). 웹 ingest가 scenarios.json에 통째로 쓴다. 없으면 건드리지 않음.</summary>
    [JsonPropertyName("scenario")] public System.Text.Json.Nodes.JsonObject? Scenario { get; set; }

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static ExchangeDoc Load(string path) => Parse(File.ReadAllText(path));

    public static ExchangeDoc Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<ExchangeDoc>(json, Opt)
                  ?? throw new InvalidDataException("빈 파일");
        if (doc.Schema != SchemaName) throw new InvalidDataException($"형식이 다름: {doc.Schema} (기대 {SchemaName})");
        if (string.IsNullOrWhiteSpace(doc.WebId)) throw new InvalidDataException("web_id 없음");
        return doc;
    }

    public void Save(string path) => File.WriteAllText(path, ToJson());

    public string ToJson() => JsonSerializer.Serialize(this, Opt);

    /// <summary>형상 없는 공간망 노드를 벽 매개변수에 보관할 한 줄 JSON.</summary>
    public static string NodesToJson(List<Node> nodes) =>
        JsonSerializer.Serialize(nodes, new JsonSerializerOptions(Opt) { WriteIndented = false });

    public static List<Node> NodesFromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<List<Node>>(json, Opt) ?? new();
}

public sealed class Origin
{
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    [JsonPropertyName("gl_m")] public double? GlM { get; set; }

    public string Encode() => FormattableString.Invariant($"{X},{Y},{GlM}");

    public static Origin Decode(string s)
    {
        var p = s.Split(',');
        return new Origin
        {
            X = double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture),
            Y = double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture),
            GlM = p.Length > 2 && p[2].Length > 0 ? double.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture) : null,
        };
    }
}

public sealed class BuildingInfo
{
    [JsonPropertyName("footprint")] public List<double[]> Footprint { get; set; } = new();
    [JsonPropertyName("floors_down")] public int FloorsDown { get; set; }
    [JsonPropertyName("floors_up")] public int FloorsUp { get; set; }
    [JsonPropertyName("height_m")] public double HeightM { get; set; }
}

/// <summary>공간망 노드 (src/engine/indoor.py). 계산에 쓰는 속성만; kind는 이름표.</summary>
public sealed class Node
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("storage")] public bool? Storage { get; set; }
    [JsonPropertyName("next")] public string? Next { get; set; }
    [JsonPropertyName("entry")] public string? Entry { get; set; }
    [JsonPropertyName("sill_m")] public double? SillM { get; set; }
    [JsonPropertyName("width_m")] public double? WidthM { get; set; }
    [JsonPropertyName("barrier_m")] public double? BarrierM { get; set; }
    [JsonPropertyName("check_valve")] public bool? CheckValve { get; set; }
    [JsonPropertyName("area_m2")] public double? AreaM2 { get; set; }
    [JsonPropertyName("floor_m")] public double? FloorM { get; set; }
    [JsonPropertyName("height_m")] public double? HeightM { get; set; }
    [JsonPropertyName("occupied")] public bool? Occupied { get; set; }
    [JsonPropertyName("drain_cda_m2")] public double? DrainCdaM2 { get; set; }
    [JsonPropertyName("assumed")] public List<string>? Assumed { get; set; }
    [JsonPropertyName("position")] public Pos? Position { get; set; }

    [JsonIgnore] public bool IsStorage => Storage == true;
    [JsonIgnore] public bool IsEntry => !string.IsNullOrEmpty(Entry) && Entry != "none";
}

public sealed class Pos
{
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
}
