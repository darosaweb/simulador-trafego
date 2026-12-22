using System.Text.Json;
using Trafego.Core.Model;
using Trafego.Core.Results;

namespace Trafego.Core.Web;

/// <summary>Um indicador já com o rótulo e o sentido em que é melhor (a página não precisa conhecer os indicadores).</summary>
public sealed class WebIndicator
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public bool LowerIsBetter { get; set; }
    /// <summary>Null = sem valor (ex.: nenhuma viagem medida).</summary>
    public double? Value { get; set; }
}

public sealed class WebInterval
{
    public double Begin { get; set; }
    public double End { get; set; }
    /// <summary>Na ordem dos indicadores da medição.</summary>
    public List<double?> Values { get; set; } = [];
}

public sealed class WebMeasurementResult
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"count", "queue", "travelTime" ou "ferry".</summary>
    public string Kind { get; set; } = "";
    public string KindName { get; set; } = "";
    /// <summary>Os indicadores, com o valor do período todo.</summary>
    public List<WebIndicator> Total { get; set; } = [];
    public List<WebInterval> Intervals { get; set; } = [];
}

public sealed class WebLinkResult
{
    public int Id { get; set; }
    public double? VolumeVph { get; set; }
    public double? MeanSpeedKmh { get; set; }
    public double? DelayPerVehicle { get; set; }
}

/// <summary>
/// Os resultados da simulação que o replay mostra (uma rodada só, a mesma que se vê), para o painel de resultados
/// e a comparação de cenários da página.
/// </summary>
public sealed class WebResults
{
    public List<WebIndicator> Network { get; set; } = [];
    public List<WebMeasurementResult> Measurements { get; set; } = [];
    public List<WebLinkResult> Links { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static WebResults FromJson(string json) => JsonSerializer.Deserialize<WebResults>(json, Json)!;

    public static string KindKey(MeasurementKind kind) => kind switch
    {
        MeasurementKind.Count => "count",
        MeasurementKind.Queue => "queue",
        MeasurementKind.Ferry => "ferry",
        _ => "travelTime",
    };

    public static WebResults From(RunResult run)
    {
        var results = new WebResults();
        foreach (var (key, label, unit) in NetworkKpis.Fields)
            results.Network.Add(new WebIndicator
            {
                Key = key, Label = unit.Length > 0 ? $"{label} ({unit})" : label,
                LowerIsBetter = NetworkKpis.LowerIsBetter(key), Value = Finite(run.Kpis.Get(key)),
            });
        foreach (var m in run.Measurements)
        {
            var fields = MeasurementResult.FieldsOf(m.Kind);
            results.Measurements.Add(new WebMeasurementResult
            {
                Id = m.Id, Name = m.Name, Kind = KindKey(m.Kind), KindName = Measurement.KindName(m.Kind),
                Total = [.. fields.Select(f => new WebIndicator
                {
                    Key = f.Key, Label = f.Label, LowerIsBetter = MeasurementResult.LowerIsBetter(f.Key),
                    Value = Finite(m.Total.GetValueOrDefault(f.Key, double.NaN)),
                })],
                Intervals = [.. m.Intervals.Select(i => new WebInterval
                {
                    Begin = i.Begin, End = i.End,
                    Values = [.. fields.Select(f => Finite(i.Values.GetValueOrDefault(f.Key, double.NaN)))],
                })],
            });
        }
        foreach (var l in run.Links)
            results.Links.Add(new WebLinkResult
            {
                Id = l.LinkId, VolumeVph = Finite(l.VolumeVph), MeanSpeedKmh = Finite(l.MeanSpeedKmh), DelayPerVehicle = Finite(l.DelayPerVehicle),
            });
        return results;
    }

    private static double? Finite(double v) => double.IsFinite(v) ? Math.Round(v, 2) : null;
}
