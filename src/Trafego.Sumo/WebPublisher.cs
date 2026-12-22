using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Trafego.Core.Model;
using Trafego.Core.Web;

namespace Trafego.Sumo;

/// <summary>Como o projeto aparece no site: o título e a descrição do card, e o nome dele no endereço.</summary>
public sealed record WebPublication(string Title, string Description, string Slug);

/// <summary>Um projeto na página inicial do site (projetos.json).</summary>
public sealed class WebCard
{
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Data e hora da publicação (ISO 8601).</summary>
    public string Updated { get; set; } = "";
    public List<string> Scenarios { get; set; } = [];
    /// <summary>Minutos simulados.</summary>
    public double Minutes { get; set; }
    /// <summary>Arquivo da capa na pasta do projeto ("" = sem capa).</summary>
    public string Cover { get; set; } = "";
}

public sealed class WebBackground
{
    public string File { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double MetersPerPixel { get; set; }
}

public sealed class WebScenarioFiles
{
    public string Name { get; set; } = "";
    public string Scene { get; set; } = "";
    public string Replay { get; set; } = "";
    /// <summary>Resultados da simulação do replay ("" nas publicações antigas, que não os tinham).</summary>
    public string Results { get; set; } = "";
}

/// <summary>O que o visualizador carrega de um projeto publicado (p/&lt;slug&gt;/projeto.json).</summary>
public sealed class WebManifest
{
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Updated { get; set; } = "";
    public WebBackground? Background { get; set; }
    public List<WebScenarioFiles> Scenarios { get; set; } = [];
}

public sealed record WebPublishResult(string Slug, string ProjectDirectory, SimSnapshot Cover, long Bytes);

/// <summary>
/// Publica um projeto no site estático de replays: uma pasta que pode ir para qualquer hospedagem (Vercel, GitHub
/// Pages, IIS). Estrutura:
/// <code>
/// index.html, projetos.json      página inicial, com um card por projeto
/// ver/                           o visualizador (o mesmo para todos os projetos: ver/?p=slug)
/// p/&lt;slug&gt;/projeto.json          título, foto e cenários do projeto
/// p/&lt;slug&gt;/cena-N.json, replay-N.bin, resultados-N.json, fundo.*, capa.png
/// </code>
/// Publicar de novo o mesmo projeto substitui a pasta dele; os outros projetos do site ficam como estão.
/// </summary>
public static class WebPublisher
{
    public const string CardsFile = "projetos.json";
    public const string ManifestFile = "projeto.json";
    public const string CoverFile = "capa.png";
    private const string ResourcePrefix = "web/";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>Nome para o endereço: minúsculas, sem acento, com hífens ("Balsa de Ilhabela" → "balsa-de-ilhabela").</summary>
    public static string Slugify(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (c is >= 'A' and <= 'Z') sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "projeto" : slug.Length > 60 ? slug[..60].Trim('-') : slug;
    }

    /// <summary>
    /// Simula todos os cenários do projeto e grava a pasta dele no site. Roda numa thread só (o libsumo exige), com
    /// nenhuma outra simulação aberta no processo.
    /// </summary>
    /// <param name="workDirectory">Pasta de trabalho para os arquivos do SUMO (uma subpasta por cenário).</param>
    public static WebPublishResult Publish(Project project, WebPublication info, string siteDirectory, string workDirectory,
        IProgress<(double Fraction, string Text)>? progress = null, CancellationToken cancel = default)
    {
        if (!LibsumoSession.Available) throw SumoInstall.NotFound();
        var slug = Slugify(info.Slug.Length > 0 ? info.Slug : info.Title);
        Directory.CreateDirectory(siteDirectory);
        WriteSiteFiles(siteDirectory);

        // Grava numa pasta provisória e troca no fim: uma publicação cancelada ou com erro não estraga a anterior.
        var target = Path.Combine(siteDirectory, "p", slug);
        var staging = target + ".novo";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            var now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            var manifest = new WebManifest { Title = info.Title, Description = info.Description, Updated = now };
            if (project.Background is { ImagePath.Length: > 0 } bg && File.Exists(bg.ImagePath))
            {
                var file = "fundo" + Path.GetExtension(bg.ImagePath).ToLowerInvariant();
                File.Copy(bg.ImagePath, Path.Combine(staging, file));
                manifest.Background = new WebBackground { File = file, X = bg.Origin.X, Y = bg.Origin.Y, MetersPerPixel = bg.MetersPerPixel };
            }

            SimSnapshot? cover = null;
            var count = project.Scenarios.Count;
            for (var i = 0; i < count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var s = project.Scenarios[i];
                var label = count > 1 ? $"Cenário {i + 1} de {count} ({s.Name})" : "Simulação";
                var index = i;
                progress?.Report(((double)i / count, $"{label}: preparando no SUMO…"));
                var scenario = SumoScenario.Prepare(s.Network, Path.Combine(workDirectory, $"web-{i}"), project.Simulation);
                var scene = WebScene.From(s.Network, s.Name);
                var files = new WebScenarioFiles { Name = s.Name, Scene = $"cena-{i}.json", Replay = $"replay-{i}.bin" };
                File.WriteAllText(Path.Combine(staging, files.Scene), scene.ToJson());
                using (var output = File.Create(Path.Combine(staging, files.Replay)))
                {
                    var snapshot = ReplayRecorder.Record(scenario, scene, output,
                        new Progress(f => progress?.Report(((index + f) / count, $"{label}: simulando e gravando… {f * 100:0}%"))), cancel);
                    if (i == project.ActiveScenario || cover is null) cover = snapshot;
                }
                // A sessão do replay já fechou: as saídas do SUMO dessa mesma rodada viram os resultados da página.
                files.Results = $"resultados-{i}.json";
                File.WriteAllText(Path.Combine(staging, files.Results),
                    WebResults.From(ResultReader.Read(scenario, ReplayRecorder.OutputPrefix, scenario.Seed)).ToJson());
                manifest.Scenarios.Add(files);
            }
            File.WriteAllText(Path.Combine(staging, ManifestFile), JsonSerializer.Serialize(manifest, Json));

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);

            var cards = ReadCards(siteDirectory);
            cards.RemoveAll(c => c.Slug == slug);
            cards.Insert(0, new WebCard
            {
                Slug = slug, Title = info.Title, Description = info.Description, Updated = now,
                Scenarios = [.. project.Scenarios.Select(x => x.Name)], Minutes = project.Simulation.DurationMinutes,
            });
            WriteCards(siteDirectory, cards);

            progress?.Report((1, "Publicado."));
            var bytes = new DirectoryInfo(target).EnumerateFiles().Sum(f => f.Length);
            return new WebPublishResult(slug, target, cover ?? SimSnapshot.Empty, bytes);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    /// <summary>Grava a capa do card (um PNG desenhado pelo programa) de um projeto já publicado.</summary>
    public static void WriteCover(string siteDirectory, string slug, byte[] png)
    {
        File.WriteAllBytes(Path.Combine(siteDirectory, "p", slug, CoverFile), png);
        var cards = ReadCards(siteDirectory);
        if (cards.Find(c => c.Slug == slug) is not { } card) return;
        card.Cover = CoverFile;
        WriteCards(siteDirectory, cards);
    }

    /// <summary>Tira um projeto do site (a pasta dele e o card).</summary>
    public static bool Remove(string siteDirectory, string slug)
    {
        var cards = ReadCards(siteDirectory);
        if (cards.RemoveAll(c => c.Slug == slug) == 0) return false;
        WriteCards(siteDirectory, cards);
        var dir = Path.Combine(siteDirectory, "p", slug);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        return true;
    }

    public static List<WebCard> ReadCards(string siteDirectory)
    {
        var path = Path.Combine(siteDirectory, CardsFile);
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<WebCard>>(File.ReadAllText(path), Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static void WriteCards(string siteDirectory, List<WebCard> cards) =>
        File.WriteAllText(Path.Combine(siteDirectory, CardsFile), JsonSerializer.Serialize(cards, Json));

    /// <summary>A página inicial e o visualizador, que vêm dentro do programa: sempre na versão dele.</summary>
    public static void WriteSiteFiles(string siteDirectory)
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var relative = name.Replace('\\', '/');
            if (!relative.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            var path = Path.Combine(siteDirectory, relative[ResourcePrefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = assembly.GetManifestResourceStream(name)!;
            using var file = File.Create(path);
            source.CopyTo(file);
        }
    }

    /// <summary>Progresso síncrono: o <see cref="System.Progress{T}"/> do .NET entrega fora de ordem sem contexto de interface.</summary>
    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
