using System.IO.Compression;

namespace Trafego.Core.Web;

/// <summary>Um veículo num quadro do replay: centro (m), direção (rad, 0 = leste, horário na tela) e tamanho (m).</summary>
public readonly record struct ReplayVehicle(string Id, double X, double Y, double Heading, double Length, double Width, bool Truck);

/// <summary>
/// Casco de uma embarcação num quadro: o link e o trecho dele (frações 0–1) que o casco ocupa, e quantos veículos
/// estão a bordo. Link -1 = sem casco.
/// </summary>
public readonly record struct ReplayHull(int LinkId, double From, double To, int Aboard = 0);

/// <summary>Cor de uma cabeça semafórica num quadro.</summary>
public enum ReplaySignal : byte { Red = 0, Amber = 1, Green = 2 }

/// <summary>
/// Monta o arquivo de replay de uma simulação: a posição de cada veículo, a cor dos semáforos e o lugar das
/// balsas a cada quadro. O arquivo guarda cada veículo como uma trajetória (primeira posição e as diferenças
/// de um quadro para o seguinte), que compacta muito bem: veículo parado vira uma fila de zeros.
///
/// Formato (little-endian, tudo dentro de um gzip):
/// "TRFR", versão u16, reserva u16; início f64 (s), passo f32 (s); quadros u32, veículos u32, semáforos u16, cascos u16;
/// por veículo: quadro inicial u32, quadros u32, comprimento u16 (cm), largura u16 (cm), marcas u8 (1 = caminhão), 3 de reserva;
/// por veículo: x i32 × quadros (o primeiro em cm, os demais a diferença), y idem, direção u16 × quadros (0–65535 = 0–2π);
/// por semáforo: cor u8 × quadros; por casco: link i32 × quadros, de u16 × quadros, até u16 × quadros (0–65535 = 0–1)
/// e, da versão 2 em diante, veículos a bordo u16 × quadros.
/// </summary>
public sealed class ReplayBuilder(double begin, double frameSeconds, int signals, int hulls)
{
    public const uint Magic = 0x52465254; // "TRFR"
    public const ushort Version = 2;

    private sealed class Track
    {
        public int Start;
        public double Length, Width;
        public bool Truck;
        public readonly List<int> X = [], Y = [];
        public readonly List<ushort> Heading = [];
    }

    private readonly Dictionary<string, Track> _open = [];
    private readonly List<Track> _tracks = [];
    private readonly List<byte>[] _signals = [.. Enumerable.Range(0, signals).Select(_ => new List<byte>())];
    private readonly List<ReplayHull>[] _hulls = [.. Enumerable.Range(0, hulls).Select(_ => new List<ReplayHull>())];

    public int Frames { get; private set; }
    public int Vehicles => _tracks.Count;

    public void AddFrame(IEnumerable<ReplayVehicle> vehicles, IReadOnlyList<ReplaySignal> signalStates, IReadOnlyList<ReplayHull> hullStates)
    {
        var seen = new HashSet<string>();
        foreach (var v in vehicles)
        {
            if (!seen.Add(v.Id)) continue;
            if (!_open.TryGetValue(v.Id, out var t))
            {
                t = new Track { Start = Frames, Length = v.Length, Width = v.Width, Truck = v.Truck };
                _open[v.Id] = t;
                _tracks.Add(t);
            }
            t.X.Add((int)Math.Round(v.X * 100));
            t.Y.Add((int)Math.Round(v.Y * 100));
            t.Heading.Add(PackAngle(v.Heading));
        }
        // Quem não apareceu neste quadro saiu da rede (se voltar a aparecer, é outra trajetória).
        foreach (var id in _open.Keys.Where(id => !seen.Contains(id)).ToList()) _open.Remove(id);

        for (var i = 0; i < _signals.Length; i++) _signals[i].Add((byte)(i < signalStates.Count ? signalStates[i] : ReplaySignal.Red));
        for (var i = 0; i < _hulls.Length; i++) _hulls[i].Add(i < hullStates.Count ? hullStates[i] : new ReplayHull(-1, 0, 0));
        Frames++;
    }

    public static ushort PackAngle(double radians)
    {
        var turn = radians / (2 * Math.PI);
        turn -= Math.Floor(turn);
        return (ushort)((int)Math.Round(turn * 65536) & 0xFFFF);
    }

    public static ushort PackFraction(double f) => (ushort)Math.Round(Math.Clamp(f, 0, 1) * 65535);

    public void Write(Stream output)
    {
        using var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true);
        using var w = new BinaryWriter(gzip);
        w.Write(Magic);
        w.Write(Version);
        w.Write((ushort)0);
        w.Write(begin);
        w.Write((float)frameSeconds);
        w.Write((uint)Frames);
        w.Write((uint)_tracks.Count);
        w.Write((ushort)_signals.Length);
        w.Write((ushort)_hulls.Length);
        foreach (var t in _tracks)
        {
            w.Write((uint)t.Start);
            w.Write((uint)t.X.Count);
            w.Write((ushort)Math.Clamp(Math.Round(t.Length * 100), 0, 65535));
            w.Write((ushort)Math.Clamp(Math.Round(t.Width * 100), 0, 65535));
            w.Write((byte)(t.Truck ? 1 : 0));
            w.Write((byte)0);
            w.Write((ushort)0);
        }
        foreach (var t in _tracks)
        {
            WriteDeltas(w, t.X);
            WriteDeltas(w, t.Y);
            foreach (var h in t.Heading) w.Write(h);
        }
        foreach (var s in _signals)
            foreach (var b in s) w.Write(b);
        foreach (var hull in _hulls)
        {
            foreach (var h in hull) w.Write(h.LinkId);
            foreach (var h in hull) w.Write(PackFraction(h.From));
            foreach (var h in hull) w.Write(PackFraction(h.To));
            foreach (var h in hull) w.Write((ushort)Math.Clamp(h.Aboard, 0, 65535));
        }
    }

    private static void WriteDeltas(BinaryWriter w, List<int> values)
    {
        var previous = 0;
        foreach (var v in values)
        {
            w.Write(v - previous);
            previous = v;
        }
    }
}

/// <summary>Replay lido de volta (o visualizador web faz o mesmo em JavaScript; aqui serve para conferir o arquivo).</summary>
public sealed class Replay
{
    public sealed record Track(int Start, double Length, double Width, bool Truck, double[] X, double[] Y, double[] Heading);

    public double Begin { get; private init; }
    public double FrameSeconds { get; private init; }
    public int Frames { get; private init; }
    public List<Track> Tracks { get; } = [];
    public List<ReplaySignal[]> Signals { get; } = [];
    public List<ReplayHull[]> Hulls { get; } = [];

    /// <summary>Veículos presentes num quadro.</summary>
    public IEnumerable<(Track Track, double X, double Y, double Heading)> At(int frame) =>
        Tracks.Where(t => frame >= t.Start && frame < t.Start + t.X.Length)
            .Select(t => (t, t.X[frame - t.Start], t.Y[frame - t.Start], t.Heading[frame - t.Start]));

    public static Replay Read(Stream input)
    {
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var r = new BinaryReader(gzip);
        if (r.ReadUInt32() != ReplayBuilder.Magic) throw new InvalidDataException("Não é um arquivo de replay.");
        var version = r.ReadUInt16();
        if (version is < 1 or > ReplayBuilder.Version) throw new InvalidDataException($"Versão de replay desconhecida ({version}).");
        r.ReadUInt16();
        var begin = r.ReadDouble();
        var dt = r.ReadSingle();
        var frames = (int)r.ReadUInt32();
        var vehicles = (int)r.ReadUInt32();
        var signals = r.ReadUInt16();
        var hulls = r.ReadUInt16();
        var replay = new Replay { Begin = begin, FrameSeconds = dt, Frames = frames };

        var heads = new (int Start, int Count, double Length, double Width, bool Truck)[vehicles];
        for (var i = 0; i < vehicles; i++)
        {
            heads[i] = ((int)r.ReadUInt32(), (int)r.ReadUInt32(), r.ReadUInt16() / 100.0, r.ReadUInt16() / 100.0, (r.ReadByte() & 1) != 0);
            r.ReadBytes(3);
        }
        foreach (var h in heads)
        {
            var x = ReadDeltas(r, h.Count);
            var y = ReadDeltas(r, h.Count);
            var heading = new double[h.Count];
            for (var k = 0; k < h.Count; k++) heading[k] = r.ReadUInt16() / 65536.0 * 2 * Math.PI;
            replay.Tracks.Add(new Track(h.Start, h.Length, h.Width, h.Truck, x, y, heading));
        }
        for (var i = 0; i < signals; i++)
            replay.Signals.Add([.. r.ReadBytes(frames).Select(b => (ReplaySignal)b)]);
        for (var i = 0; i < hulls; i++)
        {
            var link = new int[frames];
            var from = new double[frames];
            var to = new double[frames];
            for (var k = 0; k < frames; k++) link[k] = r.ReadInt32();
            for (var k = 0; k < frames; k++) from[k] = r.ReadUInt16() / 65535.0;
            for (var k = 0; k < frames; k++) to[k] = r.ReadUInt16() / 65535.0;
            var aboard = new int[frames];
            if (version >= 2)
                for (var k = 0; k < frames; k++) aboard[k] = r.ReadUInt16();
            replay.Hulls.Add([.. Enumerable.Range(0, frames).Select(k => new ReplayHull(link[k], from[k], to[k], aboard[k]))]);
        }
        return replay;
    }

    private static double[] ReadDeltas(BinaryReader r, int count)
    {
        var values = new double[count];
        var current = 0;
        for (var k = 0; k < count; k++)
        {
            current += r.ReadInt32();
            values[k] = current / 100.0;
        }
        return values;
    }
}
