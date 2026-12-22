using Trafego.Core.Geometry;
using Trafego.Core.Model;
using Trafego.Core.Web;

namespace Trafego.Sumo;

/// <summary>
/// Grava o replay de um cenário para o visualizador web: roda a simulação inteira pelo libsumo, sem tempo real,
/// e guarda um quadro a cada <see cref="FrameSeconds"/> (a página interpola entre eles). Como toda sessão do
/// libsumo, roda numa thread só e com nenhuma outra simulação aberta no processo.
/// </summary>
public static class ReplayRecorder
{
    public const double FrameSeconds = 0.5;
    public const string OutputPrefix = "web_";

    /// <summary>Grava o replay em <paramref name="output"/> e devolve o instante com mais veículos na rede (para a capa).</summary>
    public static SimSnapshot Record(SumoScenario scenario, WebScene scene, Stream output,
        IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var net = scenario.Network;
        var slots = new Dictionary<(int Ferry, int Vessel), int>();
        foreach (var f in scene.Ferries)
            for (var v = 0; v < f.Vessels; v++) slots[(f.Id, v)] = slots.Count;
        var builder = new ReplayBuilder(scenario.BeginTime, FrameSeconds, scene.Signals.Count, slots.Count);
        var steps = Math.Max(1, (int)Math.Round(FrameSeconds / scenario.StepLength));
        var span = Math.Max(1e-9, scenario.EndTime - scenario.BeginTime);

        using var session = new LibsumoSession(scenario, OutputPrefix);
        var snapshot = session.Step(0);
        var busiest = snapshot;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            builder.AddFrame(Vehicles(net, snapshot), Signals(scene, snapshot), Hulls(slots, snapshot));
            if (snapshot.Vehicles.Count > busiest.Vehicles.Count) busiest = snapshot;
            if (snapshot.Finished) break;
            snapshot = session.Step(steps);
            if (builder.Frames % 40 == 0) progress?.Report((snapshot.Time - scenario.BeginTime) / span);
        }
        builder.Write(output);
        progress?.Report(1);
        return busiest;
    }

    /// <summary>
    /// Os veículos do quadro. Quem está a bordo de um convés de várias faixas já vai na faixa dele no casco (na
    /// simulação o convés é uma fila só), como o programa desenha.
    /// </summary>
    private static IEnumerable<ReplayVehicle> Vehicles(Network net, SimSnapshot s)
    {
        var riders = new Dictionary<string, (Vec2 Center, double Heading)>();
        foreach (var view in s.Ferries ?? [])
        {
            if (view.Riders.Count == 0 || net.FindLink(view.LinkId) is not { Points.Count: >= 2 } link) continue;
            var axis = link.Axis();
            foreach (var r in view.Riders)
            {
                var at = axis.At(r.At * axis.Length);
                riders[r.Id] = (at.Point + at.Tangent.LeftNormal() * r.Lateral, Math.Atan2(at.Tangent.Y, at.Tangent.X));
            }
        }
        foreach (var v in s.Vehicles)
            yield return riders.TryGetValue(v.Id, out var seat)
                ? new ReplayVehicle(v.Id, seat.Center.X, seat.Center.Y, seat.Heading, v.Length, v.Width, v.Truck)
                : new ReplayVehicle(v.Id, v.X, v.Y, v.Heading, v.Length, v.Width, v.Truck);
    }

    private static ReplaySignal[] Signals(WebScene scene, SimSnapshot s)
    {
        var states = new ReplaySignal[scene.Signals.Count];
        for (var i = 0; i < states.Length; i++)
        {
            var head = scene.Signals[i];
            if (s.Signals is { } all && all.TryGetValue(SumoExport.TrafficLightId(head.ControllerId), out var state) && head.Group < state.Length)
                states[i] = char.ToLowerInvariant(state[head.Group]) switch
                {
                    'g' => ReplaySignal.Green,
                    'y' => ReplaySignal.Amber,
                    _ => ReplaySignal.Red,
                };
        }
        return states;
    }

    private static ReplayHull[] Hulls(Dictionary<(int, int), int> slots, SimSnapshot s)
    {
        var hulls = new ReplayHull[slots.Count];
        Array.Fill(hulls, new ReplayHull(-1, 0, 0));
        foreach (var view in s.Ferries ?? [])
            if (slots.TryGetValue((view.FerryId, view.Vessel), out var slot))
                hulls[slot] = new ReplayHull(view.LinkId, view.From, view.To, view.Aboard);
        return hulls;
    }
}
