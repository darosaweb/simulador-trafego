using Trafego.Core.Model;
using Trafego.Core.Web;
using Trafego.Sumo;
using Xunit.Abstractions;

namespace Trafego.Core.Tests;

/// <summary>Replay para a web: o formato do arquivo, a cena e a publicação do site.</summary>
[Collection(Libsumo.Collection)]
public class WebReplayTests(ITestOutputHelper output)
{
    [Fact]
    public void Replay_volta_igual_ao_que_foi_gravado()
    {
        var b = new ReplayBuilder(begin: 25200, frameSeconds: 0.5, signals: 2, hulls: 1);
        b.AddFrame([new("a", 10.004, -3.5, 0, 4.5, 1.8, false)], [ReplaySignal.Red, ReplaySignal.Green], [new(7, 0, 0.25)]);
        b.AddFrame([new("a", 12.5, -3.5, Math.PI / 2, 4.5, 1.8, false), new("b", -1000.25, 2000.5, -Math.PI / 2, 12, 2.5, true)],
            [ReplaySignal.Amber, ReplaySignal.Green], [new(7, 0.1, 0.35, Aboard: 12)]);
        b.AddFrame([new("b", -1001, 2000.5, Math.PI, 12, 2.5, true)], [ReplaySignal.Red, ReplaySignal.Red], [new(-1, 0, 0)]);
        using var stream = new MemoryStream();
        b.Write(stream);
        stream.Position = 0;
        var r = Replay.Read(stream);

        Assert.Equal(25200, r.Begin);
        Assert.Equal(0.5, r.FrameSeconds);
        Assert.Equal(3, r.Frames);
        Assert.Equal(2, r.Tracks.Count);
        var a = r.Tracks[0];
        Assert.Equal((0, 4.5, 1.8, false), (a.Start, a.Length, a.Width, a.Truck));
        Assert.Equal([10.0, 12.5], a.X);                       // centímetros
        Assert.Equal(Math.PI / 2, a.Heading[1], 3);
        var t = r.Tracks[1];
        Assert.Equal((1, 12.0, 2.5, true), (t.Start, t.Length, t.Width, t.Truck));
        Assert.Equal([-1000.25, -1001], t.X);
        Assert.Equal([2000.5, 2000.5], t.Y);
        Assert.Equal(3 * Math.PI / 2, t.Heading[0], 3);        // -90° volta como 270°
        Assert.Equal([ReplaySignal.Red, ReplaySignal.Amber, ReplaySignal.Red], r.Signals[0]);
        Assert.Equal(7, r.Hulls[0][1].LinkId);
        Assert.Equal(0.35, r.Hulls[0][1].To, 4);
        Assert.Equal([0, 12, 0], r.Hulls[0].Select(h => h.Aboard));
        Assert.Equal(-1, r.Hulls[0][2].LinkId);
        Assert.Single(r.At(0));
        Assert.Equal(2, r.At(1).Count());
    }

    [Fact]
    public void Cena_traz_a_rede_pronta_para_desenhar()
    {
        var (net, ferry, yard) = FerryTests.YardRiver();
        var road = net.Links[0];
        net.AddMeasurement(MeasurementKind.Count, road, 50).Name = "Chegada";
        net.AddMeasurement(MeasurementKind.Queue, road, 300).Name = "Fila antes do pátio";
        var scene = WebScene.FromJson(WebScene.From(net, "Com pátio").ToJson());
        Assert.Equal(["count", "queue"], scene.Measurements.Select(m => m.Kind));
        Assert.Equal("Chegada", scene.Measurements[0].Name);
        Assert.Equal([-350, -2.25, -350, 2.25], scene.Measurements[0].Bars.Single());   // atravessa a via, meio metro além de cada borda
        Assert.Null(scene.Measurements[0].Area);
        Assert.NotNull(scene.Measurements[1].Area);
        Assert.Equal("Com pátio", scene.Name);
        Assert.Equal(net.Links.Count, scene.Links.Count);
        Assert.Equal(net.Connectors.Count, scene.Connectors.Count);
        var crossing = scene.Links.Single(l => l.Id == ferry.LinkId);
        Assert.True(crossing.Water);
        var pátio = scene.Links.Single(l => l.Id == yard.Id);
        Assert.False(pátio.Water);
        Assert.Equal(3, pátio.Dividers.Count);                 // 4 faixas
        Assert.Equal(4, pátio.Centers.Length);
        Assert.Equal(8, pátio.Outline.Length);                 // reto: 2 pontos de cada lado
        Assert.Equal(4, scene.Ferries.Single().Lanes);
        Assert.True(scene.Bounds[0] <= -400 && scene.Bounds[2] >= 740);
    }

    [Fact]
    public void Nome_para_o_endereco()
    {
        Assert.Equal("balsa-de-ilhabela", WebPublisher.Slugify("Balsa de Ilhabela"));
        Assert.Equal("ribeirao-preto-fiusa-x-olho-d-agua", WebPublisher.Slugify("  Ribeirão Preto: Fiúsa x Olho d'Água! "));
        Assert.Equal("projeto", WebPublisher.Slugify("???"));
    }

    [Fact]
    public void Publicar_grava_o_site_e_o_replay_confere_com_a_simulacao()
    {
        if (!LibsumoSession.Available) return;
        var (net, ferry, _) = FerryTests.YardRiver();
        net.AddMeasurement(MeasurementKind.Count, net.Links[0], 50).Name = "Chegada";
        var project = new Project { Simulation = new SimulationSettings { StartTimeOfDay = 7 * 3600, DurationMinutes = 12 } };
        project.Scenarios[0].Name = "Com pátio";
        project.Scenarios[0].Network = net;
        var root = Directory.CreateTempSubdirectory("trafego-web").FullName;
        try
        {
            var site = Path.Combine(root, "site");
            var result = WebPublisher.Publish(project, new WebPublication("Balsa do Rio", "Travessia com pátio de 4 faixas.", ""), site, Path.Combine(root, "sumo"));

            // O site: página inicial, visualizador e a pasta do projeto.
            foreach (var file in new[] { "index.html", "base.css", "rosa.png", "favicon.png", "ver/index.html", "ver/visualizador.js", "fontes/Barlow-400.woff2" })
                Assert.True(File.Exists(Path.Combine(site, file)), file);
            var dir = Path.Combine(site, "p", "balsa-do-rio");
            Assert.Equal(dir, result.ProjectDirectory);
            var card = Assert.Single(WebPublisher.ReadCards(site));
            Assert.Equal(("balsa-do-rio", "Balsa do Rio", 12.0), (card.Slug, card.Title, card.Minutes));
            Assert.Equal(["Com pátio"], card.Scenarios);
            Assert.Contains("\"replay\": \"replay-0.bin\"", File.ReadAllText(Path.Combine(dir, WebPublisher.ManifestFile)));

            Replay replay;
            using (var stream = File.OpenRead(Path.Combine(dir, "replay-0.bin"))) replay = Replay.Read(stream);
            output.WriteLine($"{replay.Frames} quadros, {replay.Tracks.Count} veículos, {replay.Tracks.Sum(t => t.X.Length)} posições, {result.Bytes / 1024.0:0} KB na pasta");
            Assert.Equal(7 * 3600, replay.Begin);
            Assert.Equal(12 * 60 * 2 + 1, replay.Frames);       // um quadro a cada 0,5 s, com o do início e o do fim
            Assert.True(replay.Tracks.Count > 30);
            Assert.Empty(replay.Signals);
            Assert.Single(replay.Hulls);

            // A balsa sai do começo da travessia e chega ao fim dela.
            var hull = replay.Hulls[0];
            Assert.All(hull, h => Assert.Equal(ferry.LinkId, h.LinkId));
            Assert.True(hull[0].From < 0.01);
            Assert.Contains(hull, h => h.To > 0.99);
            Assert.True(hull.Max(h => h.Aboard) >= 10, $"no máximo {hull.Max(h => h.Aboard)} a bordo");

            // Os resultados da mesma rodada: a rede, a contagem e a balsa, já com rótulo e sentido do "melhor".
            Assert.Contains("\"results\": \"resultados-0.json\"", File.ReadAllText(Path.Combine(dir, WebPublisher.ManifestFile)));
            var results = WebResults.FromJson(File.ReadAllText(Path.Combine(dir, "resultados-0.json")));
            var completed = results.Network.Single(i => i.Key == "Completed");
            Assert.Equal(("Veículos atendidos (veíc)", false), (completed.Label, completed.LowerIsBetter));
            Assert.True(completed.Value > 10);
            Assert.True(results.Network.Single(i => i.Key == "MeanDelay").LowerIsBetter);
            Assert.Equal(["count", "ferry"], results.Measurements.Select(m => m.Kind));
            var count = results.Measurements[0];
            Assert.Equal(("Chegada", "Contagem"), (count.Name, count.KindName));
            Assert.InRange(count.Total.Single(i => i.Key == "volume").Value ?? 0, 200, 400);
            Assert.Single(count.Intervals);                           // 12 min: um intervalo de 15
            Assert.Equal(count.Total.Count, count.Intervals[0].Values.Count);
            var boat = results.Measurements[1];
            Assert.True(boat.Total.Single(i => i.Key == "trips").Value >= 2);
            Assert.False(boat.Total.Single(i => i.Key == "occupancy").LowerIsBetter);
            Assert.Contains(results.Links, l => l.VolumeVph > 100);

            // A bordo, os veículos ficam lado a lado nas 4 faixas do casco (a travessia é reta, em y = 0).
            var scene = WebScene.FromJson(File.ReadAllText(Path.Combine(dir, "cena-0.json")));
            var water = scene.Links.Single(l => l.Water);
            var lanes = new HashSet<double>();
            for (var f = 0; f < replay.Frames; f += 20)
                foreach (var v in replay.At(f).Where(v => v.X > 100 && v.X < 450))
                    lanes.Add(Math.Round(v.Y));
            output.WriteLine("y a bordo: " + string.Join(", ", lanes.Order()));
            Assert.Equal(4, lanes.Count);
            Assert.All(lanes, y => Assert.InRange(Math.Abs(y), 1, 6));
            Assert.Single(water.Centers);

            // A capa é o instante com mais veículos na rede.
            Assert.True(result.Cover.Vehicles.Count >= 20);

            // Publicar outro projeto mantém o primeiro; publicar de novo o mesmo o substitui; remover tira.
            project.Simulation.DurationMinutes = 2;
            WebPublisher.Publish(project, new WebPublication("Outro projeto", "", ""), site, Path.Combine(root, "sumo"));
            Assert.Equal(["outro-projeto", "balsa-do-rio"], WebPublisher.ReadCards(site).Select(c => c.Slug));
            WebPublisher.Publish(project, new WebPublication("Balsa do Rio (2 min)", "", "balsa-do-rio"), site, Path.Combine(root, "sumo"));
            Assert.Equal(["balsa-do-rio", "outro-projeto"], WebPublisher.ReadCards(site).Select(c => c.Slug));
            Assert.Equal("Balsa do Rio (2 min)", WebPublisher.ReadCards(site)[0].Title);
            Assert.False(Directory.Exists(dir + ".novo"));
            Assert.True(WebPublisher.Remove(site, "outro-projeto"));
            Assert.False(Directory.Exists(Path.Combine(site, "p", "outro-projeto")));
            Assert.Single(WebPublisher.ReadCards(site));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
