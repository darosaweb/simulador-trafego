using System.Text.Json;
using System.Text.Json.Serialization;
using Trafego.Core.Geometry;
using Trafego.Core.Model;

namespace Trafego.Core.Web;

/// <summary>Uma pista (link ou conector) pronta para desenhar. Coordenadas em metros, X,Y alternados.</summary>
public sealed class WebRoad
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Travessia de balsa: desenhada como água.</summary>
    public bool Water { get; set; }
    /// <summary>Contorno fechado da pista.</summary>
    public double[] Outline { get; set; } = [];
    /// <summary>Divisas entre faixas (linhas abertas).</summary>
    public List<double[]> Dividers { get; set; } = [];
    /// <summary>Eixo, e o centro e a largura de cada faixa em relação a ele (para as setas de sentido).</summary>
    public double[] Axis { get; set; } = [];
    public double[] Centers { get; set; } = [];
    public double[] Widths { get; set; } = [];
}

/// <summary>Cabeça semafórica: a barra no começo do conector. O replay traz a cor dela a cada instante.</summary>
public sealed class WebSignal
{
    public int ConnectorId { get; set; }
    public int ControllerId { get; set; }
    /// <summary>Índice do grupo no controlador (a posição dele no estado do semáforo no SUMO).</summary>
    public int Group { get; set; }
    public double[] A { get; set; } = [];
    public double[] B { get; set; } = [];
}

/// <summary>Medição no mapa: as barras que atravessam a pista (uma, ou duas no tempo de viagem) e, na fila, a área medida.</summary>
public sealed class WebMeasurement
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"count", "queue" ou "travelTime".</summary>
    public string Kind { get; set; } = "";
    /// <summary>Cada barra: x0, y0, x1, y1.</summary>
    public List<double[]> Bars { get; set; } = [];
    /// <summary>Fila: contorno do trecho a montante em que ela é medida.</summary>
    public double[]? Area { get; set; }
}

/// <summary>Balsa: o replay traz, para cada embarcação, em que link e em que trecho dele o casco está.</summary>
public sealed class WebFerry
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Vessels { get; set; }
    public int Lanes { get; set; }
    public double LaneWidth { get; set; }
}

/// <summary>
/// A rede de um cenário pronta para o visualizador web desenhar: a geometria já vem calculada (contornos,
/// divisas, eixos), para a página só pintar e o desenho ficar igual ao do programa.
/// </summary>
public sealed class WebScene
{
    public string Name { get; set; } = "";
    /// <summary>minX, minY, maxX, maxY das pistas.</summary>
    public double[] Bounds { get; set; } = [];
    public List<WebRoad> Links { get; set; } = [];
    public List<WebRoad> Connectors { get; set; } = [];
    public List<WebSignal> Signals { get; set; } = [];
    public List<WebFerry> Ferries { get; set; } = [];
    public List<WebMeasurement> Measurements { get; set; } = [];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static WebScene FromJson(string json) => JsonSerializer.Deserialize<WebScene>(json, Json)!;

    public static WebScene From(Network net, string name)
    {
        var scene = new WebScene { Name = name };
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Grow(IEnumerable<Vec2> pts)
        {
            foreach (var p in pts)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        foreach (var link in net.Links)
        {
            if (link.Points.Count < 2) continue;
            var axis = link.Axis().Points;
            var half = link.TotalWidth / 2;
            var outline = Ribbon(axis, -half, half);
            Grow(outline);
            scene.Links.Add(new WebRoad
            {
                Id = link.Id,
                Name = link.Name,
                Water = net.FerryOf(link.Id) is not null,
                Outline = Flat(outline),
                Dividers = [.. Enumerable.Range(0, link.Lanes.Count - 1).Select(i => Flat(Polyline.Offset(axis, link.LaneLeftEdge(i))))],
                Axis = Flat(axis),
                Centers = [.. Enumerable.Range(0, link.Lanes.Count).Select(i => Round(link.LaneCenter(i)))],
                Widths = [.. link.Lanes.Select(l => Round(l.Width))],
            });
        }

        foreach (var c in net.Connectors)
        {
            if (net.GeometryOf(c) is not { } g) continue;
            var axis = g.Axis.Points;
            var half = g.TotalWidth / 2;
            var outline = Ribbon(axis, -half, half);
            Grow(outline);
            scene.Connectors.Add(new WebRoad
            {
                Id = c.Id,
                Name = c.Name,
                Outline = Flat(outline),
                Dividers = [.. Enumerable.Range(0, g.LaneOffsets.Length - 1).Select(i => Flat(Polyline.Offset(axis, g.LaneOffsets[i] + g.LaneWidths[i] / 2)))],
                Axis = Flat(axis),
                Centers = [.. g.LaneOffsets.Select(Round)],
                Widths = [.. g.LaneWidths.Select(Round)],
            });

            if (c.Signal is { } s && net.FindController(s.ControllerId) is { } sc && sc.Groups.FindIndex(x => x.Id == s.GroupId) is var index and >= 0)
            {
                var start = g.Axis.At(0.6);
                var n = start.Tangent.LeftNormal() * half;
                scene.Signals.Add(new WebSignal
                {
                    ConnectorId = c.Id, ControllerId = sc.Id, Group = index,
                    A = Flat([start.Point + n]), B = Flat([start.Point - n]),
                });
            }
        }

        foreach (var f in net.Ferries)
            scene.Ferries.Add(new WebFerry
            {
                Id = f.Id, Name = f.Name, Vessels = Math.Max(1, f.Vessels), Lanes = Math.Max(1, f.DeckLanes), LaneWidth = Ferry.DeckLaneWidth,
            });

        foreach (var m in net.Measurements)
        {
            if (net.FindLink(m.LinkId) is not { Points.Count: >= 2 } link) continue;
            var item = new WebMeasurement { Id = m.Id, Name = m.Name, Kind = WebResults.KindKey(m.Kind), Bars = [Bar(link, m.S)] };
            if (m.Kind == MeasurementKind.TravelTime && net.FindLink(m.ToLinkId) is { Points.Count: >= 2 } to) item.Bars.Add(Bar(to, m.ToS));
            if (m.Kind == MeasurementKind.Queue && link.Axis().Slice(m.S - m.QueueLength, m.S) is { Count: >= 2 } slice)
                item.Area = Flat(Ribbon(slice, -link.TotalWidth / 2, link.TotalWidth / 2));
            scene.Measurements.Add(item);
        }

        scene.Bounds = minX > maxX ? [-100, -100, 100, 100] : [Round(minX), Round(minY), Round(maxX), Round(maxY)];
        return scene;
    }

    private static List<Vec2> Ribbon(IReadOnlyList<Vec2> axis, double right, double left)
    {
        var l = Polyline.Offset(axis, left);
        var r = Polyline.Offset(axis, right);
        r.Reverse();
        return [.. l, .. r];
    }

    /// <summary>Barra atravessando o link na posição s, um pouco mais larga que ele.</summary>
    private static double[] Bar(Link link, double s)
    {
        var at = link.Axis().At(s);
        var n = at.Tangent.LeftNormal() * (link.TotalWidth / 2 + 0.5);
        return Flat([at.Point + n, at.Point - n]);
    }

    private static double Round(double v) => Math.Round(v, 2);

    private static double[] Flat(IEnumerable<Vec2> pts) => [.. pts.SelectMany(p => new[] { Round(p.X), Round(p.Y) })];
}
