using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Trafego.Core.Model;
using Trafego.Core.Serialization;
using Trafego.Sumo;

namespace Trafego.App.Editor;

/// <summary>
/// Publicar para web: simula todos os cenários do projeto e grava o replay deles na pasta do site (a página inicial
/// com os cards e o visualizador vão junto). A pasta é um site estático: vai para a Vercel ou qualquer hospedagem.
/// </summary>
public sealed class WebPublishWindow : Window
{
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#9aa4b2"));
    private const int CoverWidth = 960, CoverHeight = 540;

    private readonly NetworkCanvas _canvas;
    private readonly Project _project;
    private readonly string _workDirectory;

    private readonly TextBox _title = new() { Width = 380 };
    private readonly TextBox _description = new() { Width = 380, Height = 70, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _site = new() { Width = 290 };
    private readonly Button _browse = new() { Content = "Escolher…" };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 8, IsVisible = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _go = new() { Content = "Publicar" };
    private readonly Button _cancel = new() { Content = "Cancelar", IsVisible = false };
    private readonly StackPanel _done = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private CancellationTokenSource? _running;
    private string? _publishedSlug;

    /// <summary>O projeto ganhou (ou mudou) o título, a descrição ou o endereço de publicação: convém salvar.</summary>
    public bool ProjectChanged { get; private set; }

    public WebPublishWindow(NetworkCanvas canvas, Project project, string workDirectory, string suggestedTitle)
    {
        _canvas = canvas;
        _project = project;
        _workDirectory = workDirectory;
        Title = "Publicar para web — " + Brand.Name;
        Help.HelpPages.AttachF1(this, Help.HelpPages.Topic.Web);
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _title.Text = project.Publication?.Title is { Length: > 0 } t ? t : suggestedTitle;
        _description.Text = project.Publication?.Description ?? "";
        _site.Text = WebSettings.SiteDirectory;

        _browse.Click += async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pasta do site de replays" });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) _site.Text = path;
        };
        _go.Click += async (_, _) => await PublishAsync();
        _cancel.Click += (_, _) => _running?.Cancel();
        var view = new Button { Content = "Ver no navegador" };
        view.Click += (_, _) => Open(LocalSite.Serve(_site.Text!) + (_publishedSlug is { } s ? $"ver/?p={Uri.EscapeDataString(s)}" : ""));
        var home = new Button { Content = "Ver a página inicial" };
        home.Click += (_, _) => Open(LocalSite.Serve(_site.Text!));
        var folder = new Button { Content = "Abrir a pasta do site" };
        folder.Click += (_, _) => Open(_site.Text!);
        _done.Children.Add(view);
        _done.Children.Add(home);
        _done.Children.Add(folder);

        var scenarios = project.Scenarios.Count;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "Simula de novo " + (scenarios > 1 ? $"os {scenarios} cenários" : "o cenário") + " do projeto (mesma semente, mesmo resultado) e grava o " +
                   "replay na pasta do site: quem recebe o link assiste no navegador, com zoom e controle do tempo, sem instalar nada. " +
                   "A pasta guarda todos os projetos publicados; a página inicial mostra um card para cada um.",
            TextWrapping = TextWrapping.Wrap, Foreground = Muted,
        });
        panel.Children.Add(Row("Título", _title));
        panel.Children.Add(Row("Descrição", _description));
        panel.Children.Add(Row("Pasta do site", _site, _browse));
        panel.Children.Add(new TextBlock
        {
            Text = "Publicar de novo o mesmo projeto atualiza o card e o replay dele, com o mesmo link. Depois, envie a pasta do site " +
                   "para a hospedagem (na Vercel: vercel deploy --prod, de dentro da pasta).",
            TextWrapping = TextWrapping.Wrap, Foreground = Muted,
        });
        panel.Children.Add(_bar);
        panel.Children.Add(_status);
        var buttons = new WrapPanel();
        foreach (var c in new Control[] { _go, _cancel, _done }) { c.Margin = new Thickness(0, 0, 8, 0); buttons.Children.Add(c); }
        panel.Children.Add(buttons);
        Content = panel;

        Closing += (_, e) =>
        {
            if (_running is null) return;
            e.Cancel = true; // espera o cancelamento terminar (o libsumo precisa fechar direito)
            _running.Cancel();
        };
    }

    private async Task PublishAsync()
    {
        var title = _title.Text?.Trim() ?? "";
        var site = _site.Text?.Trim() ?? "";
        if (title.Length == 0) { _status.Text = "Dê um título ao projeto: é o que aparece no card."; return; }
        if (site.Length == 0) { _status.Text = "Escolha a pasta do site."; return; }

        // O endereço fica o da primeira publicação, mesmo que o título mude depois.
        var slug = _project.Publication?.Slug is { Length: > 0 } s ? s : WebPublisher.Slugify(title);
        var info = new WebPublication(title, _description.Text?.Trim() ?? "", slug);
        var previous = _project.Publication;
        if (previous is null || (previous.Title, previous.Description, previous.Slug) != (info.Title, info.Description, info.Slug))
        {
            _project.Publication = new Publication { Title = info.Title, Description = info.Description, Slug = info.Slug };
            ProjectChanged = true;
        }
        WebSettings.SiteDirectory = site;

        _running = new CancellationTokenSource();
        var cancel = _running.Token;
        _go.IsVisible = _done.IsVisible = false;
        _cancel.IsVisible = _bar.IsVisible = true;
        _bar.Value = 0;
        foreach (var c in new Control[] { _title, _description, _site, _browse }) c.IsEnabled = false;
        var watch = Stopwatch.StartNew();
        try
        {
            // O libsumo roda numa thread só: a publicação inteira vai para uma, e a tela continua respondendo.
            var copy = ProjectFile.FromJson(ProjectFile.ToJson(_project));
            var progress = new Progress<(double Fraction, string Text)>(p =>
            {
                _bar.Value = p.Fraction;
                _status.Text = p.Text;
            });
            var result = await Task.Run(() => WebPublisher.Publish(copy, info, site, _workDirectory, progress, cancel), cancel);
            WebPublisher.WriteCover(site, result.Slug, _canvas.RenderCover(result.Cover, CoverWidth, CoverHeight));
            _publishedSlug = result.Slug;
            _bar.Value = 1;
            _status.Text = $"Publicado em {watch.Elapsed.TotalSeconds:0} s ({result.Bytes / 1048576.0:0.0} MB): {result.ProjectDirectory}";
            _done.IsVisible = true;
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Publicação cancelada. O que já estava no site não mudou.";
        }
        catch (Exception ex)
        {
            _status.Text = "Não foi possível publicar: " + ex.Message;
        }
        finally
        {
            _running.Dispose();
            _running = null;
            _go.IsVisible = true;
            _go.Content = "Publicar de novo";
            _cancel.IsVisible = false;
            foreach (var c in new Control[] { _title, _description, _site, _browse }) c.IsEnabled = true;
        }
    }

    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { _status.Text = "Não foi possível abrir: " + ex.Message; }
    }

    private static StackPanel Row(string label, params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock { Text = label, Width = 110, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0) });
        foreach (var c in controls) row.Children.Add(c);
        return row;
    }
}

/// <summary>Preferências da publicação na web que são do computador, não do projeto: onde fica a pasta do site.</summary>
public static class WebSettings
{
    private static readonly string File = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "daRosa Trafego", "web.json");

    private sealed class Data
    {
        public string SiteDirectory { get; set; } = "";
    }

    public static string SiteDirectory
    {
        get
        {
            try
            {
                if (System.IO.File.Exists(File) && JsonSerializer.Deserialize<Data>(System.IO.File.ReadAllText(File)) is { SiteDirectory.Length: > 0 } d)
                    return d.SiteDirectory;
            }
            catch (Exception e) when (e is IOException or JsonException) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "daRosa Trafego", "site");
        }
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File)!);
                System.IO.File.WriteAllText(File, JsonSerializer.Serialize(new Data { SiteDirectory = value }));
            }
            catch (IOException) { }
        }
    }
}

/// <summary>
/// Servidor local para conferir o site antes de enviar à hospedagem (as páginas buscam os arquivos por HTTP; abrir o
/// index.html direto do disco não funciona). Só atende este computador e fica no ar enquanto o programa estiver aberto.
/// </summary>
public static class LocalSite
{
    private static HttpListener? _listener;
    private static string _root = "";
    private static string _url = "";

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp", [".woff2"] = "font/woff2",
    };

    /// <summary>Põe a pasta no ar (se ainda não está) e devolve o endereço dela, com a barra no fim.</summary>
    public static string Serve(string root)
    {
        root = Path.GetFullPath(root);
        if (_listener is not null && string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) return _url;
        _listener?.Close();
        _listener = null;
        for (var port = 5180; port < 5200; port++)
        {
            var listener = new HttpListener();
            var url = $"http://localhost:{port}/";
            listener.Prefixes.Add(url);
            try { listener.Start(); }
            catch (HttpListenerException) { continue; } // porta ocupada: tenta a próxima
            (_listener, _root, _url) = (listener, root, url);
            _ = Task.Run(() => Loop(listener, root));
            return url;
        }
        throw new InvalidOperationException("Nenhuma porta livre entre 5180 e 5199 para mostrar o site.");
    }

    private static async Task Loop(HttpListener listener, string root)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
            try
            {
                var relative = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath).TrimStart('/');
                if (relative.Length == 0 || relative.EndsWith('/')) relative += "index.html";
                var path = Path.GetFullPath(Path.Combine(root, relative));
                var response = context.Response;
                // Só arquivos de dentro da pasta do site.
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                    response.StatusCode = 404;
                else
                {
                    var bytes = await File.ReadAllBytesAsync(path);
                    response.ContentType = Types.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");
                    response.Headers["Cache-Control"] = "no-store";
                    response.ContentLength64 = bytes.Length;
                    await response.OutputStream.WriteAsync(bytes);
                }
                response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }
}
