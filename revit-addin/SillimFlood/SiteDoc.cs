using System.Text.Json;
using System.Text.Json.Serialization;

namespace SillimFlood;

/// <summary>관리 화면용 현장 파일 (src/revit/site.py, schema sillim-flood-revit-site/1). 길이 m, 건물 기준 좌표.</summary>
public sealed class SiteDoc
{
    public const string SchemaName = "sillim-flood-revit-site/1";

    [JsonPropertyName("schema")] public string Schema { get; set; } = "";
    [JsonPropertyName("center_gid")] public string CenterGid { get; set; } = "";
    [JsonPropertyName("center_jibun")] public string? CenterJibun { get; set; }
    [JsonPropertyName("radius_m")] public double RadiusM { get; set; }
    [JsonPropertyName("origin")] public Origin Origin { get; set; } = new();
    [JsonPropertyName("dataset")] public SiteDataset Dataset { get; set; } = new();
    [JsonPropertyName("grades")] public SiteGrades? Grades { get; set; }
    [JsonPropertyName("server")] public string? Server { get; set; }
    [JsonPropertyName("terrain")] public SiteTerrain Terrain { get; set; } = new();
    [JsonPropertyName("contours")] public SiteContours Contours { get; set; } = new();
    [JsonPropertyName("buildings")] public List<SiteBuilding> Buildings { get; set; } = new();
    [JsonPropertyName("gauges")] public List<SiteGauge> Gauges { get; set; } = new();

    public static SiteDoc Load(string path)
    {
        var d = JsonSerializer.Deserialize<SiteDoc>(File.ReadAllText(path)) ?? throw new InvalidDataException("빈 파일");
        if (d.Schema != SchemaName) throw new InvalidDataException($"관리 화면 파일이 아님: {d.Schema} (기대 {SchemaName})");
        return d;
    }
}

public sealed class SiteDataset
{
    [JsonPropertyName("buildings_total")] public int BuildingsTotal { get; set; }
}

public sealed class SiteGrades
{
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("step")] public int Step { get; set; }
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("time")] public string? Time { get; set; }
}

public sealed class SiteTerrain
{
    [JsonPropertyName("step_m")] public double StepM { get; set; }
    [JsonPropertyName("points")] public List<double[]> Points { get; set; } = new();
}

public sealed class SiteContours
{
    [JsonPropertyName("interval_m")] public double IntervalM { get; set; }
    [JsonPropertyName("lines")] public List<SiteContour> Lines { get; set; } = new();
}

public sealed class SiteContour
{
    [JsonPropertyName("elev_m")] public double ElevM { get; set; }
    [JsonPropertyName("z_m")] public double ZM { get; set; }
    [JsonPropertyName("major")] public bool Major { get; set; }
    [JsonPropertyName("points")] public List<double[]> Points { get; set; } = new();
}

public sealed class SiteBuilding
{
    [JsonPropertyName("bid")] public int Bid { get; set; }
    [JsonPropertyName("gid")] public string Gid { get; set; } = "";
    [JsonPropertyName("jibun")] public string? Jibun { get; set; }
    [JsonPropertyName("banjiha")] public bool Banjiha { get; set; }
    [JsonPropertyName("base_m")] public double? BaseM { get; set; }
    [JsonPropertyName("height_m")] public double HeightM { get; set; }
    [JsonPropertyName("floors_up")] public int FloorsUp { get; set; }
    [JsonPropertyName("floors_down")] public int FloorsDown { get; set; }
    [JsonPropertyName("use")] public string? Use { get; set; }
    [JsonPropertyName("footprint")] public List<double[]> Footprint { get; set; } = new();
    [JsonPropertyName("grade")] public int? Grade { get; set; }
    [JsonPropertyName("score")] public double? Score { get; set; }
    [JsonPropertyName("t_flood")] public int? TFlood { get; set; }
    [JsonPropertyName("vulnerable")] public bool? Vulnerable { get; set; }
}

public sealed class SiteGauge
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    [JsonPropertyName("util")] public double? Util { get; set; }
    [JsonPropertyName("level_m")] public double? LevelM { get; set; }
    [JsonPropertyName("location")] public string? Location { get; set; }
}

/// <summary>등급 번호 ↔ 화면 이름 (웹과 같은 4단계 + 판정 불가 / 반지하 아님).</summary>
public static class Grades
{
    public static readonly string[] Ko = { "낮음", "주의", "경고", "위험" };
    public const string NoData = "판정 불가";
    public const string NotTarget = "반지하 아님";

    public static string Name(int? grade, bool banjiha) =>
        !banjiha ? NotTarget : grade is >= 0 and <= 3 ? Ko[grade.Value] : NoData;
}
