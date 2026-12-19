using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
        var url = args.Length > 0 ? ArgToUrl(args[^1]) : null;
        // One browser per user: a link clicked in another app goes to the running one as a new tab.
        // A test copy (VIORA_TEST_DIR) skips this and the default-browser registration, so it never touches the user's Viora.
        using var single = new Mutex(true, Test != null ? "NavegadorLigero-test-" + Environment.ProcessId : "NavegadorLigero-" + Environment.UserName, out bool first);
        if (!first) { Forward(url); return 0; }
        if (Test == null) DefaultBrowser.Register();
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => File.WriteAllText(Path.Combine(Store.Dir, "crash.log"), e.Exception.ToString());
        Browser.StartUrl = url;
        var main = new Browser();
        main.Show();
        if (Test != null) main.WindowState = FormWindowState.Minimized; // a test copy never covers what the user is doing
        var ui = SynchronizationContext.Current; // the app's UI thread, valid whichever window is still open
        if (Test == null) new Thread(() => Listen(ui)) { IsBackground = true }.Start();
        Application.Run(); // ends when the last browser window closes (Browser.FormClosed)
        return 0;
    }

    static readonly string Pipe = "NavegadorLigero-" + Environment.UserName;

    // Data folder of a test copy (env VIORA_TEST_DIR), or null. A test copy also opens DevTools port 9333 for CDP scripts.
    public static readonly string Test = Environment.GetEnvironmentVariable("VIORA_TEST_DIR") is { Length: > 0 } d ? Path.GetFullPath(d) : null;

    // Windows passes a URL or a file path (.html opened from Explorer).
    public static string ArgToUrl(string a) =>
        File.Exists(a) ? new Uri(Path.GetFullPath(a)).AbsoluteUri : Uri.TryCreate(a, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "file" ? a : null;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    static void Forward(string url)
    {
        AllowSetForegroundWindow(-1); // let the running browser come to the front
        try
        {
            using var c = new System.IO.Pipes.NamedPipeClientStream(".", Pipe, System.IO.Pipes.PipeDirection.Out);
            c.Connect(3000);
            using var w = new StreamWriter(c);
            w.Write(url ?? "");
        }
        catch (Exception e) when (e is TimeoutException or IOException) { } // running one is closing: drop the link
    }

    static void Listen(SynchronizationContext ui)
    {
        while (true)
        {
            try
            {
                using var s = new System.IO.Pipes.NamedPipeServerStream(Pipe, System.IO.Pipes.PipeDirection.In);
                s.WaitForConnection();
                var url = new StreamReader(s).ReadToEnd();
                ui.Post(_ => Browser.OpenFromOutside(url), null);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    static int SelfTest()
    {
        Blocker.Add("doubleclick.net");
        bool ok = Blocker.IsBlocked("doubleclick.net")
            && Blocker.IsBlocked("ad.stats.doubleclick.net")
            && !Blocker.IsBlocked("notdoubleclick.net")
            && !Blocker.IsBlocked("example.com")
            && Browser.ToUrl("google.com") == "https://google.com"
            && Browser.ToUrl("http://a.b/c") == "http://a.b/c"
            && Browser.ToUrl("hola mundo") == Search.For("hola mundo")
            && Search.For("hola mundo", "duckduckgo") == "https://duckduckgo.com/?q=hola%20mundo"
            && Search.For("a&b", "google") == "https://www.google.com/search?q=a%26b"
            && Search.For("x", "bing") == "https://www.bing.com/search?q=x"
            && Browser.Display("about:blank") == ""
            && Browser.Display("https://x.com/") == "https://x.com/"
            // left monitor at -1920: a window hanging off its right edge is pulled back inside
            && Browser.FitInside(new Rectangle(-300, 100, 800, 600), new Rectangle(-1920, 0, 1920, 1032)) == new Rectangle(-800, 100, 800, 600)
            && Browser.FitInside(new Rectangle(0, 0, 3000, 2000), new Rectangle(0, 0, 1920, 1032)) == new Rectangle(0, 0, 1920, 1032)
            && Extensions.StoreId("https://chromewebstore.google.com/detail/ublock-origin-lite/ddkjiahejlhfcafbddmgiahcphecmpfh?hl=es") == "ddkjiahejlhfcafbddmgiahcphecmpfh"
            && Extensions.StoreId("https://google.com/detail/ddkjiahejlhfcafbddmgiahcphecmpfh") == null
            && Suggestions.SearchQuery("https://duckduckgo.com/?q=traductor%20de%20google") == "traductor de google"
            && Suggestions.SearchQuery("https://www.google.com/search?q=hola+mundo&hl=es") == "hola mundo"
            && Suggestions.SearchQuery("https://example.com/?q=x") == null;

        var visits = new List<Visit>
        {
            new("traductor de google at DuckDuckGo", "https://duckduckgo.com/?q=traductor%20de%20google", 1),
            new("Tráfico", "https://trafico.example/", 2),
            new("traductor de google - Buscar con Google", "https://www.google.com/search?q=Traductor+de+Google", 3),
            new("traductor de google at DuckDuckGo", "https://duckduckgo.com/?q=traductor%20de%20google", 4),
        };
        // expected order: top site (autocomplete target), past search, "search this", other pages
        var sug = Suggestions.For("tra", visits);
        ok &= sug.Count == 3 && sug[0].Kind == SugKind.Site && sug[0].Url == "https://trafico.example/"
            && sug[1].Kind == SugKind.PastSearch && sug[1].Text == "traductor de google"
            && sug[2].Kind == SugKind.SearchNow && sug[2].Text == "tra"
            && Suggestions.For("", visits).Count == 0
            && Suggestions.For("zzz", visits) is [{ Kind: SugKind.SearchNow }];

        var yt = new List<Visit>
        {
            new("YouTube", "https://www.youtube.com/", 1), new("YouTube", "https://www.youtube.com/", 2),
            new("Luffy", "https://www.youtube.com/watch?v=1", 3), new("YAGPDB", "https://yagpdb.xyz/", 4),
        };
        ok &= Suggestions.Complete("y", yt) == "youtube.com" && Suggestions.Complete("yag", yt) == "yagpdb.xyz"
            && Suggestions.Complete("youtube.com/w", yt) == "youtube.com/watch?v=1" && Suggestions.Complete("y t", yt) == null;

        // CRX3 = "Cr24" + version 3 + header length + header + zip
        var zipBytes = new MemoryStream();
        using (var z = new ZipArchive(zipBytes, ZipArchiveMode.Create, true))
            using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write("{}");
        var crx = "Cr24"u8.ToArray().Concat(BitConverter.GetBytes(3)).Concat(BitConverter.GetBytes(2)).Concat(new byte[2]).Concat(zipBytes.ToArray()).ToArray();
        var dir = Path.Combine(Path.GetTempPath(), "nl-selftest-ext");
        Extensions.ExtractCrx(crx, dir);
        ok &= File.Exists(Path.Combine(dir, "manifest.json"));
        Directory.Delete(dir, true);
        // "g" must not fill gds.google.com when Gmail (mail.google.com) is the site visited most
        var mail = Enumerable.Range(0, 5).Select(i => new Visit("Gmail", "https://mail.google.com/mail/u/0/#inbox", i))
            .Append(new Visit("Recuperación", "https://gds.google.com/web/recoveryoptions", 9)).ToList();
        ok &= Suggestions.Complete("g", mail) == null && Suggestions.For("gm", mail)[0].Url == "https://mail.google.com/"
            && Suggestions.Complete("gd", mail) == "gds.google.com";
        ok &= Browser.Risky(@"C:\x\setup.EXE") && Browser.Risky("a.ps1") && !Browser.Risky("foto.png") && !Browser.Risky("doc.pdf");
        ok &= Browser.SiteHost("https://WWW.YouTube.com/watch?v=1") == "www.youtube.com" && Browser.SiteHost("about:blank") == null
            && Browser.SiteHost("javascript:alert(1)") == null && Browser.SiteHost("file:///C:/a.html") == null;
        // HTTPS first
        ok &= Browser.HttpsUrl("http://example.com/a?b=1") == "https://example.com/a?b=1"
            && Browser.HttpsUrl("http://localhost:3000/") == null && Browser.HttpsUrl("http://192.168.1.1/") == null
            && Browser.HttpsUrl("https://example.com/") == null
            && Browser.HttpsUrl("http://a.com/x:80/y") == "https://a.com/x:80/y"
            && Browser.HttpsUrl("http://a.com:8080/p") == "https://a.com:8080/p";
        // default-browser arguments: web links pass through, files become file:// URIs, anything else is ignored
        ok &= ArgToUrl("https://www.facebook.com/x?y=1") == "https://www.facebook.com/x?y=1"
            && ArgToUrl("notaurl") == null && ArgToUrl("javascript:alert(1)") == null
            && ArgToUrl(Environment.ProcessPath)?.StartsWith("file:///") == true;
        // ad popups: blocklisted target, or a frame of another site; same-site frames and the page itself pass
        Blocker.Add("popads.test");
        ok &= Blocker.AdPopup("https://x.popads.test/a", null, "https://cine.test/")
            && Blocker.AdPopup("https://ads.example/x", "https://player.stream.test/e/1", "https://cine.test/peli")
            && Blocker.AdPopup("https://ads.example/x", "about:blank", "https://cine.test/peli")
            && !Blocker.AdPopup("https://accounts.google.com/o", "https://accounts.google.com/gsi", "https://site.test/")
            && !Blocker.AdPopup("https://other.test/", "https://cine.test/peli", "https://cine.test/peli")
            && !Blocker.AdPopup("https://other.test/", null, "https://cine.test/");
        return ok ? 0 : 1;
    }
}

static class Blocker
{
    static readonly HashSet<string> Domains = new(StringComparer.OrdinalIgnoreCase);

    public static void Add(string d) => Domains.Add(d);

    // Accepts hosts format ("0.0.0.0 domain") or one domain per line. bloqueo.txt is StevenBlack's list, bloqueo-popups.txt
    // HaGeZi's pop-up ads list (GPL-3.0; ad networks of streaming/piracy sites), both replaced on update;
    // bloqueo-extra.txt holds ad domains found in Viora that they lack. Both big lists: ~162k domains, ~16 MB.
    public static void Load(string dir)
    {
        if (Domains.Count > 0) return; // already loaded by another window
        foreach (var path in new[] { "bloqueo.txt", "bloqueo-popups.txt", "bloqueo-extra.txt" }.Select(f => Path.Combine(dir, f)).Where(File.Exists))
        foreach (var raw in File.ReadLines(path))
        {
            var parts = raw.Split('#')[0].Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var d = parts[^1];
            if (d.Contains("localhost") || d == "0.0.0.0" || d == "broadcasthost") continue;
            Domains.Add(d);
        }
    }

    // Sites (top-level host) where the user turned blocking off, from the menu. Kept in excepciones.txt.
    static readonly string AllowedFile = Path.Combine(Store.Dir, "excepciones.txt");
    public static readonly HashSet<string> Allowed = File.Exists(AllowedFile)
        ? new(File.ReadAllLines(AllowedFile).Where(l => l.Length > 0), StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    public static void SaveAllowed()
    {
        Directory.CreateDirectory(Store.Dir);
        Store.WriteAtomic(AllowedFile, string.Join("\n", Allowed));
    }

    // Popup to drop: it goes to a blocklisted host, or a frame opens another site (video players embedded in frames open
    // ad tabs on the first click). A frame opening its own site still works ("Sign in with Google", PayPal buttons).
    // shortcut: ad popups opened by the top page itself pass unless their host is in the list.
    public static bool AdPopup(string target, string frame, string page)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var t)) return false;
        if (IsBlocked(t.Host)) return true;
        if (frame == null || frame == page) return false;
        var f = Uri.TryCreate(frame, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host : null;
        return f == null || BaseDomain(f) != BaseDomain(t.Host);
    }

    // "player.example.com" -> "example.com". shortcut: wrong for two-part suffixes like co.uk; fine for comparing sites.
    static string BaseDomain(string host)
    {
        var p = host.Split('.');
        return p.Length <= 2 ? host.ToLowerInvariant() : (p[^2] + "." + p[^1]).ToLowerInvariant();
    }

    // Sites whose ads Viora removes with page scripts or CSS (no request blocked): YouTube, Twitch, and the `sites` map of
    // the ad CSS script. Keep in step with them: these show the check mark even when nothing was blocked.
    public static readonly string[] ScriptedSites = { "youtube.com", "twitch.tv", "bing.com" };

    // Blocks the domain and all its subdomains.
    public static bool IsBlocked(string host)
    {
        while (true)
        {
            if (Domains.Contains(host)) return true;
            int i = host.IndexOf('.');
            if (i < 0) return false;
            host = host[(i + 1)..];
        }
    }
}

// Colors sampled from diseñonavegador.png
static class Theme
{
    public static readonly Color Frame = Hex(0x1E2020), Tab = Hex(0x343636), TabHover = Hex(0x2A2C2C), Field = Hex(0x3A3C3C),
        Focus = Hex(0xBAC3FF), Page = Hex(0x272929), Text = Hex(0xE3E3E3), Dim = Hex(0x9AA0A0), CloseRed = Hex(0xC42B1C);
    public static readonly Font Ui = new("Segoe UI", 9f), Big = new("Segoe UI", 10.5f);
    public static readonly Font Icon = new(IconFamily(), 10f), IconS = new(IconFamily(), 7f);
    const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

    static Color Hex(int v) => Color.FromArgb(v >> 16, (v >> 8) & 255, v & 255);

    static string IconFamily()
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    }

    public static void Glyph(Graphics g, string glyph, Rectangle r, Color c, Font f = null) =>
        TextRenderer.DrawText(g, glyph, f ?? Icon, r, c, Center);

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Bitmap GlobeIcon(int size)
    {
        var b = new Bitmap(size, size);
        using var g = Graphics.FromImage(b);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var f = new Font(Icon.FontFamily, size * 0.6f, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Dim);
        g.DrawString("\uE774", f, brush, new RectangleF(0, 0, size, size), new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        return b;
    }
}

class DarkColors : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => Theme.Frame;
    public override Color ImageMarginGradientBegin => Theme.Frame;
    public override Color ImageMarginGradientMiddle => Theme.Frame;
    public override Color ImageMarginGradientEnd => Theme.Frame;
    public override Color MenuBorder => Theme.Field;
    public override Color MenuItemBorder => Theme.Tab;
    public override Color MenuItemSelected => Theme.Tab;
    public override Color MenuItemSelectedGradientBegin => Theme.Tab;
    public override Color MenuItemSelectedGradientEnd => Theme.Tab;
    public override Color MenuItemPressedGradientBegin => Theme.Field;
    public override Color MenuItemPressedGradientEnd => Theme.Field;
    public override Color SeparatorDark => Theme.Field;
    public override Color SeparatorLight => Theme.Frame;
}

static class Extensions
{
    static readonly Regex StorePage = new(@"^https://(chromewebstore\.google\.com|chrome\.google\.com/webstore)/detail/(?:[^/?#]+/)?([a-p]{32})");

    // Extension id from a Chrome Web Store detail page, or null.
    public static string StoreId(string url) => url == null ? null : StorePage.Match(url) is { Success: true } m ? m.Groups[2].Value : null;

    // Downloads from Google's update service, unpacks into our data folder, loads it into the profile.
    public static async Task<string> Install(CoreWebView2 core, string id, string browserVersion)
    {
        var dir = Path.Combine(Store.Dir, "extensiones", id);
        using var http = new HttpClient();
        var crx = await http.GetByteArrayAsync(
            $"https://clients2.google.com/service/update2/crx?response=redirect&prodversion={browserVersion}&acceptformat=crx2,crx3&x=id%3D{id}%26uc");
        ExtractCrx(crx, dir);
        var ext = await core.Profile.AddBrowserExtensionAsync(dir);
        return ext.Name;
    }

    // Popup page of an installed extension, found by its display name (WebView2's extension id differs from the store id).
    public static string PopupPath(string displayName)
    {
        var root = Path.Combine(Store.Dir, "extensiones");
        if (!Directory.Exists(root)) return null;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
                var m = doc.RootElement;
                if (!Names(m, dir).Contains(displayName)) continue;
                foreach (var key in new[] { "action", "browser_action", "page_action" })
                    if (m.TryGetProperty(key, out var a) && a.TryGetProperty("default_popup", out var p)) return p.GetString();
                return null;
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        return null;
    }

    // "__MSG_app_name__" names live in _locales/<lang>/messages.json (keys are case-insensitive).
    // The engine shows the name in the user's language, so collect it in every language.
    static HashSet<string> Names(JsonElement manifest, string dir)
    {
        var name = manifest.GetProperty("name").GetString();
        var names = new HashSet<string> { name };
        if (!name.StartsWith("__MSG_") || !name.EndsWith("__")) return names;
        var key = name[6..^2];
        var locales = Path.Combine(dir, "_locales");
        if (!Directory.Exists(locales)) return names;
        foreach (var file in Directory.GetFiles(locales, "messages.json", SearchOption.AllDirectories))
        {
            using var msgs = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var p in msgs.RootElement.EnumerateObject())
                if (p.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && p.Value.TryGetProperty("message", out var msg))
                    names.Add(msg.GetString());
        }
        return names;
    }

    // CRX3: "Cr24", version, header length, header, zip. CRX2: "Cr24", version, key length, signature length, key, signature, zip.
    public static void ExtractCrx(byte[] crx, string dir)
    {
        if (crx.Length < 16 || crx[0] != 'C' || crx[1] != 'r' || crx[2] != '2' || crx[3] != '4') throw new InvalidDataException("La descarga no es una extensión (.crx).");
        long start = BitConverter.ToInt32(crx, 4) == 3 ? 12L + BitConverter.ToUInt32(crx, 8) : 16L + BitConverter.ToUInt32(crx, 8) + BitConverter.ToUInt32(crx, 12);
        if (start >= crx.Length) throw new InvalidDataException("Archivo .crx dañado.");
        var fresh = dir + ".nuevo"; // the installed copy stays until the new one is fully extracted
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        using (var zip = new ZipArchive(new MemoryStream(crx, (int)start, crx.Length - (int)start)))
            zip.ExtractToDirectory(fresh); // rejects entries that escape the folder
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(fresh, dir);
    }
}

record Link(string Name, string Url);
record Visit(string Title, string Url, long T);

// Local only, never sent anywhere. One JSON object per line so a visit is a cheap append.
static class History
{
    static readonly string FilePath = Path.Combine(Store.Dir, "historial.jsonl");
    static List<Visit> cache;

    // Capped so suggestions (which scan every visit per keystroke) stay fast after months of use.
    const int Max = 20000, KeepAfterTrim = 15000;
    public static List<Visit> Visits => cache ??= ReadAll();

    static List<Visit> ReadAll()
    {
        var list = new List<Visit>();
        if (!File.Exists(FilePath)) return list;
        foreach (var line in File.ReadLines(FilePath))
        {
            try { if (JsonSerializer.Deserialize<Visit>(line) is { } v) list.Add(v); }
            catch (JsonException) { } // half-written line from a crash
        }
        if (list.Count > Max) Trim(list);
        return list;
    }

    static void Trim(List<Visit> list)
    {
        list.RemoveRange(0, list.Count - KeepAfterTrim); // oldest first in the file
        Store.WriteAtomic(FilePath, string.Concat(list.Select(v => JsonSerializer.Serialize(v) + "\n")));
    }

    public static void Add(string title, string url)
    {
        var v = new Visit(title, url, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Visits.Add(v);
        Directory.CreateDirectory(Store.Dir);
        File.AppendAllText(FilePath, JsonSerializer.Serialize(v) + "\n");
        if (Visits.Count > Max) Trim(Visits);
    }

    public static List<Visit> Recent(int max) => Enumerable.Reverse(Visits).Take(max).ToList();

    public static void RemoveWhere(Predicate<Visit> match)
    {
        if (Visits.RemoveAll(match) == 0) return;
        Store.WriteAtomic(FilePath, string.Concat(Visits.Select(v => JsonSerializer.Serialize(v) + "\n")));
    }

    public static void Clear()
    {
        File.Delete(FilePath);
        cache = new();
    }
}

enum SugKind { Site, PastSearch, SearchNow }
record Suggestion(string Text, string Url, SugKind Kind, string Engine = null);

// Address-bar suggestions like barra ejemplo.png: top site, past searches, "search this", other pages.
static class Suggestions
{
    const StringComparison NoCase = StringComparison.OrdinalIgnoreCase;

    public static string SearchQuery(string url) => Search(url).Query;

    static (string Query, string Engine) Search(string url)
    {
        if (!url.Contains("q=")) return default; // fast path: runs for every visit on every keystroke
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return default;
        string engine = u.Host.Contains("duckduckgo.") ? "DuckDuckGo" : u.Host.Contains("google.") ? "Google" : u.Host.Contains("bing.") ? "Microsoft Bing" : null;
        if (engine == null || u.AbsolutePath is not ("/" or "/search" or "/html/")) return default;
        var q = System.Web.HttpUtility.ParseQueryString(u.Query)["q"];
        return string.IsNullOrWhiteSpace(q) ? default : (q.Trim(), engine);
    }

    // Plain string ops, not Regex: these run for every visit on every keystroke.
    public static string Strip(string url)
    {
        var s = url.StartsWith("https://") ? url[8..] : url.StartsWith("http://") ? url[7..] : url;
        return (s.StartsWith("www.") ? s[4..] : s).TrimEnd('/');
    }

    static readonly char[] HostEnd = { '/', '?', '#', ':' };
    public static void Prepare(IEnumerable<Visit> visits) { foreach (var v in visits) Of(v); }

    // What every keystroke needs from a visit, worked out once per visit (20k visits: ~275 ms per key without it).
    sealed record Info(string Strip, string Key, string Host, string Query, string Engine, string Lower, string[] Words);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Visit, Info> Infos = new();
    static Info Of(Visit v) => Infos.GetValue(v, x =>
    {
        var (q, e) = Search(x.Url);
        var st = Strip(x.Url);
        return new(st, st.ToLowerInvariant(), Host(x.Url), q, e, (x.Title + " " + st).ToLowerInvariant(),
            x.Title.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries));
    });

    static string Host(string url)
    {
        var h = Strip(url);
        int end = h.IndexOfAny(HostEnd);
        return end < 0 ? h : h[..end];
    }

    // Inline completion: the most visited site (or address, once a '/' is typed) that starts with what was typed.
    // None when a site known by its name is visited more: "g" must not fill gds.google.com when Gmail
    // (mail.google.com) is the "g" site you use; that one is offered first in the list instead.
    public static string Complete(string typed, IEnumerable<Visit> visits)
    {
        if (typed.Length == 0 || typed.Contains(' ')) return null;
        bool path = typed.Contains('/');
        var best = visits.Select(v => path ? Of(v).Strip : Of(v).Host)
            .Where(c => c.Length > typed.Length && c.StartsWith(typed, NoCase))
            .GroupBy(c => c.ToLowerInvariant())
            .Select(g => (Key: g.Key, N: g.Count()))
            .OrderByDescending(g => g.N).FirstOrDefault();
        if (!path && ByName(typed, visits) is { } named && named.N > best.N) return null;
        return best.Key;
    }

    // The most visited site whose page title has a word starting with what was typed ("gm" -> "Gmail"),
    // when its address does not already start with it. Opens the site's root.
    public static (Suggestion S, int N)? ByName(string typed, IEnumerable<Visit> visits)
    {
        typed = typed.Trim();
        if (typed.Length == 0 || typed.Contains('/')) return null;
        var low = typed.ToLowerInvariant();
        var hit = visits
            .Where(v => Of(v) is var i && i.Words.Length > 0 && i.Query == null && !i.Host.StartsWith(typed, NoCase)
                && i.Words.Any(w => w.StartsWith(low, StringComparison.Ordinal)))
            .GroupBy(v => Of(v).Host.ToLowerInvariant())
            .OrderByDescending(g => g.Count()).FirstOrDefault();
        if (hit == null) return null;
        var title = hit.GroupBy(v => v.Title).OrderByDescending(t => t.Count()).First().Key; // "Gmail", not one inbox count
        return (new Suggestion(title, "https://" + hit.Key + "/", SugKind.Site), hit.Count());
    }

    static readonly char[] Separators = " -|:()[]@.,·–—/".ToCharArray();

    // Scans the whole history on each keystroke, on per-visit data worked out once (Of): ~ms for 20k visits.
    public static List<Suggestion> For(string typed, IReadOnlyList<Visit> visits, int max = 9)
    {
        typed = typed.Trim();
        if (typed.Length == 0) return new();
        var sites = new Dictionary<string, (Visit V, int N)>(); // Suggestion objects only for the rows shown
        var searches = new Dictionary<string, (Suggestion S, int N)>();
        var low = typed.ToLowerInvariant();
        foreach (var v in visits)
        {
            var info = Of(v);
            var (q, engine) = (info.Query, info.Engine);
            if (q != null)
            {
                if (!q.Contains(typed, NoCase)) continue;
                var key = q.ToLowerInvariant();
                searches[key] = (new(q, v.Url, SugKind.PastSearch, engine), searches.TryGetValue(key, out var o) ? o.N + 1 : 1);
            }
            else if (info.Lower.Contains(low, StringComparison.Ordinal))
            {
                ref var e = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sites, info.Key, out _);
                e = (v, e.N + 1); // newest visit's title wins
            }
        }
        List<Suggestion> Ranked(Dictionary<string, (Suggestion S, int N)> d) => d.Values
            .OrderByDescending(x => x.S.Text.StartsWith(typed, NoCase) || Strip(x.S.Url).StartsWith(typed, NoCase))
            .ThenByDescending(x => x.N).Select(x => x.S).ToList();

        var siteList = sites.Values
            .OrderByDescending(x => x.V.Title.StartsWith(typed, NoCase) || Of(x.V).Strip.StartsWith(typed, NoCase))
            .ThenByDescending(x => x.N).Take(100) // partial sort; rows removed below still leave plenty
            .Select(x => new Suggestion(x.V.Title.Length > 0 ? x.V.Title : Of(x.V).Strip, x.V.Url, SugKind.Site)).ToList();
        var result = new List<Suggestion>();
        var top = Complete(typed, visits);
        if (top == null && ByName(typed, visits) is { } named)
        {
            result.Add(named.S); // first row, preselected: Enter opens it
            siteList.RemoveAll(x => Host(x.Url).Equals(Host(named.S.Url), NoCase));
        }
        else if (top != null)
        {
            var s = siteList.FirstOrDefault(x => Strip(x.Url).Equals(top, NoCase)) ?? new Suggestion(top, "https://" + top, SugKind.Site);
            siteList.Remove(s);
            result.Add(s);
        }
        result.AddRange(Ranked(searches).Take(3));
        result.Add(new(typed, global::Search.For(typed), SugKind.SearchNow));
        result.AddRange(siteList.Take(max - result.Count));
        return result;
    }

    public static void Remove(Suggestion s)
    {
        if (s.Kind == SugKind.PastSearch) History.RemoveWhere(v => string.Equals(SearchQuery(v.Url), s.Text, NoCase));
        else if (s.Kind == SugKind.Site) History.RemoveWhere(v => Strip(v.Url).Equals(Strip(s.Url), NoCase));
    }
}

// Search engine chosen in Configuración, kept in buscador.txt; DuckDuckGo until changed.
static class Search
{
    static readonly Dictionary<string, (string Name, string Url)> Engines = new()
    {
        ["duckduckgo"] = ("DuckDuckGo", "https://duckduckgo.com/?q="),
        ["google"] = ("Google", "https://www.google.com/search?q="),
        ["bing"] = ("Bing", "https://www.bing.com/search?q="),
    };
    static readonly string File = Path.Combine(Store.Dir, "buscador.txt");
    static string id;
    public static string Id => id ??= System.IO.File.Exists(File) && Engines.ContainsKey(System.IO.File.ReadAllText(File).Trim())
        ? System.IO.File.ReadAllText(File).Trim() : "duckduckgo";
    public static string Name => Engines[Id].Name;
    public static string For(string query, string engine = null) => Engines[engine ?? Id].Url + Uri.EscapeDataString(query);
    public static void Set(string engine)
    {
        if (engine == null || !Engines.ContainsKey(engine)) return; // only our three
        id = engine;
        Directory.CreateDirectory(Store.Dir);
        System.IO.File.WriteAllText(File, engine);
    }
}

static class Store
{
    // data folder keeps the old name (Viora was "Navegador Ligero"): logins, session and history live here
    // VIORA_TEST_DIR: test copy with its own empty profile, so tests run beside the user's Viora (see Program.Test)
    public static readonly string Dir = Program.Test ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NavegadorLigero");
    static readonly string IconDir = Path.Combine(Dir, "iconos");

    public static List<Link> Load(string file, Func<List<Link>> fallback)
    {
        var p = Path.Combine(Dir, file);
        try { if (File.Exists(p)) return JsonSerializer.Deserialize<List<Link>>(File.ReadAllText(p)) ?? new(); }
        catch (JsonException) { } // corrupt file: start again from the fallback
        var list = fallback();
        Save(file, list);
        return list;
    }

    public static void Save(string file, List<Link> list)
    {
        Directory.CreateDirectory(Dir);
        WriteAtomic(Path.Combine(Dir, file), JsonSerializer.Serialize(list));
    }

    public static string ReadText(string file) => File.Exists(Path.Combine(Dir, file)) ? File.ReadAllText(Path.Combine(Dir, file)) : "";

    // Write to a temp file, then swap it in: a crash mid-write leaves the old file whole, never half a file.
    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, true);
    }

    // First run: copy the bookmarks bar from an installed Chromium browser.
    public static List<Link> ImportBookmarks()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var rel in new[] { @"imput\Helium", @"BraveSoftware\Brave-Browser", @"Google\Chrome", @"Microsoft\Edge" })
        {
            var f = Path.Combine(local, rel, "User Data", "Default", "Bookmarks");
            if (!File.Exists(f)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                // shortcut: only links at the top of the bar, folders skipped; add folder menus if needed
                return doc.RootElement.GetProperty("roots").GetProperty("bookmark_bar").GetProperty("children").EnumerateArray()
                    .Where(c => c.GetProperty("type").GetString() == "url")
                    .Select(c => new Link(c.GetProperty("name").GetString(), c.GetProperty("url").GetString())).ToList();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or IOException) { }
        }
        return new();
    }

    public static string IconPath(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? Path.Combine(IconDir, u.Host + ".png") : null;

    public static Bitmap Icon(string url, int size)
    {
        var p = IconPath(url);
        if (p == null || !File.Exists(p)) return null;
        try { using var s = File.OpenRead(p); using var img = Image.FromStream(s); return new Bitmap(img, size, size); }
        catch (ArgumentException) { return null; } // unreadable image
    }

    public static void SaveIcon(string url, byte[] png)
    {
        var p = IconPath(url);
        if (p == null) return;
        Directory.CreateDirectory(IconDir);
        File.WriteAllBytes(p, png);
    }
}

class Tab
{
    public WebView2 View;
    public string Title = "Nueva pestaña";
    public Bitmap Icon;
    public string Pending; // restored or unloaded tab: loads when selected
    public bool Started; // engine (WebView2) created; restored tabs start it only when first shown
    public DateTime HiddenAt = DateTime.MaxValue;
    public int Volume = 100; // percent, 0-600
    public bool Audible, Muted; // shown as a speaker on the tab; a click there mutes/unmutes
    public DateTime AudibleAt; // last time sound started or stopped: a playlist goes quiet for a moment between videos
    public int Blocked; // ads/trackers/popups Viora's blocker stopped on the current page (check mark in the address bar)
    public bool FromPage, Loaded; // opened by a page (link with target, window.open); has shown a document
    public readonly DateTime Opened = DateTime.UtcNow;
}

// Borderless notice that never takes focus from the page (used for finished downloads).
class Toast : Form
{
    public Toast()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Field;
    }
    protected override bool ShowWithoutActivation => true;
}

// Tabs drawn inside the title bar, plus minimize/maximize/close.
class TabStrip : Control
{
    public List<Tab> Tabs;
    public int Sel;
    public event Action<int> SelectAt, CloseAt, MenuAt, MuteAt;
    public event Action<int, Point> DetachAt; // tab dropped outside the strip, at this screen point
    public event Action<int, Point> Dragging; // tab dragged outside the strip: show where it will land
    public event Action DragEnd;
    public event Action<int, int> Reorder; // tab dragged along the strip onto another tab's place
    bool Outside(Point p) => p.Y > Height + S(30) || p.Y < -S(30);
    int pressed = -1;
    public event Action Add, Min, Max, Exit;
    Point mouse = new(-1, -1);
    float K => DeviceDpi / 96f;
    int S(float v) => (int)(v * K);

    public TabStrip()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Frame;
    }

    Rectangle WinBtn(int i) => new(Width - S(46) * (3 - i), 0, S(46), S(32)); // 0 min, 1 max, 2 close
    Rectangle TabRect(int i)
    {
        int w = Math.Min(S(196), (Width - S(46) * 3 - S(60)) / Math.Max(1, Tabs.Count));
        return new(S(6) + i * w, S(4), w - S(4), Height - S(6));
    }
    Rectangle CloseRect(Rectangle t) => new(t.Right - S(24), t.Y + (t.Height - S(18)) / 2, S(18), S(18));
    Rectangle SpeakerRect(Rectangle t) => new(t.Right - S(46), t.Y + (t.Height - S(18)) / 2, S(18), S(18));
    bool HasSpeaker(int i) => Tabs[i].Audible || Tabs[i].Muted;
    Rectangle AddRect { get { var r = TabRect(Tabs.Count); return new(r.X + S(2), r.Y + (r.Height - S(26)) / 2, S(26), S(26)); } }

    bool IsEmpty(Point p) =>
        !AddRect.Contains(p) && !Enumerable.Range(0, 3).Any(i => WinBtn(i).Contains(p)) && !Enumerable.Range(0, Tabs.Count).Any(i => TabRect(i).Contains(p));

    protected override void WndProc(ref Message m)
    {
        // Empty space lets the form handle it as the window's caption (drag, double-click maximize, snap).
        if (m.Msg == 0x84 && IsEmpty(PointToClient(new Point((short)(long)m.LParam, (short)((long)m.LParam >> 16)))))
        {
            m.Result = -1; // HTTRANSPARENT
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < Tabs.Count; i++)
        {
            var r = TabRect(i);
            if (i == Sel || r.Contains(mouse))
            {
                using var b = new SolidBrush(i == Sel ? Theme.Tab : Theme.TabHover);
                using var path = Theme.Round(r, S(8));
                g.FillPath(b, path);
            }
            int x = r.X + S(10);
            if (Tabs[i].Icon != null) g.DrawImage(Tabs[i].Icon, x, r.Y + (r.Height - S(16)) / 2, S(16), S(16));
            var cr = CloseRect(r);
            int textEnd = cr.X;
            if (HasSpeaker(i))
            {
                var sr = SpeakerRect(r);
                textEnd = sr.X;
                if (sr.Contains(mouse)) using (var b = new SolidBrush(Theme.Field)) g.FillEllipse(b, sr);
                Theme.Glyph(g, Tabs[i].Muted ? "\uE74F" : "\uE767", sr, Theme.Text, Theme.IconS);
            }
            TextRenderer.DrawText(g, Tabs[i].Title, Theme.Ui, new Rectangle(x + S(22), r.Y, textEnd - x - S(24), r.Height), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (cr.Contains(mouse)) using (var b = new SolidBrush(Theme.Field)) g.FillEllipse(b, cr);
            Theme.Glyph(g, "\uE8BB", cr, Theme.Text, Theme.IconS);
        }
        var a = AddRect;
        if (a.Contains(mouse)) using (var b = new SolidBrush(Theme.Tab)) g.FillEllipse(b, a);
        Theme.Glyph(g, "\uE710", a, Theme.Text, Theme.IconS);

        bool maxed = FindForm()?.WindowState == FormWindowState.Maximized;
        string[] glyphs = { "\uE921", maxed ? "\uE923" : "\uE922", "\uE8BB" };
        for (int i = 0; i < 3; i++)
        {
            var r = WinBtn(i);
            if (r.Contains(mouse)) using (var b = new SolidBrush(i == 2 ? Theme.CloseRed : Theme.Tab)) g.FillRectangle(b, r);
            Theme.Glyph(g, glyphs[i], r, Theme.Text, Theme.IconS);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        mouse = e.Location;
        Invalidate();
        if (pressed < 0 || e.Button != MouseButtons.Left) return;
        if (Outside(e.Location)) { Dragging?.Invoke(pressed, PointToScreen(e.Location)); return; }
        DragEnd?.Invoke();
        // inside the strip: swap places as soon as the cursor is over a neighbour (like Chrome)
        int over = Enumerable.Range(0, Tabs.Count).FirstOrDefault(i => { var r = TabRect(i); return e.X >= r.Left && e.X < r.Right; }, -1);
        if (over >= 0 && over != pressed) { Reorder?.Invoke(pressed, over); pressed = over; }
    }
    protected override void OnMouseLeave(EventArgs e) { mouse = new(-1, -1); Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        pressed = Enumerable.Range(0, Tabs.Count).FirstOrDefault(i => TabRect(i).Contains(e.Location), -1);
        if (pressed >= 0 && e.Button == MouseButtons.Right) MenuAt?.Invoke(pressed);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var p = e.Location;
        int from = pressed;
        pressed = -1;
        DragEnd?.Invoke();
        if (from >= 0 && e.Button == MouseButtons.Left && Outside(p))
        {
            DetachAt?.Invoke(from, PointToScreen(p));
            return;
        }
        if (e.Button == MouseButtons.Right) return;
        if (WinBtn(0).Contains(p)) Min?.Invoke();
        else if (WinBtn(1).Contains(p)) Max?.Invoke();
        else if (WinBtn(2).Contains(p)) Exit?.Invoke();
        else if (AddRect.Contains(p)) Add?.Invoke();
        else for (int i = 0; i < Tabs.Count; i++)
        {
            var r = TabRect(i);
            if (!r.Contains(p)) continue;
            if (e.Button == MouseButtons.Middle || CloseRect(r).Contains(p)) CloseAt?.Invoke(i);
            else if (HasSpeaker(i) && SpeakerRect(r).Contains(p)) MuteAt?.Invoke(i);
            else SelectAt?.Invoke(i);
            break;
        }
    }
}

// Tooltip-like window: never takes focus, clicks and WindowFromPoint go through it.
class DragMark : Form
{
    public DragMark()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Field;
        Opacity = 0.95;
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08 | 0x20 | 0x80 | 0x08000000; // TOPMOST | TRANSPARENT | TOOLWINDOW | NOACTIVATE
            return cp;
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        using var pen = new Pen(Theme.Focus);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Theme.Ui, new Rectangle(8, 0, Width - 12, Height), Theme.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }
}

class IconButton : Control
{
    public string Glyph;
    bool hot;

    public IconButton(string glyph, Action click)
    {
        Glyph = glyph;
        DoubleBuffered = true;
        BackColor = Theme.Frame;
        Click += (_, _) => click();
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        int s = (int)(30 * DeviceDpi / 96f);
        var r = new Rectangle((Width - s) / 2, (Height - s) / 2, s, s);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (hot && Enabled) using (var b = new SolidBrush(Theme.Tab)) e.Graphics.FillEllipse(b, r);
        Theme.Glyph(e.Graphics, Glyph, r, Enabled ? Theme.Text : Theme.Dim);
    }
}

class AddressBox : Control
{
    public readonly TextBox Box = new() { BorderStyle = BorderStyle.None, BackColor = Theme.Field, ForeColor = Theme.Text, Font = Theme.Big };
    float K => DeviceDpi / 96f;
    string zoom;
    public event Action ZoomReset;

    // "125 %" at the right end while the page is zoomed; a click goes back to 100 %. null hides it.
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Zoom
    {
        get => zoom;
        set { if (zoom == value) return; zoom = value; PerformLayout(); Invalidate(); }
    }

    Rectangle ZoomRect => zoom == null ? Rectangle.Empty
        : new Rectangle(Width - (int)(64 * K), (int)(5 * K), (int)(54 * K), Height - (int)(10 * K));

    // Check mark (and count) left of the zoom pill while Viora's ad blocker works on this page; null hides it.
    string blocked;
    readonly ToolTip tip = new();
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Blocked
    {
        get => blocked;
        set { if (blocked == value) return; blocked = value; PerformLayout(); Invalidate(); }
    }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string BlockedTip { get; set; }

    Rectangle BlockRect => blocked == null ? Rectangle.Empty
        : new Rectangle(Width - (int)(((zoom == null ? 10 : 70) + 50) * K), (int)(5 * K), (int)(46 * K), Height - (int)(10 * K));

    static readonly Color Checked = Color.FromArgb(0x7D, 0xD8, 0x8C); // green check: blocker working
    bool overBlock;
    protected override void OnMouseMove(MouseEventArgs e)
    {
        Cursor = ZoomRect.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
        var over = BlockRect.Contains(e.Location);
        if (over == overBlock) return;
        overBlock = over;
        if (over) tip.Show(BlockedTip, this, BlockRect.Left, Height); else tip.Hide(this);
    }
    protected override void OnMouseLeave(EventArgs e) { overBlock = false; tip.Hide(this); base.OnMouseLeave(e); }
    protected override void OnMouseClick(MouseEventArgs e) { if (ZoomRect.Contains(e.Location)) ZoomReset?.Invoke(); }

    public AddressBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true); // repaint the whole pill when the window is resized
        BackColor = Theme.Frame;
        Controls.Add(Box);
        Box.GotFocus += (_, _) => { Invalidate(); BeginInvoke(Box.SelectAll); };
        Box.LostFocus += (_, _) => Invalidate();
        Disposed += (_, _) => tip.Dispose();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        int x = (int)(34 * K);
        int right = (int)(((zoom == null ? 14 : 70) + (blocked == null ? 0 : 50)) * K);
        Box.SetBounds(x, (Height - Box.Height) / 2, Width - x - right, Box.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        using var path = Theme.Round(r, r.Height / 2);
        using (var b = new SolidBrush(Theme.Field)) g.FillPath(b, path);
        if (Box.Focused) using (var p = new Pen(Theme.Focus, 2 * K)) g.DrawPath(p, path);
        Theme.Glyph(g, "\uE721", new Rectangle((int)(10 * K), 0, (int)(18 * K), Height), Theme.Text, Theme.IconS);
        if (blocked != null)
        {
            var c = BlockRect;
            using (var pill = Theme.Round(c, c.Height / 2f))
            using (var b = new SolidBrush(Theme.Tab)) g.FillPath(b, pill);
            var check = new Rectangle(c.X + (int)(4 * K), c.Y, (int)(16 * K), c.Height);
            Theme.Glyph(g, "\uE73E", check, Checked, Theme.IconS);
            TextRenderer.DrawText(g, blocked, Font, new Rectangle(check.Right, c.Y, c.Right - check.Right - (int)(4 * K), c.Height), Checked,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        if (zoom == null) return;
        var z = ZoomRect;
        using (var pill = Theme.Round(z, z.Height / 2f))
        using (var b = new SolidBrush(Theme.Tab)) g.FillPath(b, pill);
        TextRenderer.DrawText(g, zoom, Font, z, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

// Dropdown under the address bar. Not focusable, so typing stays in the address box.
class SuggestBox : Control
{
    public List<Suggestion> Items = new();
    public string Typed = "";
    public int Sel = -1;
    public event Action<Suggestion> Pick, Remove;
    int hover = -1;
    Point mouse;
    readonly Dictionary<string, Bitmap> icons = new();
    static readonly Font Bold = new("Segoe UI", 10.5f, FontStyle.Bold);
    static readonly Color Link = Color.FromArgb(0xA8, 0xC7, 0xFA);
    float K => DeviceDpi / 96f;
    int S(float v) => (int)(v * K);
    public int RowH => S(30);

    public SuggestBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Field;
        Visible = false;
    }

    Rectangle Row(int i) => new(S(4), S(4) + i * RowH, Width - S(8), RowH);
    Rectangle XRect(int i) { var r = Row(i); return new(r.Right - S(32), r.Y + (RowH - S(24)) / 2, S(24), S(24)); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var border = new Pen(Theme.Tab)) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        for (int i = 0; i < Items.Count; i++)
        {
            var r = Row(i);
            var s = Items[i];
            if (i == Sel || i == hover) using (var b = new SolidBrush(Theme.Tab)) using (var p = Theme.Round(r, S(6))) g.FillPath(b, p);

            // icon: site favicon, clock for past searches, magnifier for "search this"
            var iconRect = new Rectangle(r.X + S(8), r.Y, S(20), r.Height);
            var fav = s.Kind == SugKind.Site ? Favicon(s.Url) : null;
            if (fav != null) g.DrawImage(fav, iconRect.X + S(2), r.Y + (r.Height - S(16)) / 2, S(16), S(16));
            else Theme.Glyph(g, s.Kind == SugKind.PastSearch ? "\uE81C" : s.Kind == SugKind.SearchNow ? "\uE721" : "\uE774", iconRect, Theme.Dim, Theme.IconS);

            var x = XRect(i);
            var runs = Highlight(s.Text, Theme.Text);
            if (s.Kind == SugKind.Site) { runs.Add((" - ", Theme.Big, Theme.Dim)); runs.AddRange(Highlight(Suggestions.Strip(s.Url), Link)); }
            if (s.Kind == SugKind.PastSearch) runs.Add((" - Búsqueda de " + s.Engine, Theme.Big, Theme.Dim));
            DrawRuns(g, runs, new Rectangle(r.X + S(36), r.Y, x.X - r.X - S(44), r.Height));

            if ((i == Sel || i == hover) && s.Kind != SugKind.SearchNow)
            {
                if (x.Contains(mouse)) using (var b = new SolidBrush(Theme.Field)) g.FillEllipse(b, x);
                Theme.Glyph(g, "\uE8BB", x, Theme.Text, Theme.IconS);
            }
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) return;
        foreach (var b in icons.Values) b?.Dispose(); // reload fresh next time; nothing piles up
        icons.Clear();
    }

    // Text split so the part matching what was typed is bold.
    List<(string, Font, Color)> Highlight(string text, Color c)
    {
        int at = Typed.Length > 0 ? text.IndexOf(Typed, StringComparison.OrdinalIgnoreCase) : -1;
        if (at < 0) return new() { (text, Theme.Big, c) };
        return new() { (text[..at], Theme.Big, c), (text.Substring(at, Typed.Length), Bold, c), (text[(at + Typed.Length)..], Theme.Big, c) };
    }

    static void DrawRuns(Graphics g, List<(string Text, Font Font, Color Color)> runs, Rectangle area)
    {
        const TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        int x = area.X;
        foreach (var (text, font, color) in runs)
        {
            if (text.Length == 0) continue;
            var t = text.Replace(' ', '\u00A0'); // measured width keeps trailing spaces
            int w = TextRenderer.MeasureText(g, t, font, Size.Empty, f).Width;
            if (x + w > area.Right)
            {
                TextRenderer.DrawText(g, t, font, new Rectangle(x, area.Y, area.Right - x, area.Height), color, f | TextFormatFlags.EndEllipsis);
                return;
            }
            TextRenderer.DrawText(g, t, font, new Rectangle(x, area.Y, w, area.Height), color, f);
            x += w;
        }
    }

    Bitmap Favicon(string url)
    {
        var key = Store.IconPath(url);
        if (key == null) return null;
        if (!icons.TryGetValue(key, out var bmp)) icons[key] = bmp = Store.Icon(url, S(16)); // null cached too: no file
        return bmp;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        mouse = e.Location;
        hover = Enumerable.Range(0, Items.Count).FirstOrDefault(i => Row(i).Contains(e.Location), -1);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || hover < 0 || hover >= Items.Count) return;
        if (XRect(hover).Contains(e.Location) && Items[hover].Kind != SugKind.SearchNow) Remove?.Invoke(Items[hover]);
        else Pick?.Invoke(Items[hover]);
    }
}

class Browser : Form
{
    protected override bool ShowWithoutActivation => Program.Test != null; // test copies never take the focus
    readonly SuggestBox suggest = new();
    bool noComplete, completing;
    readonly List<Tab> tabs = new();
    readonly TabStrip strip = new() { Dock = DockStyle.Top };
    readonly AddressBox address = new() { Dock = DockStyle.Fill };
    readonly FlowLayoutPanel bar = new() { Dock = DockStyle.Top, WrapContents = false, BackColor = Theme.Frame };
    readonly Panel content = new() { Dock = DockStyle.Fill, BackColor = Theme.Page };
    readonly ContextMenuStrip bookmarkMenu = DarkMenu(), extMenu = DarkMenu();
    IconButton back, forward, star, extButton, volumeButton;
    CoreWebView2Environment env;
    static Task<CoreWebView2Environment> sharedEnv;
    static Task blocklistTask; // ~162k domains read off the UI thread, while the engine starts // one engine for every window
    // Twitch ad script next to the exe, run only on twitch.tv pages; null when the file is missing.
    static string twitchVaft;
    static string TwitchVaft => twitchVaft ??= File.Exists(Path.Combine(AppContext.BaseDirectory, "twitch-vaft.js"))
        ? "if (/(^|\\.)twitch\\.tv$/.test(location.hostname)) {\n" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "twitch-vaft.js")) + "\n}"
        : null;
    static readonly List<Browser> Open = new();
    public static string StartUrl;

    // A link from another app (default browser): new tab in the last window, brought to the front.
    public static void OpenFromOutside(string url)
    {
        var w = Open.LastOrDefault(b => !b.IsDisposed && !b.incognito) ?? Open.LastOrDefault(b => !b.IsDisposed);
        if (w == null) return;
        if (w.WindowState == FormWindowState.Minimized) w.WindowState = FormWindowState.Normal;
        w.Activate();
        if (string.IsNullOrEmpty(url)) return;
        nextFromPage = true; // like a page's popup: closed if it only starts a download (Discord file links)
        _ = w.NewTab(url);
    }
    readonly Tab adopted;
    readonly bool secondary; // window made by separating a tab or from the menu: no session restore, no saved placement
    // private window: own in-memory profile (cookies, logins, cache gone when it closes), no history, not in the session
    readonly bool incognito;
    readonly ContextMenuStrip tabMenu = DarkMenu();
    int menuTab;
    static List<Link> bookmarks, shortcuts; // one copy for all windows: a second window cannot save over the first's changes
    Link menuLink;
    Tab shown;
    Bitmap globe;
    int sel;
    readonly float K;
    int S(float v) => (int)(v * K);

    Tab Cur => tabs.Count > sel ? tabs[sel] : null;
    CoreWebView2 Core => Cur?.View.CoreWebView2;

    public Browser(Tab adopt = null, Rectangle? at = null, bool incognito = false)
    {
        Open.Add(this);
        Engine();
        adopted = adopt;
        secondary = at != null;
        this.incognito = incognito;
        K = DeviceDpi / 96f;
        Text = incognito ? "Viora (incógnito)" : "Viora";
        // taskbar / Alt+Tab icon; without it WinForms shows its default one
        var ico = Path.Combine(AppContext.BaseDirectory, "viora.ico");
        if (File.Exists(ico)) Icon = new Icon(ico);
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Theme.Frame;
        MinimumSize = new Size(S(500), S(300));
        if (at is { } place) { StartPosition = FormStartPosition.Manual; Bounds = place; }
        else RestoreWindow();
        Padding = new Padding(S(4));
        globe = Theme.GlobeIcon(S(16));

        strip.Height = S(34);
        strip.Tabs = tabs;
        strip.SelectAt += SelectTab;
        strip.CloseAt += i => CloseTab(i);
        strip.MuteAt += i => { if (tabs[i].View.CoreWebView2 is { } c) c.IsMuted = !c.IsMuted; };
        strip.Add += () => _ = NewTab();
        strip.Min += () => WindowState = FormWindowState.Minimized;
        strip.Max += () => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
        strip.Exit += Close;
        strip.DetachAt += Detach;
        strip.Reorder += (from, to) =>
        {
            var current = Cur;
            var t = tabs[from];
            tabs.RemoveAt(from);
            tabs.Insert(to, t);
            sel = strip.Sel = tabs.IndexOf(current);
            strip.Invalidate();
            SaveSession();
        };
        strip.Dragging += ShowDragMark;
        strip.DragEnd += () => dragMark?.Hide();
        var toNew = tabMenu.Items.Add("Mover a ventana nueva", null, (_, _) =>
        {
            var c = Screen.FromControl(this).WorkingArea;
            MoveTab(menuTab, null, new Point(c.X + c.Width / 2 - S(300), c.Y + S(80)));
        });
        Browser Other() => Open.FirstOrDefault(b => b != this && b.incognito == incognito); // private tabs never mix with normal ones
        var merge = tabMenu.Items.Add("Juntar con la otra ventana", null, (_, _) => MoveTab(menuTab, Other(), default));
        strip.MenuAt += i =>
        {
            menuTab = i;
            toNew.Enabled = tabs.Count > 1;
            merge.Enabled = Other() != null;
            tabMenu.Show(Cursor.Position);
        };

        var toolbar = new Panel { Dock = DockStyle.Top, Height = S(36), BackColor = Theme.Frame, Padding = new Padding(S(4), S(4), S(4), S(4)) };
        back = new IconButton("\uE72B", () => Core?.GoBack()) { Dock = DockStyle.Left, Width = S(34), Enabled = false };
        forward = new IconButton("\uE72A", () => Core?.GoForward()) { Dock = DockStyle.Left, Width = S(34), Enabled = false };
        var reload = new IconButton("\uE72C", () => Core?.Reload()) { Dock = DockStyle.Left, Width = S(34) };
        star = new IconButton("\uE734", ToggleBookmark) { Dock = DockStyle.Right, Width = S(38) };
        extButton = new IconButton("\uEA86", () => ShowExtensions()) { Dock = DockStyle.Right, Width = S(38) };
        volumeButton = new IconButton("\uE767", ShowVolume) { Dock = DockStyle.Right, Width = S(38) };
        var mainMenu = DarkMenu();
        void Item(string text, string keys, Action click) =>
            mainMenu.Items.Add(new ToolStripMenuItem(text, null, (_, _) => click()) { ShortcutKeyDisplayString = keys });
        Item("Nueva pestaña", "Ctrl+T", () => _ = NewTab());
        Item("Nueva ventana", "Ctrl+N", () => OpenWindow(false));
        Item("Nueva ventana de incógnito", "Ctrl+Mayús+N", () => OpenWindow(true));
        mainMenu.Items.Add(new ToolStripSeparator());
        Item("Historial", "Ctrl+H", OpenHistory);
        Item("Descargas", "Ctrl+J", () => Core?.OpenDefaultDownloadDialog());
        mainMenu.Items.Add(new ToolStripSeparator());
        Item("Configuración", "", OpenSettings);
        mainMenu.Items.Add(new ToolStripSeparator());
        // per-site exception for Viora's blocklist (Pie Adblock has its own rules and keeps blocking)
        var blockHere = new ToolStripMenuItem("Bloquear anuncios en este sitio", null, (_, _) =>
        {
            if (SiteHost(Core?.Source) is not { } h) return;
            if (!Blocker.Allowed.Remove(h)) Blocker.Allowed.Add(h);
            Blocker.SaveAllowed();
            Core.Reload();
        });
        mainMenu.Items.Add(blockHere);
        mainMenu.Opening += (_, _) =>
        {
            var h = SiteHost(Core?.Source);
            blockHere.Enabled = h != null;
            blockHere.Checked = h == null || !Blocker.Allowed.Contains(h);
        };
        IconButton menuButton = null;
        menuButton = new IconButton("\uE712", () => mainMenu.Show(menuButton, new Point(menuButton.Width - mainMenu.Width, menuButton.Height)))
            { Dock = DockStyle.Right, Width = S(38) };
        toolbar.Controls.Add(address);
        toolbar.Controls.Add(volumeButton);
        toolbar.Controls.Add(star);
        toolbar.Controls.Add(extButton);
        if (incognito) toolbar.Controls.Add(new IconButton("\uED1A", () => { }) { Dock = DockStyle.Right, Width = S(38) }); // private-window badge
        toolbar.Controls.Add(menuButton);
        toolbar.Controls.Add(reload);
        toolbar.Controls.Add(forward);
        toolbar.Controls.Add(back);

        bar.Height = S(30);
        bar.Padding = new Padding(S(4), 0, 0, 0);
        var line = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Tab };
        // like Chrome's bookmark bar menu (marcadorbarra.png); menuLink == null: right-click on the empty bar
        var openNew = bookmarkMenu.Items.Add("Abrir en pestaña nueva", null, (_, _) => _ = NewTab(menuLink.Url));
        var edit = bookmarkMenu.Items.Add("Editar...", null, (_, _) =>
        {
            int i = bookmarks.IndexOf(menuLink);
            if (i >= 0 && AskLink("Editar marcador", menuLink.Name, menuLink.Url) is { } l) { bookmarks[i] = l; SaveBookmarks(); }
        });
        bookmarkMenu.Items.Add(new ToolStripSeparator());
        var delete = bookmarkMenu.Items.Add("Suprimir", null, (_, _) => { bookmarks.Remove(menuLink); SaveBookmarks(); });
        bookmarkMenu.Items.Add(new ToolStripSeparator());
        bookmarkMenu.Items.Add("Añadir página...", null, (_, _) =>
        {
            var src = Core?.Source;
            var url = Display(src).Length > 0 ? src : ""; // new-tab / history page: nothing to prefill
            if (AskLink("Añadir página", url.Length > 0 ? Cur.Title : "", url) is not { } l) return;
            int at = menuLink == null ? bookmarks.Count : bookmarks.IndexOf(menuLink) + 1; // after the clicked one
            bookmarks.Insert(Math.Clamp(at, 0, bookmarks.Count), l);
            SaveBookmarks();
        });
        bookmarkMenu.Opening += (_, _) => openNew.Enabled = edit.Enabled = delete.Enabled = menuLink != null;
        bar.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) { menuLink = null; bookmarkMenu.Show(bar, e.Location); } };

        address.Box.KeyDown += (_, e) =>
        {
            noComplete = e.KeyCode is Keys.Back or Keys.Delete; // erasing must not re-fill the text
            int n = suggest.Visible ? suggest.Items.Count : 0;
            switch (e.KeyCode)
            {
                case Keys.Enter:
                    Go(n > 0 && suggest.Sel >= 0 ? suggest.Items[suggest.Sel].Url : ToUrl(address.Box.Text));
                    break;
                case Keys.Down when n > 0: suggest.Sel = Math.Min(suggest.Sel + 1, n - 1); suggest.Invalidate(); break;
                case Keys.Up when n > 0: suggest.Sel = Math.Max(suggest.Sel - 1, -1); suggest.Invalidate(); break;
                case Keys.Delete when e.Shift && n > 0 && suggest.Sel >= 0: RemoveSuggestion(suggest.Items[suggest.Sel]); break;
                case Keys.Escape: suggest.Visible = false; break;
                default: return;
            }
            e.SuppressKeyPress = true;
        };
        address.Box.TextChanged += (_, _) =>
        {
            if (completing) return;
            UpdateSuggestions();
            Autocomplete();
        };
        address.Box.LostFocus += (_, _) => suggest.Visible = false;
        // setting ZoomFactor from code raises no ZoomFactorChanged: hide the % here
        address.ZoomReset += () =>
        {
            if (Cur == null) return;
            Cur.View.ZoomFactor = 1;
            address.Zoom = null;
            if (!incognito) RememberZoom(SiteHost(Core?.Source), 1);
        };
        suggest.Pick += s => Go(s.Url);
        suggest.Remove += RemoveSuggestion;
        Resize += (_, _) =>
        {
            // maximized: tabs touch the top, thin margin on the sides and bottom (like diseño2nav.png)
            Padding = WindowState == FormWindowState.Maximized ? new Padding(S(4), 0, S(4), S(4)) : new Padding(S(4));
            suggest.Visible = false;
            strip.Invalidate();
            if (WindowState == FormWindowState.Minimized && Core != null)
                Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            else Repaint();
        };
        Move += (_, _) => Repaint();

        Controls.Add(content);
        Controls.Add(line);
        Controls.Add(bar);
        Controls.Add(toolbar);
        Controls.Add(strip);
        Controls.Add(suggest); // not docked: floats over the page when shown

        Load += async (_, _) =>
        {
            var blocklist = blocklistTask ??= Task.Run(() => Blocker.Load(AppContext.BaseDirectory));
            bookmarks ??= Store.Load("marcadores.json", Store.ImportBookmarks);
            shortcuts ??= Store.Load("accesos.json", () => new()
            {
                new("youtube", "https://www.youtube.com"),
                new("gmail", "https://mail.google.com"),
            });
            BuildBar();
            env = await Engine();
            await blocklist;
            if (secondary) { if (adopted != null) Adopt(adopted); else await NewTab(); return; }
            // Reopen last session's tabs; they load only when selected, to keep startup fast and RAM low.
            var session = Store.Load("sesion.json", () => new());
            foreach (var s in session) await NewTab(s.Url, s.Name);
            if (session.Count > 0 && StartUrl == null) // opened by a link: only that page loads
                SelectTab(Math.Clamp(int.TryParse(Store.ReadText(ActiveFile), out var a) ? a : 0, 0, tabs.Count - 1));
            else if (session.Count == 0 && StartUrl == null) await NewTab();
            if (StartUrl != null) await NewTab(StartUrl); // opened by clicking a link in another app
            StartUrl = null;
            // suggestions read per-visit data worked out once; do it now, off the UI thread, not on the first keystroke
            var visits = History.Visits.ToArray();
            _ = Task.Run(() => Suggestions.Prepare(visits));
        };
        FormClosing += (_, _) =>
        {
            // like Chrome: closing one of several windows drops its tabs; the last window keeps session and placement
            dragMark?.Dispose();
            if (!incognito && Open.Count(b => !b.incognito) == 1) { SaveSession(); SaveWindow(); }
            Open.Remove(this);
            Open.FirstOrDefault(b => !b.incognito)?.SaveSession();
        };
        FormClosed += (_, _) => { if (Open.Count == 0) Application.ExitThread(); };
        var idle = new System.Windows.Forms.Timer { Interval = 60_000 };
        idle.Tick += (_, _) => UnloadIdleTabs();
        idle.Start();
        FormClosed += (_, _) => idle.Dispose(); // a closed window must not stay alive through its timer
    }

    record WindowPlace(int X, int Y, int W, int H, bool Maximized);
    static readonly string WindowFile = Path.Combine(Store.Dir, "ventana.json");

    // Reopen on the same monitor, at the same place and size, maximized or not, as when it was closed.
    void RestoreWindow()
    {
        StartPosition = FormStartPosition.Manual;
        WindowPlace w = null;
        try { if (File.Exists(WindowFile)) w = JsonSerializer.Deserialize<WindowPlace>(File.ReadAllText(WindowFile)); }
        catch (JsonException) { } // corrupt: use the default below
        var saved = w == null ? Rectangle.Empty : new Rectangle(w.X, w.Y, w.W, w.H);
        // monitor unplugged or layout changed: fall back to the primary one
        var screen = Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.IntersectsWith(saved)) ?? Screen.PrimaryScreen;
        var work = screen.WorkingArea;
        if (saved.IsEmpty)
        {
            var size = new Size(Math.Min(S(1280), work.Width), Math.Min(S(800), work.Height));
            saved = new Rectangle(work.X + (work.Width - size.Width) / 2, work.Y + (work.Height - size.Height) / 2, size.Width, size.Height);
        }
        Bounds = FitInside(saved, work);
        if (w?.Maximized == true) WindowState = FormWindowState.Maximized;
    }

    void SaveWindow()
    {
        if (IsIconic(Handle)) return; // minimized: keep the last useful placement
        bool max = IsZoomed(Handle); // ask Windows: the cached WindowState can be stale for this frameless window
        var r = max ? RestoreBounds : Bounds;
        Directory.CreateDirectory(Store.Dir);
        Store.WriteAtomic(WindowFile, JsonSerializer.Serialize(new WindowPlace(r.X, r.Y, r.Width, r.Height, max)));
    }

    // Shrinks and moves r so it lies fully inside area (nothing spills onto another monitor).
    public static Rectangle FitInside(Rectangle r, Rectangle area)
    {
        int w = Math.Min(r.Width, area.Width), h = Math.Min(r.Height, area.Height);
        return new Rectangle(Math.Clamp(r.X, area.Left, area.Right - w), Math.Clamp(r.Y, area.Top, area.Bottom - h), w, h);
    }

    const string ActiveFile = "pestana-activa.txt";

    void SaveSession()
    {
        if (env == null || incognito) return; // still starting: keep the previous session file
        var kept = Open.Append(this).Distinct().Where(b => !b.incognito).SelectMany(b => b.tabs)
            .Select(t => (Tab: t, Link: new Link(t.Title, t.Pending ?? Display(t.View.CoreWebView2?.Source))))
            .Where(x => x.Link.Url.Length > 0).ToList();
        Store.Save("sesion.json", kept.Select(x => x.Link).ToList());
        // tab to show on next start: this window's current one (or the nearest kept tab before it)
        int active = Math.Max(0, kept.FindIndex(x => x.Tab == Cur));
        Store.WriteAtomic(Path.Combine(Store.Dir, ActiveFile), active.ToString());
    }

    // ---- custom title bar: whole window is client area, edges resize, strip drags ----
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x00040000 | 0x00020000 | 0x00010000; // WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX: snap and animations
            return cp;
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MINMAXINFO { public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x83 && m.WParam != 0) // WM_NCCALCSIZE: no system frame, we draw our own
        {
            m.Result = 0;
            return;
        }
        // Windows paints its classic title bar over ours on these messages (white frame "Nueva pestaña").
        if (m.Msg == 0x85) { m.Result = 0; return; } // WM_NCPAINT: there is no system frame to paint
        if (m.Msg == 0x86) { m.Result = 1; return; } // WM_NCACTIVATE: accept, skip the caption repaint
        if (m.Msg is 0x0C or 0x80 && IsHandleCreated) // WM_SETTEXT, WM_SETICON paint the caption directly
        {
            int style = GetWindowLong(Handle, -16); // GWL_STYLE
            SetWindowLong(Handle, -16, style & ~0x10000000); // hide WS_VISIBLE only while the default handler runs
            base.WndProc(ref m);
            SetWindowLong(Handle, -16, style);
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == 0x24) // WM_GETMINMAXINFO: maximize to the monitor's work area, not over the taskbar
        {
            // shortcut: an auto-hide taskbar gets covered; leave a 1px gap at its edge if that matters
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(MonitorFromWindow(Handle, 2), ref info)) // MONITOR_DEFAULTTONEAREST
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(m.LParam);
                mmi.MaxPosition = new Point(info.Work.L - info.Monitor.L, info.Work.T - info.Monitor.T);
                mmi.MaxSize = new Point(info.Work.R - info.Work.L, info.Work.B - info.Work.T);
                Marshal.StructureToPtr(mmi, m.LParam, false);
            }
            return;
        }
        if (m.Msg == 0x84 && m.Result == 1) // WM_NCHITTEST on our own client area
        {
            var p = PointToClient(new Point((short)(long)m.LParam, (short)((long)m.LParam >> 16)));
            int b = S(6);
            bool l = p.X < b, r = p.X >= Width - b, t = p.Y < b, d = p.Y >= Height - b;
            if (WindowState != FormWindowState.Maximized && (l || r || t || d))
                m.Result = t ? (l ? 13 : r ? 14 : 12) : d ? (l ? 16 : r ? 17 : 15) : l ? 10 : 11;
            else if (p.Y < strip.Bottom)
                m.Result = 2; // HTCAPTION
        }
    }

    // ---- tabs ----
    // restoredTitle != null: tab from the last session, loads when first selected
    static bool nextFromPage; // the next NewTab was asked for by a page (popup or link with a target)

    // popup: the page's window.open request; the tab becomes that window, so window.opener works (Google sign-in
    // on other sites waits for its popup's message: without it X stayed grey and the login reopened X in a 2nd tab).
    async Task NewTab(string url = null, string restoredTitle = null, bool background = false, CoreWebView2NewWindowRequestedEventArgs popup = null)
    {
        var t = new Tab { View = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Page }, FromPage = nextFromPage };
        nextFromPage = false;
        if (restoredTitle != null) { t.Title = restoredTitle; t.Pending = url; }
        content.Controls.Add(t.View);
        tabs.Add(t);
        // A restored tab costs nothing until clicked: each engine view took ~0.1-0.3 s at startup, one after another.
        if (restoredTitle != null) { t.View.Visible = false; strip.Invalidate(); return; }
        if (background) { t.View.Visible = false; t.HiddenAt = DateTime.UtcNow; strip.Invalidate(); } // middle click: stay here
        else SelectTab(tabs.Count - 1);
        await Start(t, url, popup);
    }

    async Task Start(Tab t, string url, CoreWebView2NewWindowRequestedEventArgs popup = null)
    {
        t.Started = true;
        if (incognito)
        {
            var o = env.CreateCoreWebView2ControllerOptions();
            o.IsInPrivateModeEnabled = true;
            o.ProfileName = "incognito";
            await t.View.EnsureCoreWebView2Async(env, o);
        }
        else await t.View.EnsureCoreWebView2Async(env);
        if (t.View.IsDisposed) return;

        var core = t.View.CoreWebView2;
        Browser W() => t.View.FindForm() as Browser ?? this; // the tab can move to another window
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsReputationCheckingRequired = true; // SmartScreen: warns on phishing/malware sites and downloads
        // Notifications are the usual scam channel ("your PC is infected" pop-ups): refused without asking.
        // Camera, microphone, location... still ask.
        core.PermissionRequested += (_, e) =>
        {
            if (e.PermissionKind == CoreWebView2PermissionKind.Notifications) e.State = CoreWebView2PermissionState.Deny;
        };
        core.Settings.IsGeneralAutofillEnabled = false;
        // Balanced, not Strict: Strict blocked Google's own cross-site files (gstatic icons, profile photos) in Gmail,
        // since the list that ties a company's domains together arrives by background download, which is disabled.
        // Trackers are still cut by the hosts blocklist (Blocker).
        core.Profile.PreferredTrackingPreventionLevel = CoreWebView2TrackingPreventionLevel.Balanced;
        core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
        // Pages always think they are visible, so sites that pause video when you switch tabs keep playing.
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            Object.defineProperty(document, 'hidden', { get: () => false, configurable: true });
            Object.defineProperty(document, 'visibilityState', { get: () => 'visible', configurable: true });
            document.addEventListener('visibilitychange', e => e.stopImmediatePropagation(), true);
            window.addEventListener('blur', e => { if (e.target === window) e.stopImmediatePropagation(); }, true);
            """);
        // YouTube: ask for H.264 instead of VP9/AV1. Video is decoded in software (see Engine: the GPU decoder froze
        // the picture) and VP9/AV1 cost several times more CPU there. Limit: H.264 on YouTube tops out at 1080p.
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            if (/(^|\.)youtube\.com$/.test(location.hostname)) {
              const heavy = t => /vp0?9|av01/i.test(t || '');
              if (window.MediaSource) { const ok = MediaSource.isTypeSupported.bind(MediaSource); MediaSource.isTypeSupported = t => !heavy(t) && ok(t); }
              const can = HTMLMediaElement.prototype.canPlayType;
              HTMLMediaElement.prototype.canPlayType = function (t) { return heavy(t) ? '' : can.call(this, t); };
            }
            """);
        // Ads a site serves from its own domain, so the hosts list cannot catch them, hidden with CSS. Runs in every frame.
        // All sites: fake notification cards ("Don't miss your chance", "Are you 18+?") video hosts draw in source-less
        // frames inside a top-most fixed box. Per site: add a host and its selectors to `sites`.
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            addEventListener('DOMContentLoaded', () => {
              const sites = {
                'bing.com': 'li.b_ad, #b_wt_adepd, #b_pole:has(.b_PolePAContainer), #b_context li:has(.b_adPATitleBlock)',
              };
              let css = 'div[style*="2147483647"]:has(> iframe:not([src]))';
              const h = location.hostname;
              for (const d in sites) if (h === d || h.endsWith('.' + d)) css += ', ' + sites[d];
              const s = document.createElement('style');
              s.textContent = css + ' { display: none !important; }';
              (document.head || document.documentElement).appendChild(s);
            });
            """);
        // YouTube ads come from youtube.com itself, so the hosts list cannot catch them. Remove the ad fields from the
        // player data (page JSON, fetch replies, the inline ytInitialPlayerResponse), jump over any ad that still plays,
        // hide ad boxes. shortcut: selectors and field names break when YouTube renames them; update them then.
        if (!Blocker.Allowed.Contains("www.youtube.com"))
            await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            if (/(^|\.)youtube\.com$/.test(location.hostname)) {
              const keys = ['adPlacements', 'adSlots', 'playerAds', 'adBreakHeartbeatParams'];
              const prune = o => {
                if (o && typeof o === 'object') {
                  for (const k of keys) if (k in o) delete o[k];
                  if (o.playerResponse) prune(o.playerResponse);
                }
                return o;
              };
              const parse = JSON.parse;
              JSON.parse = function () { return prune(parse.apply(this, arguments)); };
              const json = Response.prototype.json;
              Response.prototype.json = function () { return json.call(this).then(prune); };
              let ipr;
              Object.defineProperty(window, 'ytInitialPlayerResponse', { configurable: true, get: () => ipr, set: v => { ipr = prune(v); } });
              setInterval(() => {
                const p = document.getElementById('movie_player');
                if (!p || !p.classList.contains('ad-showing')) return;
                const v = p.querySelector('video');
                if (v && isFinite(v.duration)) v.currentTime = v.duration;
                const skip = p.querySelector('.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern');
                if (skip) skip.click();
              }, 300);
              addEventListener('DOMContentLoaded', () => {
                const s = document.createElement('style');
                s.textContent = `#masthead-ad, #player-ads, ytd-ad-slot-renderer, ytd-in-feed-ad-layout-renderer,
                  ytd-banner-promo-renderer, ytd-statement-banner-renderer, ytd-promoted-sparkles-web-renderer,
                  ytd-promoted-video-renderer, ytd-display-ad-renderer, ytd-compact-promoted-video-renderer,
                  ytd-action-companion-ad-renderer, ytd-merch-shelf-renderer, .ytp-ad-overlay-container,
                  ytd-rich-item-renderer:has(ytd-ad-slot-renderer), ytd-reel-video-renderer:has(ytd-ad-slot-renderer),
                  ytd-engagement-panel-section-list-renderer[target-id="engagement-panel-ads"] { display: none !important; }`;
                document.head.appendChild(s);
              });
            }
            """);
        // Twitch: ads come inside the live video stream, so no request can be blocked. vaft (twitch-vaft.js) swaps in an
        // ad-free copy of the stream during ads. It is ~480 KB, so it is added only while the tab is on twitch.tv: the
        // first navigation there waits until the script is registered.
        string twitchScript = null;
        core.NavigationStarting += async (_, e) =>
        {
            var twitch = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Host == "twitch.tv" || u.Host.EndsWith(".twitch.tv"))
                && !Blocker.Allowed.Contains("www.twitch.tv");
            if (twitch == (twitchScript != null) || TwitchVaft is not { } js) return;
            if (!twitch) { core.RemoveScriptToExecuteOnDocumentCreated(twitchScript); twitchScript = null; return; }
            e.Cancel = true;
            twitchScript = await core.AddScriptToExecuteOnDocumentCreatedAsync(js);
            core.Navigate(e.Uri);
        };

        // Only where ads/trackers load. Not media, fetch or XHR: every intercepted request waits on the UI thread,
        // and intercepting video segments made YouTube freeze. Strict tracking prevention covers tracker XHRs.
        // Images, styles and fonts no longer: each checked request waits its turn on the UI thread, and a page has
        // hundreds of them. Ads come from scripts and frames (blocked here); tracker pixels from tracking prevention.
        foreach (var ctx in new[] { CoreWebView2WebResourceContext.Document, CoreWebView2WebResourceContext.Script,
                     CoreWebView2WebResourceContext.Ping })
            core.AddWebResourceRequestedFilter("*", ctx, CoreWebView2WebResourceRequestSourceKinds.Document);
        core.WebResourceRequested += (_, e) =>
        {
            if (Blocker.Allowed.Count > 0 && SiteHost(core.Source) is { } site && Blocker.Allowed.Contains(site)) return; // site exception
            if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var u) && Blocker.IsBlocked(u.Host))
            {
                e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
                CountBlocked();
            }
        };
        void CountBlocked() { t.Blocked++; if (W() is var w && w.Cur == t) w.ShowBlocked(); }
        core.NavigationStarting += (_, _) => { t.Blocked = 0; if (W() is var w && w.Cur == t) w.ShowBlocked(); };
        string lastLogged = null;
        core.DocumentTitleChanged += (_, _) =>
        {
            if (t.Pending != null) return; // unloaded tab keeps its old title
            t.Title = core.DocumentTitle.Length > 0 ? core.DocumentTitle : "Nueva pestaña";
            var w = W();
            w.strip.Invalidate();
            if (w.Cur == t) w.Text = t.Title;
            // title arrives after the URL, also for in-page navigation (YouTube etc.); log each URL once per tab
            if (!incognito && core.Source.StartsWith("http") && core.Source != lastLogged)
            {
                lastLogged = core.Source;
                History.Add(t.Title, core.Source);
            }
        };
        core.NavigationStarting += (_, _) => lastLogged = null; // a repeated visit to the same page counts again
        // HTTPS first: http:// pages open as https://; a site with no https falls back to http once, then is remembered.
        // Redirects are left alone (a site sending https back to http would loop).
        string upgraded = null;
        core.NavigationStarting += (_, e) =>
        {
            if (e.IsRedirected || HttpsUrl(e.Uri) is not { } https) return;
            e.Cancel = true;
            upgraded = Uri.TryCreate(https, UriKind.Absolute, out var u) ? u.Host : null;
            core.Navigate(https);
        };
        core.NavigationCompleted += (_, e) =>
        {
            var host = upgraded;
            upgraded = null;
            if (e.IsSuccess || host == null || !Uri.TryCreate(core.Source, UriKind.Absolute, out var u) || u.Host != host
                || e.WebErrorStatus is CoreWebView2WebErrorStatus.OperationCanceled) return;
            HttpOnly.Add(host); // no https here (connection/certificate error): load the http page
            core.Navigate("http://" + core.Source["https://".Length..]);
        };
        core.NavigationCompleted += (_, _) => { if (t.Volume != 100) ApplyVolume(t); }; // keep the boost after reloads
        // The page's process died (crash, out of memory): reload it once instead of leaving a blank tab.
        // Once only, so a page that always crashes does not loop.
        bool reloaded = false;
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited || reloaded) return;
            reloaded = true;
            core.Reload();
        };
        core.NavigationCompleted += (_, e) => { if (e.IsSuccess) reloaded = false; };
        t.View.KeyDown += (_, e) => { if (W().Shortcut(e.KeyData)) e.Handled = true; }; // keys pressed inside the page
        t.View.ZoomFactorChanged += (_, _) => { if (W().Cur == t) W().UpdateNav(); }; // Ctrl+wheel / Ctrl +/-: show the %
        core.SourceChanged += (_, _) =>
        {
            var w = W();
            if (w.Cur == t)
            {
                if (!w.address.Box.Focused) w.address.Box.Text = Display(core.Source); // never overwrite what the user is typing
                w.UpdateNav();
            }
            w.SaveSession(); // saved on every page change too, so a crash or power cut keeps the tabs
        };
        // Right-click on selected text: 'Buscar "…" en <buscador>' right after Copiar, opens in a new tab (like Chrome).
        core.ContextMenuRequested += (_, e) =>
        {
            var text = e.ContextMenuTarget.HasSelection ? e.ContextMenuTarget.SelectionText?.Trim() : null;
            if (string.IsNullOrEmpty(text)) return;
            var shown = text.Length > 30 ? text[..28] + "…" : text;
            var item = env.CreateContextMenuItem($"Buscar \"{shown.ReplaceLineEndings(" ")}\" en {Search.Name}", null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => W().BeginInvoke(() => _ = W().NewTab(Search.For(text)));
            var copy = e.MenuItems.Select((m, i) => (m, i)).FirstOrDefault(x => x.m.Name == "copy");
            e.MenuItems.Insert(copy.m != null ? copy.i + 1 : 0, item);
        };
        core.HistoryChanged += (_, _) => { if (W() is var w && w.Cur == t) w.UpdateNav(); };
        core.NewWindowRequested += (_, e) => // popups become tabs, ad popups are dropped
        {
            e.Handled = true;
            var page = core.Source;
            var allowed = SiteHost(page) is { } site && Blocker.Allowed.Contains(site);
            if (!allowed && Blocker.AdPopup(e.Uri, e.OriginalSourceFrameInfo?.Source, page)) { CountBlocked(); return; }
            nextFromPage = true; // NewTab reads it before its first await
            var d = e.GetDeferral();
            W().NewTab(e.Uri, popup: e).ContinueWith(_ => d.Complete(), TaskScheduler.FromCurrentSynchronizationContext());
        };
        // window.close() from the page (a sign-in popup that finished): close its tab
        core.WindowCloseRequested += (_, _) => W().BeginInvoke(() => { if (W().tabs.IndexOf(t) is var i and >= 0) W().CloseTab(i); });
        core.IsDocumentPlayingAudioChanged += (_, _) => { t.Audible = core.IsDocumentPlayingAudio; t.AudibleAt = DateTime.UtcNow; W().strip.Invalidate(); };
        core.IsMutedChanged += (_, _) => { t.Muted = core.IsMuted; W().strip.Invalidate(); };
        // Middle click / Ctrl+click on a link: like Chrome, open it in a tab behind the current one. The engine does not
        // say how a new window was asked for, so the page tells us (top frame only: frames cannot message the host).
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            if (window === top && window.chrome && chrome.webview) {
              const bg = e => {
                const a = e.target.closest && e.target.closest('a[href]');
                if (!a || !/^https?:/i.test(a.href)) return;
                e.preventDefault(); e.stopImmediatePropagation();
                chrome.webview.postMessage({ bgTab: a.href });
              };
              addEventListener('auxclick', e => { if (e.button === 1) bg(e); }, true);
              addEventListener('click', e => { if (e.button === 0 && (e.ctrlKey || e.metaKey)) bg(e); }, true);
            }
            """);
        // remembered zoom per site; applied when the tab moves to another site
        string zoomHost = null;
        core.SourceChanged += (_, _) =>
        {
            var h = SiteHost(core.Source);
            if (h == zoomHost) return;
            zoomHost = h;
            t.View.ZoomFactor = h != null && SiteZoom.TryGetValue(h, out var z) ? z : 1;
        };
        t.View.ZoomFactorChanged += (_, _) => { if (!incognito) RememberZoom(SiteHost(core.Source), t.View.ZoomFactor); };
        core.ContentLoading += (_, _) => t.Loaded = true;
        // A tab a page opened to start a download is closed once the download is under way: one that stayed blank, or
        // one whose download began within a minute (pages in between, e.g. Google Drive's "Descargar de todas formas").
        // A tab used longer than that is the user's page and stays.
        void CloseIfBlank(CoreWebView2DownloadOperation op = null)
        {
            if (t.FromPage && (!t.Loaded || DateTime.UtcNow - t.Opened < TimeSpan.FromMinutes(1)) && W() is var w && w.tabs.Count > 1 && w.tabs.IndexOf(t) is var i and >= 0) w.CloseTab(i, op);
        }
        core.DownloadStarting += (_, e) =>
        {
            var op = e.DownloadOperation;
            e.Handled = true; // no engine flyout: Viora shows its own notice (Ctrl+J still lists every download)
            void Started() => W().BeginInvoke(() => { if (!W().IsDisposed) W().ShowDownload(op); CloseIfBlank(op); });
            // The store's "Añadir a Chrome" button asks for a .crx the engine sends to an invalid host
            // ("download interrupted"); install it ourselves instead.
            var m = Regex.Match(e.DownloadOperation.Uri, "x=id%3D([a-p]{32})");
            // a download pointing at a store id only counts when the store page itself asked for it
            if (m.Success && !(Uri.TryCreate(core.Source, UriKind.Absolute, out var page) && page.Host == "chromewebstore.google.com"))
                m = Match.Empty;
            if (!m.Success)
            {
                if (!Risky(e.ResultFilePath)) { Started(); return; }
                // Programs and scripts run code on the PC: ask first, saying where the file comes from.
                var d = e.GetDeferral();
                var host = Uri.TryCreate(e.DownloadOperation.Uri, UriKind.Absolute, out var src) ? src.Host : "?";
                W().BeginInvoke(() =>
                {
                    e.Cancel = MessageBox.Show(W(), $"\"{Path.GetFileName(e.ResultFilePath)}\" es un programa o script de {host}.\n\n" +
                        "Puede dañar tu equipo si no confías en esa web. ¿Descargarlo?", "Viora: descarga peligrosa",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
                    d.Complete();
                    if (!e.Cancel) Started(); else CloseIfBlank();
                });
                return;
            }
            e.Cancel = true;
            var id = m.Groups[1].Value;
            var name = core.DocumentTitle.Replace(" - Chrome Web Store", "");
            W().BeginInvoke(() =>
            {
                if (MessageBox.Show(W(), $"¿Instalar la extensión \"{name}\"?\n\nPodrá leer y cambiar las páginas que su ficha indique.",
                        "Viora: extensiones", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    InstallExtension(core, id);
            });
        };
        core.FaviconChanged += async (_, _) =>
        {
            using var ms = new MemoryStream();
            using (var s = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png)) await s.CopyToAsync(ms);
            if (ms.Length == 0 || t.View.IsDisposed || t.Pending != null) return;
            try
            {
                ms.Position = 0;
                using var img = Image.FromStream(ms);
                var old = t.Icon;
                t.Icon = new Bitmap(img, S(16), S(16));
                old?.Dispose(); // pages swap icons often (notification counters); free the GDI handle
            }
            catch (ArgumentException) { return; } // not an image
            W().strip.Invalidate();
            if (incognito) return; // private window: nothing about visited sites goes to disk
            bool isNew = !File.Exists(Store.IconPath(core.Source));
            Store.SaveIcon(core.Source, ms.ToArray());
            if (isNew && bookmarks.Any(b => Store.IconPath(b.Url) == Store.IconPath(core.Source))) BuildBar();
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (e.WebMessageAsJson.StartsWith("{\"bgTab\""))
            {
                // any page can send this: only http(s), and at most one tab per 300 ms so a page cannot flood the strip
                string link;
                try { link = JsonDocument.Parse(e.WebMessageAsJson).RootElement.GetProperty("bgTab").GetString(); }
                catch (Exception x) when (x is JsonException or InvalidOperationException or KeyNotFoundException) { return; }
                if (DateTime.UtcNow - lastBackgroundTab < TimeSpan.FromMilliseconds(300) || SiteHost(link) == null) return;
                lastBackgroundTab = DateTime.UtcNow;
                _ = W().NewTab(link, background: true);
                return;
            }
            if (!Display(e.Source).Equals("")) return; // only our new-tab page may edit shortcuts
            var msg = JsonDocument.Parse(e.WebMessageAsJson).RootElement;
            if (msg.TryGetProperty("clearData", out var kinds))
            {
                var k = (CoreWebView2BrowsingDataKinds)0;
                foreach (var name in kinds.EnumerateArray().Select(x => x.GetString()))
                    k |= name switch
                    {
                        "history" => CoreWebView2BrowsingDataKinds.BrowsingHistory,
                        "sites" => CoreWebView2BrowsingDataKinds.AllSite, // cookies and site storage: signs you out
                        "cache" => CoreWebView2BrowsingDataKinds.DiskCache,
                        _ => 0,
                    };
                if (kinds.EnumerateArray().Any(x => x.GetString() == "history")) History.Clear();
                if (k != 0) _ = core.Profile.ClearBrowsingDataAsync(k).ContinueWith(task =>
                    core.ExecuteScriptAsync(task.IsFaulted ? "done('No se pudo borrar')" : "done('Listo')"), TaskScheduler.FromCurrentSynchronizationContext());
                return;
            }
            if (msg.TryGetProperty("engine", out var eng)) { Search.Set(eng.GetString()); return; }
            if (msg.TryGetProperty("defaultBrowser", out JsonElement _))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=NavegadorLigero") { UseShellExecute = true });
                return;
            }
            if (msg.TryGetProperty("clearHistory", out JsonElement _))
            {
                History.Clear();
                core.NavigateToString(HistoryHtml());
                return;
            }
            if (msg.TryGetProperty("add", out var a))
            {
                var link = ToUrl(a[1].GetString() ?? "");
                if (link.StartsWith("http://") || link.StartsWith("https://")) shortcuts.Add(new(a[0].GetString(), link));
            }
            else if (msg.TryGetProperty("del", out var d) && d.GetInt32() >= 0 && d.GetInt32() < shortcuts.Count)
                shortcuts.RemoveAt(d.GetInt32());
            Store.Save("accesos.json", shortcuts);
            core.NavigateToString(NewTabHtml());
        };

        if (t.Pending != null)
        {
            if (W().Cur == t) { core.Navigate(t.Pending); t.Pending = null; } // restored tab opened by a click
            return;
        }
        if (popup != null) popup.NewWindow = core; // the engine loads the popup's address itself
        else if (url == null) { core.NavigateToString(NewTabHtml()); if (Cur == t) address.Box.Focus(); }
        else core.Navigate(url);
    }

    void SelectTab(int i)
    {
        sel = i;
        var t = tabs[i];
        foreach (var x in tabs) x.View.Visible = x == t;
        strip.Sel = i;
        strip.Invalidate();
        Text = t.Title;
        address.Box.Text = t.Pending ?? Display(t.View.CoreWebView2?.Source);
        if (t.Pending != null && t.View.CoreWebView2 != null)
        {
            t.View.CoreWebView2.Navigate(t.Pending);
            t.Pending = null;
        }
        else if (t.Pending != null && !t.Started) _ = Start(t, null); // restored tab's first view; new tabs start in NewTab
        UpdateNav();
        if (t.View.CoreWebView2 != null) t.View.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        SaveSession(); // remembers which tab was open

        var prev = shown;
        shown = t;
        t.HiddenAt = DateTime.MaxValue;
        if (prev != null && prev != t && !prev.View.IsDisposed)
        {
            prev.HiddenAt = DateTime.UtcNow;
            Sleep(prev);
        }
    }

    // Tabs unseen for 5 min are unloaded (page freed, reloads on click), like Chrome's tab discarding.
    // Keeps RAM flat after hours of use with many tabs.
    // Under memory pressure (engine above 1 GB) the wait drops to 3 min, longest-hidden first.
    // Fixed, not a share of RAM: RAM/8 on a 32 GB PC meant 4 GB and the mode never kicked in.
    // The tab on screen and tabs playing sound are never touched.
    void UnloadIdleTabs()
    {
        if (env == null) return;
        const long limit = 1L << 30;
        var wait = EngineBytes(env) > limit ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(5);
        foreach (var t in tabs.OrderBy(x => x.HiddenAt))
        {
            var c = t.View.CoreWebView2;
            if (t == Cur || t.Pending != null || c == null || Listening(t)) continue;
            if (DateTime.UtcNow - t.HiddenAt < wait) continue;
            var url = Display(c.Source);
            if (url.Length == 0) continue; // new-tab / history pages are already tiny
            t.Pending = url;
            c.Resume();
            c.Navigate("about:blank");
        }
    }

    // The user hears this tab: sound now, or sound stopped under 3 min ago (gap between playlist videos). Muted or silent
    // videos do not count, so they are still unloaded.
    static bool Listening(Tab t) => t.View.CoreWebView2 is { } c && !c.IsMuted
        && (c.IsDocumentPlayingAudio || DateTime.UtcNow - t.AudibleAt < TimeSpan.FromMinutes(3) && t.AudibleAt != default);

    // Private memory of every engine process (shared by all windows).
    static long EngineBytes(CoreWebView2Environment env)
    {
        long sum = 0;
        foreach (var info in env.GetProcessInfos())
            try { using var p = System.Diagnostics.Process.GetProcessById(info.ProcessId); sum += p.PrivateMemorySize64; }
            catch (ArgumentException) { } // exited meanwhile
        return sum;
    }

    // Background tab: ask the engine to trim its memory. Not frozen (TrySuspend): that paused videos,
    // including muted ones the audio check could not see. Idle tabs are still unloaded after 5 min (UnloadIdleTabs).
    static void Sleep(Tab t)
    {
        if (Listening(t)) return; // trimming memory under playing audio is not worth a stutter
        if (t.View.CoreWebView2 is { } c) c.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
    }

    // keepFor: a download the tab started. Its engine must live until the file is saved (closing it left the download
    // stuck at 100 % as a .tmp), so the tab leaves the strip now and its hidden view is freed when the download ends.
    async void CloseTab(int i, CoreWebView2DownloadOperation keepFor = null)
    {
        if (tabs.Count == 1)
        {
            // last tab: show the new-tab page instead of closing the browser (the window ✕ still closes it)
            var only = tabs[0];
            if (only.Pending == null && Display(only.View.CoreWebView2?.Source) == "" && only.Title == "Nueva pestaña") return;
            await NewTab();
            i = tabs.IndexOf(only);
            if (i < 0) return;
        }
        var t = tabs[i];
        tabs.RemoveAt(i);
        if (shown == t) shown = null;
        void Free() { t.View.Dispose(); t.Icon?.Dispose(); }
        if (keepFor?.State == CoreWebView2DownloadState.InProgress)
        {
            t.View.Visible = false;
            keepFor.StateChanged += (_, _) => { if (keepFor.State != CoreWebView2DownloadState.InProgress && !t.View.IsDisposed) Free(); };
        }
        else Free();
        SelectTab(i < sel ? sel - 1 : Math.Min(sel, tabs.Count - 1));
        SaveSession();
    }

    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);

    // File types Windows runs as code when opened.
    static readonly HashSet<string> RiskyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".reg", ".cpl", ".jar", ".dll", ".iso", ".img", ".vhd", ".vhdx", ".application",
    };
    public static bool Risky(string file) => RiskyTypes.Contains(Path.GetExtension(file ?? ""));

    static DateTime lastBackgroundTab;

    // Host of a web page (null for our own pages), the key for per-site zoom and blocker exceptions.
    public static string SiteHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.Host.ToLowerInvariant() : null;

    static readonly string ZoomFile = Path.Combine(Store.Dir, "zoom.json");
    static Dictionary<string, double> siteZoom;
    static Dictionary<string, double> SiteZoom => siteZoom ??= LoadZoom();
    static Dictionary<string, double> LoadZoom()
    {
        try { return File.Exists(ZoomFile) ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(ZoomFile)) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
    static void RememberZoom(string host, double zoom)
    {
        if (host == null) return;
        bool reset = Math.Abs(zoom - 1) < 0.005;
        if (reset ? !SiteZoom.Remove(host) : SiteZoom.TryGetValue(host, out var old) && Math.Abs(old - zoom) < 0.005) return; // nothing changed
        if (!reset) SiteZoom[host] = zoom;
        Directory.CreateDirectory(Store.Dir);
        Store.WriteAtomic(ZoomFile, JsonSerializer.Serialize(SiteZoom));
    }

    // Notice at the top right of the page area from the moment a download starts: name and %, then "Descargado" with
    // "Mostrar en carpeta" (closes 8 s later). Several downloads stack downwards. A click on the text closes it.
    static readonly List<Toast> downloadToasts = new();
    void ShowDownload(CoreWebView2DownloadOperation op)
    {
        var name = Path.GetFileName(op.ResultFilePath);
        var f = new Toast { Size = new Size(S(380), S(44)) };
        var label = new Label { Dock = DockStyle.Fill, ForeColor = Theme.Text, Font = Theme.Ui, TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(S(10), 0, 0, 0), AutoEllipsis = true };
        var show = new Button { Text = "Mostrar en carpeta", Dock = DockStyle.Right, Width = S(140), FlatStyle = FlatStyle.Flat,
            ForeColor = Theme.Text, BackColor = Theme.Tab, Font = Theme.Ui, Visible = false };
        show.FlatAppearance.BorderSize = 0;
        show.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{op.ResultFilePath}\"");
            f.Close();
        };
        label.Click += (_, _) => f.Close();
        f.Controls.Add(label);
        f.Controls.Add(show);
        void Progress()
        {
            var total = (long?)op.TotalBytesToReceive ?? 0;
            label.Text = "\u2193  Descargando: " + name + (total > 0 ? $"  {op.BytesReceived * 100 / total} %" : $"  {op.BytesReceived / 1048576} MB");
        }
        var timer = new System.Windows.Forms.Timer { Interval = 8000 };
        timer.Tick += (_, _) => f.Close();
        void State()
        {
            if (f.IsDisposed || op.State == CoreWebView2DownloadState.InProgress) return;
            bool ok = op.State == CoreWebView2DownloadState.Completed;
            label.Text = (ok ? "\u2713  Descargado: " : "\u2715  Descarga interrumpida: ") + name;
            show.Visible = ok;
            timer.Start();
        }
        EventHandler<object> bytes = (_, _) => { if (!f.IsDisposed) Progress(); }, state = (_, _) => State();
        op.BytesReceivedChanged += bytes;
        op.StateChanged += state;
        f.FormClosed += (_, _) =>
        {
            timer.Dispose();
            op.BytesReceivedChanged -= bytes;
            op.StateChanged -= state;
            downloadToasts.Remove(f);
        };
        Progress();
        var r = content.RectangleToScreen(content.ClientRectangle);
        f.Location = new Point(r.Right - f.Width - S(16), r.Top + S(12) + downloadToasts.Count * (f.Height + S(8)));
        downloadToasts.Add(f);
        f.Show(this);
        State(); // a small file can finish before the notice exists
    }

    static readonly HashSet<string> HttpOnly = new(StringComparer.OrdinalIgnoreCase);

    // https:// version of an http:// address, or null: not http, a local name/IP, or a site known to lack https.
    public static string HttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "http" || HttpOnly.Contains(u.Host)) return null;
        if (u.HostNameType != UriHostNameType.Dns || !u.Host.Contains('.') || u.Host.EndsWith(".local") || u.Host.EndsWith(".localhost")) return null;
        return new UriBuilder(u) { Scheme = "https", Port = u.IsDefaultPort ? -1 : u.Port }.Uri.AbsoluteUri;
    }

    // Started in the constructor, so the engine boots while the window is built; one for all windows.
    static Task<CoreWebView2Environment> Engine() => sharedEnv ??= CoreWebView2Environment.CreateAsync(null, Store.Dir,
        new CoreWebView2EnvironmentOptions(
                // CalculateNativeWinOcclusion stops painting when other windows cover ours: video froze on a frame.
                "--disable-background-networking --disable-domain-reliability --no-pings --disable-breakpad " +
                // one --disable-features only (Chromium keeps the last one). Occlusion stopped painting covered windows;
                // the Background* features turn off a video's picture while it is hidden and it did not come back
                // (sound and time kept going on a frozen frame).
                "--disable-features=CalculateNativeWinOcclusion,BackgroundVideoTrackOptimization,BackgroundVideoPauseOptimization " +
                "--disable-background-media-suspend " +
                // hardware video overlays stuck after a monitor change: old frame/controls stayed under the new ones
                "--disable-direct-composition-video-overlays " +
                // GPU (D3D11) video decoding recycled frame buffers: the picture froze or jumped between old frames
                // while sound and time kept going. Software decoding costs some CPU but shows every frame.
                "--disable-accelerated-video-decode " +
                "--autoplay-policy=no-user-gesture-required" // a separated video keeps playing in its new window
                + (Program.Test != null ? " --remote-debugging-port=9333" : ""))
            { EnableTrackingPrevention = true, AreBrowserExtensionsEnabled = true });

    // New empty window, a little below-right of this one, on the same monitor.
    void OpenWindow(bool privateMode)
    {
        var r = WindowState == FormWindowState.Maximized ? RestoreBounds : Bounds;
        r.Offset(S(30), S(30));
        new Browser(null, FitInside(r, Screen.FromControl(this).WorkingArea), privateMode).Show();
    }

    async void OpenSettings()
    {
        await NewTab();
        Core?.NavigateToString(SettingsHtml());
    }

    Browser WindowAt(Point at) => Control.FromChildHandle(WindowFromPoint(at))?.FindForm() as Browser is { } b && b != this && b.incognito == incognito ? b : null;

    // Tab dropped outside the strip: onto another browser window joins it there, elsewhere it gets its own window.
    void Detach(int i, Point at) => MoveTab(i, WindowAt(at), at);

    // Small label next to the cursor while a tab is dragged out: says where it will land.
    DragMark dragMark;
    void ShowDragMark(int i, Point at)
    {
        if (i >= tabs.Count) return;
        var target = WindowAt(at);
        dragMark ??= new DragMark { Size = new Size(S(300), S(30)) };
        dragMark.Text = target != null ? "\u2B95  Juntar con: " + target.Text
            : tabs.Count > 1 ? "\u29C9  Ventana nueva: " + tabs[i].Title
            : "Es la única pestaña: suéltala sobre otra ventana";
        dragMark.Invalidate();
        dragMark.Location = new Point(at.X + S(14), at.Y + S(14));
        if (!dragMark.Visible) dragMark.Show();
    }

    // Moves tab i, live (video keeps playing), into `target`, or into a new window at screen point `at` when
    // target is null (e.g. video on one monitor, Facebook on the other). A window left without tabs closes.
    void MoveTab(int i, Browser target, Point at)
    {
        if (i < 0 || i >= tabs.Count || (target == null && tabs.Count < 2)) return; // a lone tab: nothing to separate
        if (target != null && target.IsDisposed) return;
        var t = tabs[i];
        var size = (WindowState == FormWindowState.Maximized ? RestoreBounds : Bounds).Size;
        bool last = tabs.Count == 1;
        Take(t);
        if (target != null) { target.Adopt(t); target.Activate(); }
        else new Browser(t, FitInside(new Rectangle(at.X - S(120), at.Y - S(16), size.Width, size.Height), Screen.FromPoint(at).WorkingArea), incognito).Show();
        if (last) Close();
    }

    // Detaches a tab's view from this window without disposing it.
    void Take(Tab t)
    {
        int i = tabs.IndexOf(t);
        tabs.RemoveAt(i);
        content.Controls.Remove(t.View);
        if (shown == t) shown = null;
        if (tabs.Count > 0) SelectTab(i < sel ? sel - 1 : Math.Min(sel, tabs.Count - 1));
        SaveSession();
    }

    void Adopt(Tab t)
    {
        content.Controls.Add(t.View);
        tabs.Add(t);
        SelectTab(tabs.Count - 1);
        SaveSession();
    }

    void UpdateNav()
    {
        back.Enabled = Core?.CanGoBack ?? false;
        forward.Enabled = Core?.CanGoForward ?? false;
        star.Glyph = bookmarks != null && bookmarks.Any(b => b.Url == Core?.Source) ? "\uE735" : "\uE734";
        star.Invalidate();
        var z = Cur?.View.ZoomFactor ?? 1;
        address.Zoom = Math.Abs(z - 1) < 0.005 ? null : $"{Math.Round(z * 100)} %";
        ShowBlocked();
    }

    // Green check in the address bar: shown when the blocker stopped something on this page, or on YouTube/Twitch
    // where scripts remove the ads without blocking a request. Hidden for sites in the exception list.
    void ShowBlocked()
    {
        var t = Cur;
        var site = SiteHost(Core?.Source);
        bool scripted = site != null && Blocker.ScriptedSites.Any(d => site == d || site.EndsWith("." + d));
        bool on = t != null && site != null && !Blocker.Allowed.Contains(site) && (t.Blocked > 0 || scripted);
        address.Blocked = !on ? null : t.Blocked > 0 ? t.Blocked.ToString() : "";
        address.BlockedTip = !on ? null : t.Blocked > 0
            ? $"Bloqueador de Viora activo: detuvo {t.Blocked} anuncios, rastreadores o ventanas emergentes en esta página"
            : "Bloqueador de Viora activo: quita los anuncios de este sitio";
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    static ContextMenuStrip DarkMenu()
    {
        var m = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkColors()), ForeColor = Theme.Text, ShowImageMargin = false };
        // A click inside the page goes to the engine's own window and never reaches WinForms, so the menu stayed open:
        // while it is open, any mouse button pressed outside it (or its submenus) closes it.
        var watch = new System.Windows.Forms.Timer { Interval = 50 };
        watch.Tick += (_, _) =>
        {
            if (!m.Visible) { watch.Stop(); return; }
            bool down = GetAsyncKeyState(0x01) < 0 || GetAsyncKeyState(0x02) < 0 || GetAsyncKeyState(0x04) < 0;
            if (down && !OverMenu(m, Cursor.Position)) m.Close();
        };
        m.Opened += (_, _) => watch.Start();
        m.Closed += (_, _) => watch.Stop();
        m.Disposed += (_, _) => watch.Dispose();
        return m;
    }

    static bool OverMenu(ToolStripDropDown d, Point p) =>
        d.Visible && (d.Bounds.Contains(p) || d.Items.OfType<ToolStripDropDownItem>().Any(i => i.HasDropDownItems && OverMenu(i.DropDown, p)));

    // After un-minimizing, a state change or a move to another monitor the page could stay frozen on one frame:
    // restore normal memory mode (minimize set Low and nothing reset it) and make the engine re-present its surface.
    FormWindowState lastState;
    Screen lastScreen;
    void Repaint()
    {
        if (Cur?.View is not { } v || v.CoreWebView2 is not { } c || WindowState == FormWindowState.Minimized) return;
        c.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        var screen = Screen.FromControl(this);
        if (WindowState == lastState && Equals(screen, lastScreen)) return;
        lastState = WindowState;
        lastScreen = screen;
        // the WinForms control keeps its controller private
        if (typeof(WebView2).GetField("_coreWebView2Controller", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(v) is CoreWebView2Controller ctl)
        {
            ctl.NotifyParentWindowPositionChanged(); // no hide/show toggle: it froze the video picture
        }
    }

    // ---- volume boost (what Volume Master does; extensions can't reach WebView2 pages as "tabs") ----
    void ShowVolume()
    {
        var t = Cur;
        if (t == null) return;
        var f = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Size = new Size(S(300), S(64)), BackColor = Theme.Frame, Owner = this, Padding = new Padding(S(10)),
        };
        var label = new Label { Dock = DockStyle.Right, Width = S(56), ForeColor = Theme.Text, Font = Theme.Big, TextAlign = ContentAlignment.MiddleRight, Text = t.Volume + " %" };
        var bar = new TrackBar { Dock = DockStyle.Fill, Minimum = 0, Maximum = 600, SmallChange = 10, LargeChange = 50, TickFrequency = 100, Value = t.Volume, BackColor = Theme.Frame };
        bar.ValueChanged += (_, _) => { t.Volume = bar.Value; label.Text = bar.Value + " %"; ApplyVolume(t); };
        f.Controls.Add(bar);
        f.Controls.Add(label);
        var corner = volumeButton.PointToScreen(new Point(volumeButton.Width, volumeButton.Height));
        f.Bounds = FitInside(new Rectangle(corner.X - f.Width, corner.Y, f.Width, f.Height), Screen.FromControl(this).WorkingArea);
        f.Deactivate += (_, _) => f.Close();
        f.Show();
        bar.Focus();
    }

    // Routes the page's <video>/<audio> through a Web Audio gain node; above 100 % it amplifies.
    // shortcut: media inside cross-origin iframes is not reached; cross-origin media without CORS would go silent,
    // so nothing is touched until the slider is moved.
    static void ApplyVolume(Tab t)
    {
        var core = t.View.CoreWebView2;
        if (core == null) return;
        var gain = (t.Volume / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _ = core.ExecuteScriptAsync($$"""
            (() => {
              const g = window.__nlVol ??= { ctx: new AudioContext(), nodes: new WeakMap() };
              g.value = {{gain}};
              for (const m of document.querySelectorAll('video, audio')) {
                if (!g.nodes.has(m)) {
                  const n = g.ctx.createGain();
                  g.ctx.createMediaElementSource(m).connect(n).connect(g.ctx.destination);
                  g.nodes.set(m, n);
                }
                g.nodes.get(m).gain.value = g.value;
              }
              g.ctx.resume();
            })();
            """);
    }

    // ---- extensions ----
    // WebView2 has no toolbar button or popup for extensions, so show the popup page in a small window under 🧩.
    async void OpenExtensionPopup(CoreWebView2BrowserExtension ext, string popup)
    {
        var f = new Form
        {
            Text = ext.Name, FormBorderStyle = FormBorderStyle.FixedToolWindow, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Size = new Size(S(400), S(560)), BackColor = Theme.Page, Owner = this,
        };
        var corner = extButton.PointToScreen(new Point(extButton.Width, extButton.Height));
        f.Bounds = FitInside(new Rectangle(corner.X - f.Width, corner.Y, f.Width, f.Height), Screen.FromControl(this).WorkingArea);
        var wv = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Page };
        f.Controls.Add(wv);
        f.Deactivate += (_, _) => f.Close(); // closes when you click elsewhere, like a real popup
        f.Show();
        await wv.EnsureCoreWebView2Async(env);
        if (!wv.IsDisposed) wv.CoreWebView2.Navigate($"chrome-extension://{ext.Id}/{popup.TrimStart('/')}");
    }

    async void InstallExtension(CoreWebView2 core, string id)
    {
        try { MessageBox.Show(this, $"Extensión instalada: {await Extensions.Install(core, id, env.BrowserVersionString.Split(' ')[0])}", "Extensiones"); }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or IOException or COMException or ArgumentException)
        { MessageBox.Show(this, "No se pudo instalar: " + e.Message, "Extensiones", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    async void ShowExtensions()
    {
        var core = Core;
        if (core == null) return;
        while (extMenu.Items.Count > 0) extMenu.Items[0].Dispose(); // Clear() alone leaks the old items
        var id = Extensions.StoreId(core.Source);
        if (id != null) extMenu.Items.Add("Instalar esta extensión", null, (_, _) => InstallExtension(core, id));
        else extMenu.Items.Add("Abrir la tienda de Chrome", null, (_, _) => core.Navigate("https://chromewebstore.google.com"));

        var installed = await core.Profile.GetBrowserExtensionsAsync();
        if (installed.Count > 0) extMenu.Items.Add(new ToolStripSeparator());
        foreach (var ext in installed)
        {
            var item = new ToolStripMenuItem(ext.Name + (ext.IsEnabled ? "" : " (desactivada)")) { ForeColor = Theme.Text };
            item.DropDown.Renderer = extMenu.Renderer;
            // 🧩 sits at the right edge: open submenus leftward so they never land on the next monitor
            item.DropDownDirection = ToolStripDropDownDirection.Left;
            var popup = Extensions.PopupPath(ext.Name);
            if (popup != null && ext.IsEnabled)
                item.DropDownItems.Add(new ToolStripMenuItem("Abrir panel", null, (_, _) => OpenExtensionPopup(ext, popup)) { ForeColor = Theme.Text });
            item.DropDownItems.Add(new ToolStripMenuItem(ext.IsEnabled ? "Desactivar" : "Activar", null, async (_, _) => await ext.EnableAsync(!ext.IsEnabled)) { ForeColor = Theme.Text });
            // shortcut: the unpacked folder stays in extensiones\ after removal; reinstalling overwrites it
            item.DropDownItems.Add(new ToolStripMenuItem("Quitar", null, async (_, _) => await ext.RemoveAsync()) { ForeColor = Theme.Text });
            extMenu.Items.Add(item);
        }
        extMenu.Show(extButton, new Point(extButton.Width - extMenu.Width, extButton.Height));
    }

    // ---- bookmarks & new tab page ----
    void ToggleBookmark()
    {
        var url = Core?.Source;
        if (string.IsNullOrEmpty(Display(url))) return;
        if (bookmarks.RemoveAll(b => b.Url == url) == 0) bookmarks.Add(new(Cur.Title, url));
        SaveBookmarks();
    }

    void SaveBookmarks()
    {
        Store.Save("marcadores.json", bookmarks);
        foreach (var b in Open) { b.BuildBar(); b.UpdateNav(); }
    }

    // Small dark dialog to add or edit a bookmark; both fields editable. null = cancelled.
    Link AskLink(string title, string name, string url)
    {
        using var f = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, ShowInTaskbar = false,
            BackColor = Theme.Frame, ForeColor = Theme.Text, Font = Theme.Ui, Size = new Size(S(440), S(196)),
        };
        f.Paint += (_, e) => { using var pen = new Pen(Theme.Field); e.Graphics.DrawRectangle(pen, 0, 0, f.Width - 1, f.Height - 1); };
        TextBox Field(string text, int y)
        {
            var t = new TextBox { Text = text, Location = new Point(S(16), y), Width = S(408), BackColor = Theme.Field, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle };
            f.Controls.Add(t);
            return t;
        }
        void Caption(string text, int y, Font font = null) =>
            f.Controls.Add(new Label { Text = text, Location = new Point(S(16), y), AutoSize = true, Font = font ?? Theme.Ui, ForeColor = font == null ? Theme.Dim : Theme.Text });
        Caption(title, S(12), Theme.Big);
        Caption("Nombre", S(44));
        var nameBox = Field(name, S(62));
        Caption("URL", S(94));
        var urlBox = Field(url, S(112));
        Button Btn(string text, int x, DialogResult r)
        {
            var b = new Button { Text = text, Location = new Point(x, S(152)), Size = new Size(S(96), S(30)), FlatStyle = FlatStyle.Flat, DialogResult = r,
                BackColor = r == DialogResult.OK ? Theme.Focus : Theme.Tab, ForeColor = r == DialogResult.OK ? Theme.Frame : Theme.Text };
            b.FlatAppearance.BorderSize = 0;
            f.Controls.Add(b);
            return b;
        }
        f.AcceptButton = Btn("Guardar", S(328), DialogResult.OK);
        f.CancelButton = Btn("Cancelar", S(224), DialogResult.Cancel);
        var area = Screen.FromControl(this).WorkingArea;
        f.Location = FitInside(new Rectangle(Left + (Width - f.Width) / 2, Top + S(90), f.Width, f.Height), area).Location;
        f.Shown += (_, _) => (url.Length > 0 ? nameBox : urlBox).Focus();
        if (f.ShowDialog(this) != DialogResult.OK || urlBox.Text.Trim().Length == 0) return null;
        var link = ToUrl(urlBox.Text.Trim());
        if (!link.StartsWith("http://") && !link.StartsWith("https://")) return null; // empty or not a web address
        var n = nameBox.Text.Trim();
        return new Link(n.Length > 0 ? n : Uri.TryCreate(link, UriKind.Absolute, out var u) ? u.Host : link, link);
    }

    void BuildBar()
    {
        bar.SuspendLayout();
        while (bar.Controls.Count > 0)
        {
            var old = bar.Controls[0];
            if (old is Button { Image: { } img } && img != globe) img.Dispose(); // Button.Dispose leaves its image alive
            old.Dispose();
        }
        foreach (var bm in bookmarks)
        {
            var b = new Button
            {
                Text = bm.Name.Length > 24 ? bm.Name[..22] + "…" : bm.Name,
                Image = Store.Icon(bm.Url, S(16)) ?? globe,
                TextImageRelation = TextImageRelation.ImageBeforeText,
                ImageAlign = ContentAlignment.MiddleLeft,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Theme.Text,
                Font = Theme.Ui,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                UseMnemonic = false,
                TabStop = false,
                Margin = new Padding(0, S(3), S(2), 0),
                Padding = new Padding(S(2), 0, S(2), 0),
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Theme.Tab;
            b.FlatAppearance.MouseDownBackColor = Theme.Field;
            var link = bm;
            Point down = Point.Empty;
            bool dragging = false;
            b.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { down = e.Location; dragging = false; } };
            b.MouseMove += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                var d = SystemInformation.DragSize;
                if (!dragging && Math.Abs(e.X - down.X) < d.Width && Math.Abs(e.Y - down.Y) < d.Height) return; // still a click
                dragging = true;
                // over another bookmark: take its place (button order mirrors the list)
                if (bar.GetChildAtPoint(bar.PointToClient(Cursor.Position)) is Button other && other != b)
                {
                    int to = bar.Controls.GetChildIndex(other);
                    bookmarks.Remove(link);
                    bookmarks.Insert(to, link);
                    bar.Controls.SetChildIndex(b, to);
                }
            };
            b.MouseUp += (_, e) =>
            {
                if (dragging) { dragging = false; Store.Save("marcadores.json", bookmarks); return; } // a drag, not a click
                if (e.Button == MouseButtons.Left) Core?.Navigate(link.Url);
                else if (e.Button == MouseButtons.Middle) _ = NewTab(link.Url);
                else if (e.Button == MouseButtons.Right) { menuLink = link; bookmarkMenu.Show(b, e.Location); }
            };
            bar.Controls.Add(b);
        }
        bar.ResumeLayout();
    }

    string NewTabHtml()
    {
        string Icon(Link s)
        {
            var p = Store.IconPath(s.Url);
            return p != null && File.Exists(p)
                ? $"<img src=\"data:image/png;base64,{Convert.ToBase64String(File.ReadAllBytes(p))}\">"
                : WebUtility.HtmlEncode(s.Name.Length > 0 ? s.Name[..1].ToUpper() : "?");
        }
        var tiles = string.Concat(shortcuts.Select((s, i) =>
            $"<a class=t href=\"{WebUtility.HtmlEncode(s.Url)}\" data-i={i}><div class=i>{Icon(s)}</div><span>{WebUtility.HtmlEncode(s.Name)}</span></a>"));
        return $$"""
            <!doctype html><html><head><meta charset=utf-8><title>Nueva pestaña</title><style>
            html,body{margin:0;height:100%;background:#272929;font:13px 'Segoe UI',sans-serif;color:#E3E3E3;user-select:none}
            body{display:flex;align-items:center;justify-content:center}
            .g{display:flex;gap:4px;flex-wrap:wrap;max-width:720px;justify-content:center}
            .t{width:112px;padding:14px 0 10px;border-radius:8px;display:flex;flex-direction:column;align-items:center;gap:12px;color:inherit;text-decoration:none;cursor:pointer}
            .t:hover{background:#343636}
            .i{width:46px;height:46px;border-radius:8px;background:#434659;display:flex;align-items:center;justify-content:center;font-size:18px}
            .i img{width:24px;height:24px}
            span{max-width:104px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            </style></head><body><div class=g>{{tiles}}<a class=t id=add><div class=i>+</div><span>Añadir acceso directo</span></a></div>
            <script>
            add.onclick = () => {
              const u = prompt('Dirección (URL) del acceso directo:'); if (!u) return;
              const n = prompt('Nombre:', u.replace(/^https?:\/\/(www\.)?/, '').split(/[/.]/)[0]); if (n) chrome.webview.postMessage({add: [n, u]});
            };
            document.querySelectorAll('[data-i]').forEach(a => a.oncontextmenu = e => {
              e.preventDefault(); if (confirm('¿Eliminar "' + a.innerText.trim() + '"?')) chrome.webview.postMessage({del: +a.dataset.i});
            });
            </script></body></html>
            """;
    }

    void Go(string url)
    {
        suggest.Visible = false;
        Core?.Navigate(url);
        Cur?.View.Focus();
    }

    void UpdateSuggestions()
    {
        var items = address.Box.Focused ? Suggestions.For(address.Box.Text, History.Visits) : new();
        suggest.Items = items;
        suggest.Typed = address.Box.Text.Trim();
        // a site matched by its name (Gmail for "gm") is preselected, since nothing was filled in the box
        suggest.Sel = items.Count > 0 && items[0].Kind == SugKind.Site
            && !Suggestions.Strip(items[0].Url).StartsWith(suggest.Typed, StringComparison.OrdinalIgnoreCase) ? 0 : -1;
        if (items.Count == 0) { suggest.Visible = false; return; }
        var p = PointToClient(address.PointToScreen(Point.Empty));
        suggest.Bounds = new Rectangle(p.X, p.Y + address.Height + S(2), address.Width, items.Count * suggest.RowH + S(8));
        suggest.Visible = true;
        suggest.BringToFront();
        suggest.Invalidate();
    }

    // Fill in the most visited matching site after the caret, selected, so Enter opens it and typing replaces it.
    void Autocomplete()
    {
        var box = address.Box;
        var typed = box.Text;
        if (noComplete || !box.Focused || box.SelectionStart != typed.Length) return;
        var c = Suggestions.Complete(typed, History.Visits);
        if (c == null) return;
        completing = true;
        box.Text = typed + c[typed.Length..];
        box.Select(typed.Length, c.Length - typed.Length);
        completing = false;
    }

    void RemoveSuggestion(Suggestion s)
    {
        Suggestions.Remove(s);
        UpdateSuggestions();
    }

    async void OpenHistory()
    {
        await NewTab();
        Core?.NavigateToString(HistoryHtml());
    }

    static string SettingsHtml() => SettingsPage.Replace("value=" + Search.Id + ">", "value=" + Search.Id + " checked>");

    const string SettingsPage = """
        <!doctype html><html><head><meta charset=utf-8><title>Configuración</title><style>
        html,body{margin:0;background:#272929;font:13px 'Segoe UI',sans-serif;color:#E3E3E3}
        main{max-width:640px;margin:0 auto;padding:24px 16px}
        h1{font-size:20px;font-weight:500;margin:0 0 20px}
        section{background:#303232;border-radius:12px;padding:16px 20px;margin-bottom:16px}
        h2{font-size:15px;font-weight:500;margin:0 0 4px}
        p{color:#9AA0A0;margin:0 0 12px}
        label{display:block;padding:4px 0}
        button{background:#434659;border:0;border-radius:16px;color:inherit;padding:8px 16px;font:inherit;cursor:pointer;margin-top:8px}
        button:hover{background:#525670}
        #ok{color:#9AA0A0;margin-left:12px}
        </style></head><body><main><h1>Configuración</h1>
        <section><h2>Eliminar datos de navegación</h2><p>Se borra todo, desde siempre.</p>
        <label><input type=checkbox id=history checked> Historial</label>
        <label><input type=checkbox id=cache checked> Archivos en caché</label>
        <label><input type=checkbox id=sites> Cookies y datos de sitios (cierra tus sesiones: Google, Facebook...)</label>
        <button id=clear>Borrar datos</button><span id=ok></span></section>
        <section><h2>Motor de búsqueda</h2><p>El que usa la barra de direcciones.</p>
        <label><input type=radio name=engine value=duckduckgo> DuckDuckGo</label>
        <label><input type=radio name=engine value=google> Google</label>
        <label><input type=radio name=engine value=bing> Bing</label></section>
        <section><h2>Navegador predeterminado</h2><p>Windows pide elegirlo en su Configuración.</p>
        <button id=def>Abrir aplicaciones predeterminadas</button></section>
        </main><script>
        const kinds = () => ['history', 'cache', 'sites'].filter(k => document.getElementById(k).checked);
        clear.onclick = () => {
          const k = kinds(); if (!k.length) return;
          if (k.includes('sites') && !confirm('Se cerrarán las sesiones de todas las webs. ¿Continuar?')) return;
          ok.textContent = 'Borrando...'; chrome.webview.postMessage({clearData: k});
        };
        function done(text) { ok.textContent = text; }
        def.onclick = () => chrome.webview.postMessage({defaultBrowser: 1});
        for (const r of document.getElementsByName('engine')) r.onchange = () => chrome.webview.postMessage({engine: r.value});
        </script></body></html>
        """;

    static string HistoryHtml()
    {
        // default encoder escapes < > & so the data cannot close the <script> tag
        var data = JsonSerializer.Serialize(History.Recent(5000));
        if (data.Length > 1_500_000) data = JsonSerializer.Serialize(History.Recent(1500)); // NavigateToString caps pages at 2 MB
        return $$"""
            <!doctype html><html><head><meta charset=utf-8><title>Historial</title><style>
            html,body{margin:0;background:#272929;font:13px 'Segoe UI',sans-serif;color:#E3E3E3}
            main{max-width:860px;margin:0 auto;padding:24px 16px}
            header{display:flex;gap:12px;align-items:center;margin-bottom:16px}
            h1{font-size:20px;font-weight:500;margin:0 auto 0 0}
            input{background:#3A3C3C;border:0;border-radius:16px;color:inherit;padding:8px 16px;width:320px;font:inherit;outline:none}
            input:focus{box-shadow:0 0 0 2px #BAC3FF}
            button{background:#343636;border:0;border-radius:16px;color:inherit;padding:8px 16px;font:inherit;cursor:pointer}
            button:hover{background:#434659}
            h2{font-size:13px;font-weight:600;color:#9AA0A0;margin:20px 0 6px}
            a{display:flex;gap:16px;padding:8px 12px;border-radius:8px;color:inherit;text-decoration:none}
            a:hover{background:#343636}
            .h{color:#9AA0A0;width:44px;flex:none}
            .t{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            .u{color:#9AA0A0;max-width:260px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            p{color:#9AA0A0}
            </style></head><body><main>
            <header><h1>Historial</h1><input id=q placeholder="Buscar en el historial" autofocus><button id=clr>Borrar historial</button></header>
            <div id=list></div></main>
            <script>
            const data = {{data}};
            const esc = s => s.replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
            function render() {
              const q = q_.value.toLowerCase(); let html = '', day = '';
              for (const v of data) {
                if (q && !(v.Title + ' ' + v.Url).toLowerCase().includes(q)) continue;
                const d = new Date(v.T), dd = d.toLocaleDateString('es', {weekday:'long', day:'numeric', month:'long', year:'numeric'});
                if (dd !== day) { html += '<h2>' + dd + '</h2>'; day = dd; }
                html += '<a href="' + esc(v.Url) + '"><span class=h>' + d.toLocaleTimeString('es', {hour:'2-digit', minute:'2-digit'}) +
                        '</span><span class=t>' + esc(v.Title) + '</span><span class=u>' + esc(new URL(v.Url).host) + '</span></a>';
              }
              list.innerHTML = html || '<p>' + (q ? 'Sin resultados.' : 'El historial está vacío.') + '</p>';
            }
            const q_ = document.getElementById('q');
            q_.oninput = render;
            clr.onclick = () => { if (confirm('¿Borrar todo el historial?')) chrome.webview.postMessage({clearHistory: 1}); };
            render();
            </script></body></html>
            """;
    }

    public static string Display(string source) =>
        source == null || source.StartsWith("about:") || source.StartsWith("data:") ? "" : source;

    public static string ToUrl(string t)
    {
        t = t.Trim();
        if (t.Contains("://")) return t;
        if (t.StartsWith("localhost")) return "http://" + t;
        if (!t.Contains(' ') && t.Contains('.')) return "https://" + t;
        return Search.For(t);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys k) => Shortcut(k) || base.ProcessCmdKey(ref msg, k);

    bool Shortcut(Keys k)
    {
        switch (k)
        {
            case Keys.Control | Keys.H: OpenHistory(); return true;
            case Keys.Control | Keys.T: _ = NewTab(); return true;
            case Keys.Control | Keys.N: OpenWindow(false); return true;
            case Keys.Control | Keys.Shift | Keys.N: OpenWindow(true); return true;
            case Keys.Control | Keys.J: Core?.OpenDefaultDownloadDialog(); return true;
            case Keys.Control | Keys.W: CloseTab(sel); return true;
            case Keys.Control | Keys.L: address.Box.Focus(); address.Box.SelectAll(); return true;
            case Keys.Control | Keys.D: ToggleBookmark(); return true;
            case Keys.Control | Keys.Tab: SelectTab((sel + 1) % tabs.Count); return true;
            case Keys.Control | Keys.Shift | Keys.Tab: SelectTab((sel + tabs.Count - 1) % tabs.Count); return true;
            case Keys.Alt | Keys.Left: Core?.GoBack(); return true;
            case Keys.Alt | Keys.Right: Core?.GoForward(); return true;
        }
        return false;
    }
}

// Registers the browser for http/https and .htm/.html in the current user's registry (no admin), the way Windows
// lists browsers in Settings > Apps > Default apps. Windows does not let apps make themselves the default:
// the user picks it there. Rewritten on every start so the paths follow the exe if it moves.
static class DefaultBrowser
{
    // internal key names keep the old name: renaming them would drop Windows' default-browser choice
    const string Name = "NavegadorLigero";

    public static void Register()
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        try
        {
            var hk = Microsoft.Win32.Registry.CurrentUser;
            foreach (var (progId, isUrl) in new[] { (Name + "URL", true), (Name + "HTML", false) })
            {
                using var k = hk.CreateSubKey($@"Software\Classes\{progId}");
                k.SetValue("", isUrl ? "Viora URL" : "Viora HTML");
                if (isUrl) k.SetValue("URL Protocol", "");
                using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", $"\"{exe}\",0");
                using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", $"\"{exe}\" \"%1\"");
            }
            var root = $@"Software\Clients\StartMenuInternet\{Name}";
            using (var k = hk.CreateSubKey(root)) k.SetValue("", "Viora");
            using (var k = hk.CreateSubKey(root + @"\DefaultIcon")) k.SetValue("", $"\"{exe}\",0");
            using (var k = hk.CreateSubKey(root + @"\shell\open\command")) k.SetValue("", $"\"{exe}\"");
            using (var k = hk.CreateSubKey(root + @"\Capabilities"))
            {
                k.SetValue("ApplicationName", "Viora");
                k.SetValue("ApplicationDescription", "Navegador ligero, rápido y privado");
                k.SetValue("ApplicationIcon", $"\"{exe}\",0");
            }
            using (var k = hk.CreateSubKey(root + @"\Capabilities\URLAssociations")) { k.SetValue("http", Name + "URL"); k.SetValue("https", Name + "URL"); }
            using (var k = hk.CreateSubKey(root + @"\Capabilities\FileAssociations")) { k.SetValue(".htm", Name + "HTML"); k.SetValue(".html", Name + "HTML"); }
            using (var k = hk.CreateSubKey(root + @"\Capabilities\StartMenu")) k.SetValue("StartMenuInternet", Name);
            using (var k = hk.CreateSubKey(@"Software\RegisteredApplications")) k.SetValue(Name, root + @"\Capabilities");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { } // locked-down PC: run unregistered
    }
}
