// Noticies per a la pantalla d'inici: titulars de fonts RSS/Atom (les que es triin a Configuracio).
// Si una adreca es una web i no un canal, es busca el canal a la mateixa pagina (<link rel="alternate">);
// si no n'hi ha, es fan servir les noticies d'aquell lloc de Google Noticies. C# 5.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public static class Noticies
{
    class Item { public string T, U, Font, Img; public DateTime Data; }
    static readonly object lk = new object();
    static List<Item> cau;
    static string cauClau = "";
    static DateTime cauHora = DateTime.MinValue;
    static readonly Dictionary<string, string> canalDe = new Dictionary<string, string>();   // web -> canal trobat
    static readonly Dictionary<string, string> ogImg = new Dictionary<string, string>();     // enllac -> imatge de la noticia

    // Les fonts de serie (es poden canviar a Configuracio)
    public static readonly string[][] Defecte = {
        new string[] { "DN Madeira", "https://www.dnoticias.pt/" },
        new string[] { "JM Madeira", "https://www.jm-madeira.pt/" },
        new string[] { "RTP Madeira", "https://madeira.rtp.pt/" },
        new string[] { "RTP Not\u00edcias", "https://www.rtp.pt/noticias/rss" },
        new string[] { "P\u00fablico", "https://feeds.feedburner.com/PublicoRSS" },
        new string[] { "Observador", "https://observador.pt/feed/" },
        new string[] { "VilaWeb", "https://www.vilaweb.cat/feed/" },
        new string[] { "3CatInfo", "https://www.3cat.cat/3catinfo/" },
        new string[] { "Ara", "https://www.ara.cat/rss/latest/" },
        new string[] { "BBC News", "https://feeds.bbci.co.uk/news/world/rss.xml" },
        new string[] { "Reuters", "https://news.google.com/rss/search?q=when:24h+site:reuters.com/world&ceid=US:en&hl=en-US&gl=US" }
    };

    static List<string[]> Fonts()
    {
        List<string[]> l = new List<string[]>();
        try
        {
            string f = Path.Combine(CasaServidor.DirDades, "ajustos.json");
            if (File.Exists(f))
            {
                Dictionary<string, object> a;
                lock (CasaServidor.DadesLock) a = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>;
                object v;
                if (a != null && a.TryGetValue("noticiesFonts", out v) && v is object[])
                {
                    foreach (object o in (object[])v)
                    {
                        Dictionary<string, object> d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        object on;
                        if (d.TryGetValue("on", out on) && on is bool && !(bool)on) continue;
                        string u = d.ContainsKey("u") ? Convert.ToString(d["u"]) : "";
                        if (u.StartsWith("http")) l.Add(new string[] { d.ContainsKey("nom") ? Convert.ToString(d["nom"]) : "", u });
                    }
                    return l;
                }
            }
        }
        catch { }
        l.AddRange(Defecte);
        return l;
    }

    public static void Api(Dictionary<string, string> q, HttpListenerContext ctx)
    {
        if (CasaServidor.Q(q, "defecte") == "1")
        {
            List<object> d0 = new List<object>();
            foreach (string[] f in Defecte) { Dictionary<string, object> x = new Dictionary<string, object>(); x["nom"] = f[0]; x["u"] = f[1]; x["on"] = true; d0.Add(x); }
            CasaServidor.Json(ctx.Response, d0);
            return;
        }
        List<string[]> fonts = Fonts();
        string clau = "";
        foreach (string[] f in fonts) clau += f[1] + "|";
        List<Item> l;
        lock (lk) l = cau != null && cauClau == clau && (DateTime.Now - cauHora).TotalMinutes < 15 && CasaServidor.Q(q, "forca") != "1" ? cau : null;
        if (l == null)
        {
            l = Recull(fonts);
            lock (lk) { cau = l; cauClau = clau; cauHora = DateTime.Now; }
        }
        List<object> r = new List<object>();
        foreach (Item it in l)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["t"] = it.T; d["u"] = it.U; d["font"] = it.Font; d["img"] = it.Img ?? "";
            d["data"] = it.Data == DateTime.MinValue ? 0 : (long)(it.Data.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            r.Add(d);
        }
        CasaServidor.Json(ctx.Response, r);
    }

    // Cada font en paral.lel; despres s'intercalen (la mes recent de cada font, despres la segona...), perque una font
    // que publica molt no tapi les altres
    static List<Item> Recull(List<string[]> fonts)
    {
        List<Item>[] per = new List<Item>[fonts.Count];
        List<Thread> fils = new List<Thread>();
        for (int i = 0; i < fonts.Count; i++)
        {
            int k = i;
            Thread t = new Thread(delegate () { try { per[k] = Font(fonts[k][0], fonts[k][1]); } catch (Exception e) { Console.WriteLine("  Noticies (" + fonts[k][0] + "): " + e.Message); } });
            t.IsBackground = true; t.Start(); fils.Add(t);
        }
        DateTime fi = DateTime.Now.AddSeconds(20);
        foreach (Thread t in fils) { int ms = (int)Math.Max(0, (fi - DateTime.Now).TotalMilliseconds); t.Join(ms); }
        List<Item> r = new List<Item>();
        HashSet<string> vistos = new HashSet<string>();
        DateTime vell = DateTime.Now.AddDays(-3);
        for (int fila = 0; fila < 10; fila++)
            for (int i = 0; i < per.Length; i++)
            {
                List<Item> l = per[i];
                if (l == null || fila >= l.Count) continue;
                Item it = l[fila];
                if (it.Data != DateTime.MinValue && it.Data < vell) continue;
                string c = it.T.ToLowerInvariant();
                if (vistos.Contains(c)) continue;
                vistos.Add(c); r.Add(it);
            }
        // la imatge de la noticia (og:image) per a les primeres que no en porten
        List<Item> sense = new List<Item>();
        foreach (Item it in r) if (string.IsNullOrEmpty(it.Img) && sense.Count < 16 && !it.U.Contains("news.google.com")) sense.Add(it);
        List<Thread> fi2 = new List<Thread>();
        foreach (Item it0 in sense)
        {
            Item it = it0;
            string ja;
            lock (lk) if (ogImg.TryGetValue(it.U, out ja)) { it.Img = ja; continue; }
            Thread t = new Thread(delegate () { string im = ""; try { im = OgImatge(it.U); } catch { } lock (lk) ogImg[it.U] = im; it.Img = im; });
            t.IsBackground = true; t.Start(); fi2.Add(t);
        }
        DateTime fi3 = DateTime.Now.AddSeconds(8);
        foreach (Thread t in fi2) t.Join((int)Math.Max(0, (fi3 - DateTime.Now).TotalMilliseconds));
        lock (lk) if (ogImg.Count > 3000) ogImg.Clear();
        return r;
    }

    static string Baixa(string url, int ms)
    {
        HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
        rq.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36 Hearth";
        rq.Accept = "application/rss+xml, application/atom+xml, application/xml, text/xml, text/html;q=0.8, */*;q=0.5";
        rq.Timeout = ms; rq.ReadWriteTimeout = ms;
        rq.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        using (HttpWebResponse rs = (HttpWebResponse)rq.GetResponse())
        using (Stream st = rs.GetResponseStream())
        using (MemoryStream m = new MemoryStream())
        {
            byte[] b = new byte[16384]; int n, total = 0;
            while ((n = st.Read(b, 0, b.Length)) > 0 && total < 4000000) { m.Write(b, 0, n); total += n; }
            byte[] tot = m.ToArray();
            // la codificacio: la de la capcalera, la de la declaracio XML o la de <meta charset>, o UTF-8
            string cs = rs.CharacterSet ?? "";
            string cap = Encoding.ASCII.GetString(tot, 0, Math.Min(tot.Length, 1500));
            Match mm = Regex.Match(cap, "encoding=[\"']([A-Za-z0-9_-]+)|charset=[\"']?([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
            if (mm.Success) cs = mm.Groups[1].Success && mm.Groups[1].Value != "" ? mm.Groups[1].Value : mm.Groups[2].Value;
            Encoding e = Encoding.UTF8;
            try { if (cs != "" && !cs.Equals("utf-8", StringComparison.OrdinalIgnoreCase)) e = Encoding.GetEncoding(cs); } catch { }
            return e.GetString(tot);
        }
    }

    static List<Item> Font(string nom, string url)
    {
        string canal;
        lock (lk) if (!canalDe.TryGetValue(url, out canal)) canal = url;
        string t = Baixa(canal, 12000);
        if (!EsCanal(t))
        {
            // una web: es busca el seu canal
            string trobat = null;
            foreach (Match m in Regex.Matches(t, "<link[^>]+>", RegexOptions.IgnoreCase))
            {
                string tag = m.Value;
                if (!Regex.IsMatch(tag, "application/(rss|atom)\\+xml", RegexOptions.IgnoreCase)) continue;
                Match h = Regex.Match(tag, "href=[\"']([^\"']+)", RegexOptions.IgnoreCase);
                if (h.Success) { trobat = new Uri(new Uri(canal), WebUtility.HtmlDecode(h.Groups[1].Value)).ToString(); break; }
            }
            string text = null;
            if (trobat != null) { try { text = Baixa(trobat, 12000); if (!EsCanal(text)) text = null; } catch { text = null; } }
            if (text == null)
            {
                // Google Noticies d'aquell lloc
                string host = new Uri(url).Host;
                if (host.StartsWith("www.")) host = host.Substring(4);
                string ll = host.EndsWith(".cat") ? "hl=ca&gl=ES&ceid=ES:ca" : host.EndsWith(".pt") ? "hl=pt-PT&gl=PT&ceid=PT:pt-150" : host.EndsWith(".es") ? "hl=es&gl=ES&ceid=ES:es" : "hl=en-GB&gl=GB&ceid=GB:en";
                trobat = "https://news.google.com/rss/search?q=when:2d+site:" + Uri.EscapeDataString(host) + "&" + ll;
                text = Baixa(trobat, 12000);
            }
            lock (lk) canalDe[url] = trobat;
            t = text;
        }
        return Llegeix(t, nom);
    }

    static bool EsCanal(string t)
    {
        string c = t.Length > 3000 ? t.Substring(0, 3000) : t;
        return Regex.IsMatch(c, "<(rss|feed|rdf:RDF)[\\s>]", RegexOptions.IgnoreCase);
    }

    // Lectura sense System.Xml: cada <item> (RSS) o <entry> (Atom) i les seves etiquetes
    static List<Item> Llegeix(string xml, string nom)
    {
        string font = nom;
        List<Item> l = new List<Item>();
        MatchCollection items = Regex.Matches(xml, "<item[\\s>][\\s\\S]*?</item>", RegexOptions.IgnoreCase);
        bool atom = items.Count == 0;
        if (atom) items = Regex.Matches(xml, "<entry[\\s>][\\s\\S]*?</entry>", RegexOptions.IgnoreCase);
        if (font == "")
        {
            int p0 = items.Count > 0 ? items[0].Index : xml.Length;
            font = Net(Etiqueta(xml.Substring(0, p0), "title"));
        }
        foreach (Match m in items)
        {
            string n = m.Value;
            Item it = new Item();
            it.Font = font;
            it.T = Net(Etiqueta(n, "title"));
            if (atom)
            {
                Match ln = Regex.Match(n, "<link[^>]*rel=[\"']alternate[\"'][^>]*>", RegexOptions.IgnoreCase);
                if (!ln.Success) ln = Regex.Match(n, "<link[^>]*>", RegexOptions.IgnoreCase);
                it.U = ln.Success ? WebUtility.HtmlDecode(Atribut(ln.Value, "href")) : "";
            }
            else it.U = WebUtility.HtmlDecode(Etiqueta(n, "link")).Trim();
            if (it.T == "" || !it.U.StartsWith("http")) continue;
            // Google Noticies: "Titular - Diari"
            if (it.U.Contains("news.google.com")) { string src = Net(Etiqueta(n, "source")); if (src != "" && it.T.EndsWith(" - " + src)) it.T = it.T.Substring(0, it.T.Length - src.Length - 3); }
            string data = Etiqueta(n, atom ? "updated" : "pubDate");
            if (data == "") data = Etiqueta(n, atom ? "published" : "dc:date");
            it.Data = Data(data);
            it.Img = Imatge(n);
            l.Add(it);
            if (l.Count >= 15) break;
        }
        l.Sort(delegate (Item x, Item y) { return y.Data.CompareTo(x.Data); });
        return l;
    }

    // El contingut d'una etiqueta (sense CDATA)
    static string Etiqueta(string x, string nom)
    {
        Match m = Regex.Match(x, "<" + Regex.Escape(nom) + "(\\s[^>]*)?>([\\s\\S]*?)</" + Regex.Escape(nom) + ">", RegexOptions.IgnoreCase);
        if (!m.Success) return "";
        string v = m.Groups[2].Value;
        Match c = Regex.Match(v, "^\\s*<!\\[CDATA\\[([\\s\\S]*?)\\]\\]>\\s*$");
        return c.Success ? c.Groups[1].Value : WebUtility.HtmlDecode(v);
    }
    static string Atribut(string tag, string nom)
    {
        Match m = Regex.Match(tag, "\\s" + nom + "=[\"']([^\"']*)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }
    static string Net(string s) { s = WebUtility.HtmlDecode(Regex.Replace(s ?? "", "<[^>]+>", "")); return Regex.Replace(s, "\\s+", " ").Trim(); }

    static string Imatge(string n)
    {
        foreach (Match m in Regex.Matches(n, "<(media:thumbnail|media:content|enclosure|link)\\s[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = m.Value, nom = m.Groups[1].Value.ToLowerInvariant();
            string tipus = Atribut(tag, "type"), medi = Atribut(tag, "medium");
            if (nom == "link" && !(Atribut(tag, "rel") == "enclosure" && tipus.StartsWith("image"))) continue;
            if (nom == "enclosure" && !tipus.StartsWith("image")) continue;
            if (nom == "media:content" && tipus != "" && !tipus.StartsWith("image") && medi != "image") continue;
            string u = WebUtility.HtmlDecode(Atribut(tag, "url") != "" ? Atribut(tag, "url") : Atribut(tag, "href"));
            if (u.StartsWith("http") && !Regex.IsMatch(u, "\\.(mp3|mp4|m4a)(\\?|$)", RegexOptions.IgnoreCase)) return u;
        }
        Match im = Regex.Match(WebUtility.HtmlDecode(n), "<img[^>]+src=[\"']([^\"']+)", RegexOptions.IgnoreCase);
        if (im.Success && im.Groups[1].Value.StartsWith("http")) return WebUtility.HtmlDecode(im.Groups[1].Value);
        return "";
    }

    static string OgImatge(string u)
    {
        string t = Baixa(u, 6000);
        int fi = t.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (fi > 0) t = t.Substring(0, fi);
        foreach (Match m in Regex.Matches(t, "<meta[^>]+>", RegexOptions.IgnoreCase))
        {
            if (!Regex.IsMatch(m.Value, "(property|name)=[\"'](og:image|twitter:image)[\"']", RegexOptions.IgnoreCase)) continue;
            Match c = Regex.Match(m.Value, "content=[\"']([^\"']+)", RegexOptions.IgnoreCase);
            if (c.Success) { string im = WebUtility.HtmlDecode(c.Groups[1].Value); if (im.StartsWith("//")) im = "https:" + im; if (im.StartsWith("http")) return im; }
        }
        return "";
    }

    static DateTime Data(string s)
    {
        s = (s ?? "").Trim();
        if (s == "") return DateTime.MinValue;
        DateTimeOffset o;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out o)) return o.LocalDateTime;
        // RFC 822 amb zona en lletres ("GMT", "WET", "EST") o sense dia de la setmana
        string n = Regex.Replace(s, "^[A-Za-z]{3},\\s*", "");
        Match z = Regex.Match(n, "\\s([A-Z]{2,4})$");
        int h = 0;
        if (z.Success)
        {
            switch (z.Groups[1].Value) { case "EST": h = -5; break; case "EDT": h = -4; break; case "CST": h = -6; break; case "CDT": h = -5; break; case "PST": h = -8; break; case "PDT": h = -7; break; case "CET": h = 1; break; case "CEST": h = 2; break; case "WEST": case "BST": h = 1; break; }
            n = n.Substring(0, z.Index);
        }
        DateTime d;
        string[] f = { "d MMM yyyy HH:mm:ss", "dd MMM yyyy HH:mm:ss", "d MMM yyyy HH:mm", "dd MMM yyyy HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss" };
        if (DateTime.TryParseExact(n.Trim(), f, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out d))
            return DateTime.SpecifyKind(d.AddHours(-h), DateTimeKind.Utc).ToLocalTime();
        return DateTime.MinValue;
    }
}
