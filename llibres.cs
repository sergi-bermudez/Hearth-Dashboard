// Biblioteca de llibres: indexa els de la carpeta (tambe si es una biblioteca del Calibre, sense necessitar-lo),
// n'agafa portada, resum, idioma i serie dels mateixos fitxers, completa el que falti a internet, els serveix per
// llegir i baixar, i recorda per on anava la lectura (una per a tota la casa). A la carpeta no hi escriu mai res. C# 5.
//   /api/llibres/...  l'app        /books  pagina lleugera sense JavaScript per a lectors de tinta (Kobo...)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public class FitxerLlibre { public string p, ext; public long m, t; }
public class Llibre
{
    public string id, sig, titol = "", serie = "", idioma = "", any = "", resum = "", isbn = "", editorial = "", portada = "", font = "nom";
    public double num, nota; public bool drm; public long t;
    public List<string> autors = new List<string>(), genere = new List<string>();
    public List<FitxerLlibre> fitxers = new List<FitxerLlibre>();
}

public static class Llibres
{
    static readonly string[] Ext = { ".epub", ".kepub", ".mobi", ".azw", ".azw3", ".prc", ".pdf", ".cbz", ".cbr", ".fb2" };
    static readonly object lk = new object();
    static Dictionary<string, Llibre> index;                          // id -> el que diuen els fitxers
    static Dictionary<string, Dictionary<string, object>> webs;       // id -> el que s'ha trobat a internet (o ha triat l'usuari)
    static Dictionary<string, Dictionary<string, object>> pos;        // id -> per on va la lectura
    static int indexant = 0, buscant = 0;
    static string estat = "";
    static DateTime darrer = DateTime.MinValue;

    static string Fitxer(string n) { return Path.Combine(CasaServidor.DirDades, "llibres-" + n + ".json"); }
    static string Cau(string sub) { string d = Path.Combine(Path.Combine(CasaServidor.DirDades, "llibres-cau"), sub); Directory.CreateDirectory(d); return d; }
    static string Arrel() { string a = CasaServidor.RutaArrel("llibres"); return a != null && Directory.Exists(a) ? a : null; }
    static long Ms(DateTime t) { return (long)(t.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
    static string S(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : ""; }
    static double D(Dictionary<string, object> d, string k) { double x; return double.TryParse(S(d, k), NumberStyles.Float, CultureInfo.InvariantCulture, out x) ? x : 0; }

    // ---------- Desar i carregar ----------
    static JavaScriptSerializer Js() { JavaScriptSerializer j = new JavaScriptSerializer(); j.MaxJsonLength = int.MaxValue; return j; }
    static T Llegeix<T>(string n) where T : new()
    {
        try { if (File.Exists(Fitxer(n))) { T r = Js().Deserialize<T>(File.ReadAllText(Fitxer(n), Encoding.UTF8)); if (r != null) return r; } } catch { }
        return new T();
    }
    static void Desa(string n, object o)
    {
        string f = Fitxer(n);
        try { File.WriteAllText(f + ".tmp", Js().Serialize(o), new UTF8Encoding(false)); if (File.Exists(f)) File.Delete(f); File.Move(f + ".tmp", f); } catch (Exception e) { Console.WriteLine("  Llibres: " + e.Message); }
    }
    static void Carrega()
    {
        if (index != null) return;
        webs = Llegeix<Dictionary<string, Dictionary<string, object>>>("web");
        pos = Llegeix<Dictionary<string, Dictionary<string, object>>>("pos");
        index = Llegeix<Dictionary<string, Llibre>>("index");
    }

    // ---------- Index ----------
    static string ExtDe(string f, out string nom)
    {
        nom = Path.GetFileName(f);
        if (nom.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase)) { nom = nom.Substring(0, nom.Length - 11); return "kepub"; }
        string e = Path.GetExtension(nom).ToLowerInvariant();
        nom = Path.GetFileNameWithoutExtension(nom);
        return Array.IndexOf(Ext, e) >= 0 ? e.Substring(1) : null;
    }
    static string Rel(string arrel, string full) { return full.Substring(arrel.TrimEnd('\\', '/').Length).TrimStart('\\', '/').Replace('\\', '/'); }

    // Els formats d'un mateix llibre van junts: tota la carpeta si es del Calibre, o els fitxers amb el mateix nom
    static List<Llibre> Troba(string arrel)
    {
        List<Llibre> r = new List<Llibre>();
        Stack<string> pila = new Stack<string>(); pila.Push(arrel);
        while (pila.Count > 0)
        {
            string d = pila.Pop(); string[] fs, ds;
            try { fs = Directory.GetFiles(d); ds = Directory.GetDirectories(d); } catch { continue; }
            foreach (string x in ds) { string n = Path.GetFileName(x); if (!n.StartsWith(".") && !n.StartsWith("$") && !n.StartsWith("@")) pila.Push(x); }
            bool calibre = File.Exists(Path.Combine(d, "metadata.opf"));
            Dictionary<string, Llibre> grups = new Dictionary<string, Llibre>(StringComparer.OrdinalIgnoreCase);
            Array.Sort(fs, StringComparer.OrdinalIgnoreCase);
            foreach (string f in fs)
            {
                string nom, e = ExtDe(f, out nom);
                if (e == null || nom.StartsWith(".") || nom.StartsWith("~")) continue;
                FileInfo fi = new FileInfo(f);
                if (fi.Length == 0) continue;
                string k = calibre ? "" : nom; Llibre l;
                if (!grups.TryGetValue(k, out l)) { l = new Llibre(); l.id = CasaServidor.Hash((Rel(arrel, d) + "|" + k).ToLowerInvariant()).Substring(0, 12); l.titol = nom; grups[k] = l; r.Add(l); }
                l.fitxers.Add(new FitxerLlibre { p = Rel(arrel, f), ext = e, m = fi.Length, t = fi.LastWriteTimeUtc.Ticks });
            }
            foreach (Llibre l in grups.Values)
            {
                StringBuilder sb = new StringBuilder("1");
                foreach (FitxerLlibre f in l.fitxers) sb.Append('|').Append(f.p).Append(f.m).Append('.').Append(f.t);
                if (calibre) sb.Append(File.GetLastWriteTimeUtc(Path.Combine(d, "metadata.opf")).Ticks);
                foreach (string c in new string[] { "cover.jpg", "cover.png" }) if (File.Exists(Path.Combine(d, c))) { sb.Append(c).Append(File.GetLastWriteTimeUtc(Path.Combine(d, c)).Ticks); break; }
                l.sig = CasaServidor.Hash(sb.ToString()).Substring(0, 10);
            }
        }
        return r;
    }

    static FitxerLlibre De(Llibre l, params string[] exts) { foreach (string e in exts) foreach (FitxerLlibre f in l.fitxers) if (f.ext == e) return f; return null; }
    static string Full(FitxerLlibre f) { return CasaServidor.Ruta("llibres", f.p); }

    // Llegeix les dades del llibre: primer metadata.opf del Calibre, despres el mateix fitxer, i si no el nom
    static void Dades(string arrel, Llibre l)
    {
        string dir = Path.GetDirectoryName(Full(l.fitxers[0])), nom = l.titol;
        l.titol = ""; long tmax = 0; foreach (FitxerLlibre f in l.fitxers) tmax = Math.Max(tmax, f.t);
        l.t = Ms(new DateTime(tmax, DateTimeKind.Utc));
        MetaLlibre m = null;
        string opf = Path.Combine(dir, "metadata.opf");
        if (File.Exists(opf)) try { m = Epub.Meta(Epub.Decodifica(File.ReadAllBytes(opf))); l.font = "calibre"; if (m.Uuid != "") l.id = CasaServidor.Hash("uuid|" + m.Uuid).Substring(0, 12); } catch { }
        foreach (string c in new string[] { "cover.jpg", "cover.png" }) if (l.portada == "" && l.font == "calibre" && File.Exists(Path.Combine(dir, c))) l.portada = "f:" + Rel(arrel, Path.Combine(dir, c));
        MetaLlibre dins = null;
        FitxerLlibre ep = De(l, "epub", "kepub"), mb = De(l, "azw3", "mobi", "azw", "prc"), cb = De(l, "cbz");
        try
        {
            if (ep != null) using (Epub e = new Epub(Full(ep)))
            {
                l.drm = e.TeDrm(); dins = Epub.Meta(e.Opf);
                if (l.portada == "") { string c = e.CamiPortada(dins); if (c != null && Epub.TipusImatge(c) != null) l.portada = "z:" + ep.p + "|" + c; }
            }
            else if (mb != null)
            {
                byte[] img; bool drm; dins = Mobi.Meta(Full(mb), out img, out drm); l.drm = drm;
                if (l.portada == "" && img != null) { File.WriteAllBytes(Path.Combine(Cau("portades"), l.id + ".img"), img); l.portada = "c:" + l.id + ".img"; }
            }
            else if (cb != null && l.portada == "") { List<string> p = Pagines(Full(cb)); if (p.Count > 0) l.portada = "z:" + cb.p + "|" + p[0]; }
        }
        catch (Exception e) { Console.WriteLine("  Llibre: " + l.fitxers[0].p + ": " + e.Message); }
        if (dins != null && dins.Titol != "" && dins.Titol.ToLowerInvariant() != "unknown" && l.font == "nom") l.font = "fitxer";
        List<string> temes = new List<string>();
        foreach (MetaLlibre x in new MetaLlibre[] { m, dins })
        {
            if (x == null) continue;
            if (l.titol == "" && x.Titol.ToLowerInvariant() != "unknown") l.titol = x.Titol;
            if (l.autors.Count == 0) foreach (string a in x.Autors) if (!Regex.IsMatch(a, "^(unknown|desconegut|desconocido|desconhecido|inconnu)$", RegexOptions.IgnoreCase)) l.autors.Add(a);
            if (l.serie == "" && x.Serie != "") { l.serie = x.Serie; l.num = x.Num; }
            if (l.idioma == "") l.idioma = x.Idioma; if (l.any == "") l.any = x.Any; if (l.resum == "") l.resum = x.Resum;
            if (l.isbn == "") l.isbn = x.Isbn; if (l.editorial == "") l.editorial = x.Editorial; if (l.nota == 0) l.nota = x.Nota;
            if (temes.Count == 0) temes = x.Temes;
            DateTime af; if (x == m && DateTime.TryParse(x.Afegit, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out af) && af.Year > 1980) l.t = Ms(af);
        }
        l.genere = Generes(temes, l.font == "calibre");
        if (l.titol == "")
        {
            string[] p = Regex.Split(Regex.Replace(nom.Replace('_', ' '), "\\s*[\\[(][^\\])]*[\\])]", "").Trim(), "\\s+-\\s+");
            l.titol = p[0].Trim() != "" ? p[0].Trim() : nom;
            if (p.Length > 1) l.autors.Add(Epub.NomAutor(p[p.Length - 1]));
        }
    }

    public static void Indexa()
    {
        if (Interlocked.CompareExchange(ref indexant, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string arrel = Arrel();
                lock (lk) { Carrega(); darrer = DateTime.Now; }
                if (arrel == null) { estat = ""; return; }
                Dictionary<string, Llibre> vells = new Dictionary<string, Llibre>(), nou = new Dictionary<string, Llibre>();
                lock (lk) foreach (Llibre l in index.Values) if (l.sig != null) vells[l.sig] = l;
                List<Llibre> tots = Troba(arrel); int n = 0, llegits = 0;
                foreach (Llibre l in tots)
                {
                    n++; Llibre v;
                    if (vells.TryGetValue(l.sig, out v)) { nou[v.id] = v; continue; }
                    try { Dades(arrel, l); } catch (Exception e) { Console.WriteLine("  Llibre: " + e.Message); if (l.titol == "") l.titol = Path.GetFileNameWithoutExtension(l.fitxers[0].p); }
                    if (nou.ContainsKey(l.id)) l.id = CasaServidor.Hash(l.id + l.fitxers[0].p).Substring(0, 12);
                    nou[l.id] = l; lock (lk) index[l.id] = l;
                    if (++llegits % 10 == 0) estat = "Mirant llibres: " + n + " de " + tots.Count;
                    if (llegits % 200 == 0) lock (lk) Desa("index", index);
                }
                lock (lk) { index = nou; darrer = DateTime.Now; Desa("index", nou); }
                estat = "";
            }
            catch (Exception e) { estat = "Error: " + e.Message; }
            finally { indexant = 0; }
            BuscaFitxes();
        });
    }

    // ---------- Generes: de les etiquetes lliures a una llista curta ----------
    static readonly string[][] Gen = {
        new string[] { "Ci\u00e8ncia-ficci\u00f3", "science.?fiction|ci[e\u00e8]n?cia.?fic|ficci[o\u00f3]n cient|sci-?fi|dystop|distop" }, new string[] { "Fantasia", "fantas" },
        new string[] { "Misteri", "myster|misteri|detective|polic|crim|noir|novela negra|novel\u00b7la negra" }, new string[] { "Thriller", "thriller|suspens" },
        new string[] { "Terror", "horror|terror" }, new string[] { "Rom\u00e0ntica", "romance|rom[a\u00e0]ntic|love stor" }, new string[] { "Aventures", "advent|aventur" },
        new string[] { "Hist\u00f2rica", "historical fiction|hist[o\u00f3\u00f2]ric" }, new string[] { "Infantil i juvenil", "juven|child|infantil|young adult|ya fiction" },
        new string[] { "C\u00f2mic", "comic|c[o\u00f2]mic|graphic novel|manga|bande dessin" }, new string[] { "Poesia", "poe[tms]" }, new string[] { "Teatre", "^drama$|theat|teatr|plays" },
        new string[] { "Biografia", "biogra|memoir|mem[o\u00f2]ri" }, new string[] { "Hist\u00f2ria", "^histor|^hist[o\u00f2]ria|world war" }, new string[] { "Ci\u00e8ncia", "^scien|^ci[e\u00e8]n|physics|mathem|biolog|neuro|medic" },
        new string[] { "Filosofia", "philos|filos" }, new string[] { "Psicologia", "psych|psico" }, new string[] { "Tecnologia", "comput|program|technol|tecnolog|inform[a\u00e0]t" },
        new string[] { "Viatges", "travel|viatg|viaje|viagen" }, new string[] { "Cuina", "cook|cuina|cocina|culin" }, new string[] { "Assaig", "essay|assaig|ensayo|ensaio|non-?fiction" },
        new string[] { "Novel\u00b7la", "fiction|novel|ficci|narrativ|roman\\b|literature" } };
    static List<string> Generes(List<string> temes, bool propies)
    {
        List<string> r = new List<string>();
        foreach (string t in temes)
        {
            bool fet = false;
            foreach (string[] g in Gen) if (Regex.IsMatch(t.Trim(), g[1], RegexOptions.IgnoreCase)) { if (!r.Contains(g[0])) r.Add(g[0]); fet = true; break; }
            // les etiquetes que l'usuari s'ha posat al Calibre es respecten
            if (!fet && propies && t.Length <= 25 && !r.Contains(t)) r.Add(t);
            if (r.Count >= 5) break;
        }
        if (r.Count > 1 && !propies) r.Remove("Novel\u00b7la");
        return r;
    }

    // ---------- Internet: Open Library (nota, any, portada) i Google Books (resum) ----------
    static string Net(string s)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char c in (s ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD)) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return Regex.Replace(sb.ToString(), "\\s+", " ").Trim();
    }
    static double Semblanca(string a, string b)
    {
        double millor = 0;
        foreach (string x in new string[] { a, a.Split(':')[0] }) foreach (string y in new string[] { b, b.Split(':')[0] })
        {
            HashSet<string> p = new HashSet<string>(Net(x).Split(' ')), q = new HashSet<string>(Net(y).Split(' ')); int n = 0;
            foreach (string w in p) if (w != "" && q.Contains(w)) n++;
            if (p.Count + q.Count > 0) millor = Math.Max(millor, 2.0 * n / (p.Count + q.Count));
        }
        return millor;
    }
    static double Punts(string titol, List<string> autors, Dictionary<string, object> o)
    {
        double t = Semblanca(titol, S(o, "titol")); if (autors.Count == 0) return t * 0.7;
        string cog = Net(autors[0]); cog = cog.Substring(cog.LastIndexOf(' ') + 1);
        return t * 0.6 + ((" " + Net(S(o, "autor")) + " ").Contains(" " + cog + " ") ? 0.4 : 0);
    }
    static string Unit(object v, string sep, int max)
    {
        System.Collections.IEnumerable a = v as object[]; if (a == null) return v as string ?? "";
        List<string> l = new List<string>(); foreach (object x in a) if (x != null && l.Count < max) l.Add(x.ToString());
        return string.Join(sep, l.ToArray());
    }
    static object K(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

    static void OpenLibrary(List<Dictionary<string, object>> l, string consulta, int max)
    {
        Dictionary<string, object> r = Media.JsonDe("https://openlibrary.org/search.json?" + consulta + "&limit=" + max + "&fields=key,title,author_name,first_publish_year,ratings_average,ratings_count,cover_i,subject,language", 12000) as Dictionary<string, object>;
        object[] docs = K(r, "docs") as object[]; if (docs == null) return;
        foreach (object x in docs)
        {
            Dictionary<string, object> d = x as Dictionary<string, object>, o = new Dictionary<string, object>(); if (d == null) continue;
            o["id"] = "ol:" + S(d, "key"); o["fontNom"] = "Open Library"; o["titol"] = S(d, "title"); o["autor"] = Unit(K(d, "author_name"), ", ", 3); o["any"] = S(d, "first_publish_year");
            if (D(d, "ratings_count") >= 1) { o["nota"] = Math.Round(D(d, "ratings_average"), 1); o["vots"] = D(d, "ratings_count"); }
            if (S(d, "cover_i") != "") o["portada"] = "https://covers.openlibrary.org/b/id/" + S(d, "cover_i") + "-L.jpg";
            o["temes"] = Unit(K(d, "subject"), "|", 25);
            l.Add(o);
        }
    }
    static void GoogleBooks(List<Dictionary<string, object>> l, string q, int max)
    {
        Dictionary<string, object> r = Media.JsonDe("https://www.googleapis.com/books/v1/volumes?q=" + Uri.EscapeDataString(q) + "&printType=books&maxResults=" + max, 12000) as Dictionary<string, object>;
        object[] docs = K(r, "items") as object[]; if (docs == null) return;
        foreach (object x in docs)
        {
            Dictionary<string, object> e = x as Dictionary<string, object>, d = K(e, "volumeInfo") as Dictionary<string, object>, o = new Dictionary<string, object>(); if (d == null) continue;
            o["id"] = "gb:" + S(e, "id"); o["fontNom"] = "Google Books"; o["titol"] = S(d, "title") + (S(d, "subtitle") != "" ? ": " + S(d, "subtitle") : ""); o["autor"] = Unit(K(d, "authors"), ", ", 3);
            o["any"] = Regex.Match(S(d, "publishedDate"), "^\\d{4}").Value; o["resum"] = Epub.TextResum(S(d, "description")); o["idioma"] = Epub.CodiIdioma(S(d, "language"));
            if (D(d, "ratingsCount") >= 1) { o["nota"] = D(d, "averageRating"); o["vots"] = D(d, "ratingsCount"); }
            string im = S(K(d, "imageLinks") as Dictionary<string, object>, "thumbnail");
            if (im != "") o["portada"] = im.Replace("http://", "https://").Replace("&edge=curl", "");
            o["temes"] = Unit(K(d, "categories"), "|", 10);
            l.Add(o);
        }
    }
    static Dictionary<string, object> Millor(Llibre b, List<Dictionary<string, object>> l, bool isbn)
    {
        Dictionary<string, object> m = null; double mp = 0;
        foreach (Dictionary<string, object> o in l)
        {
            double p = Punts(b.titol, b.autors, o); if (isbn) p = Math.Max(p, 0.8);
            if (S(o, "idioma") != "" && b.idioma != "") p += S(o, "idioma") == b.idioma ? 0.03 : -0.1;
            o["punts"] = p; if (p > mp) { mp = p; m = o; }
        }
        return mp >= 0.75 ? m : null;
    }
    static string Curt(string t) { return t.Split(':')[0].Trim(); }

    static Dictionary<string, object> BuscaUna(Llibre b, out bool error)
    {
        bool gerr = false; error = false; Dictionary<string, object> r = new Dictionary<string, object>(), o = null, g = null;
        List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
        string aut = b.autors.Count > 0 ? b.autors[0] : "";
        try
        {
            if (b.isbn != "") { OpenLibrary(l, "isbn=" + b.isbn, 1); o = Millor(b, l, true); }
            if (o == null) { l.Clear(); OpenLibrary(l, "title=" + Uri.EscapeDataString(Curt(b.titol)) + (aut != "" ? "&author=" + Uri.EscapeDataString(aut) : ""), 5); o = Millor(b, l, false); }
        }
        catch { error = true; }
        if (b.resum == "" || b.portada == "" && S(o, "portada") == "" || o == null || D(o, "nota") == 0)
        {
            l.Clear();
            try
            {
                if (b.isbn != "") { GoogleBooks(l, "isbn:" + b.isbn, 1); g = Millor(b, l, true); }
                if (g == null) { l.Clear(); GoogleBooks(l, "intitle:" + Curt(b.titol) + (aut != "" ? " inauthor:" + aut : ""), 8); g = Millor(b, l, false); }
            }
            catch { if (o == null) error = true; else gerr = true; }
        }
        if (o != null && b.resum == "" && S(g, "resum") == "") try { o["resum"] = ResumOL(S(o, "id")); } catch { }
        foreach (Dictionary<string, object> x in new Dictionary<string, object>[] { o, g })
            if (x != null) foreach (KeyValuePair<string, object> kv in x) if (S(r, kv.Key) == "" || S(r, kv.Key) == "0") r[kv.Key] = kv.Value;
        if (gerr) r["gerr"] = DateTime.Now.ToString("yyyyMMdd");   // Google ha dit prou: es torna a provar un altre dia
        return r;
    }
    static string ResumOL(string id)
    {
        if (!Regex.IsMatch(id, "^ol:/works/OL\\w+$")) return "";
        object v = K(Media.JsonDe("https://openlibrary.org" + id.Substring(3) + ".json", 12000) as Dictionary<string, object>, "description");
        Dictionary<string, object> d = v as Dictionary<string, object>;
        return Epub.TextResum(d != null ? S(d, "value") : v as string ?? "");
    }

    // Les fitxes d'abans de la 4.56 no porten quants vots te la nota: es tornen a buscar un cop (les triades a ma, no)
    static bool PerBuscar(string id) { Dictionary<string, object> w; return !webs.TryGetValue(id, out w) || S(w, "ok") != "1" && w.Count > 0 && (S(w, "v") != "2" || S(w, "gerr") != "" && S(w, "gerr") != DateTime.Now.ToString("yyyyMMdd")); }
    // Per ordenar per qualitat: una nota amb pocs vots s'acosta a la mitjana (un 5 d'una sola persona no passa davant d'un 4,3 de mil)
    static double Punt(Dictionary<string, object> e)
    {
        double n = D(e, "nota"), v = D(e, "vots"); if (n == 0) return 0;
        return e.ContainsKey("notaMeva") ? n : (n * Math.Max(1, v) + 3.6 * 10) / (Math.Max(1, v) + 10);
    }
    static void BuscaFitxes()
    {
        if (!Media.Internet() || Interlocked.CompareExchange(ref buscant, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                List<Llibre> falten = new List<Llibre>(); int n = 0, errors = 0;
                lock (lk) foreach (Llibre b in index.Values) if (PerBuscar(b.id) && (b.nota == 0 || b.resum == "" || b.portada == "" || b.any == "" || b.genere.Count == 0)) falten.Add(b);
                foreach (Llibre b in falten)
                {
                    estat = "Buscant fitxes: " + (++n) + " de " + falten.Count;
                    bool err; Dictionary<string, object> r = BuscaUna(b, out err);
                    // sense xarxa (o el lloc diu prou) no es dona per buscat: es torna a provar mes tard
                    if (err && r.Count == 0) { if (++errors >= 5) break; Thread.Sleep(5000); continue; }
                    errors = 0;
                    r["v"] = 2;
                    lock (lk)
                    {
                        if (PerBuscar(b.id))
                        {
                            // el que ja se sabia no es perd si ara no surt
                            Dictionary<string, object> vell; if (webs.TryGetValue(b.id, out vell)) foreach (KeyValuePair<string, object> kv in vell) if (kv.Key != "gerr" && kv.Key != "vots" && S(r, kv.Key) == "") r[kv.Key] = kv.Value;
                            webs[b.id] = r;
                        }
                    }
                    lock (lk) { if (n % 10 == 0) Desa("web", webs); }
                    Thread.Sleep(600);
                }
                lock (lk) Desa("web", webs);
            }
            catch { }
            finally { estat = ""; buscant = 0; }
        });
    }

    // ---------- El que es veu: el fitxer, completat (o corregit a ma) amb internet ----------
    static Dictionary<string, object> Element(Llibre b, bool tot)
    {
        Dictionary<string, object> w, e = new Dictionary<string, object>(); webs.TryGetValue(b.id, out w);
        bool ma = S(w, "ok") == "1";         // triada per l'usuari: mana per sobre del fitxer
        string aut = string.Join(", ", b.autors.ToArray());
        e["id"] = b.id; e["titol"] = ma || b.titol == "" ? S(w, "titol") : b.titol;
        e["autor"] = (ma || aut == "") && S(w, "autor") != "" ? S(w, "autor") : aut;
        e["any"] = (ma || b.any == "") && S(w, "any") != "" ? S(w, "any") : b.any;
        if (b.serie != "") { e["serie"] = b.serie; e["num"] = b.num; }
        string idm = b.idioma != "" ? b.idioma : ma ? S(w, "idioma") : ""; if (idm != "") e["idioma"] = idm;
        if (b.nota > 0) { e["nota"] = b.nota; e["notaMeva"] = true; } else if (D(w, "nota") > 0) { e["nota"] = D(w, "nota"); if (D(w, "vots") > 0) e["vots"] = D(w, "vots"); }
        if (e.ContainsKey("nota")) e["punt"] = Math.Round(Punt(e), 3);
        e["genere"] = b.genere.Count > 0 && !ma ? b.genere : Generes(new List<string>(S(w, "temes").Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries)), false);
        e["t"] = b.t; e["drm"] = b.drm;
        List<string> ex = new List<string>(); foreach (FitxerLlibre f in b.fitxers) if (!ex.Contains(f.ext)) ex.Add(f.ext);
        e["ext"] = ex; e["llegible"] = Llegible(b);
        string p = Portada(b, w); if (p != "") e["pv"] = CasaServidor.Hash(p + b.sig).Substring(0, 8);
        if (b.font == "nom" && !ma && S(w, "titol") == "") e["dubte"] = true;
        Dictionary<string, object> q; if (pos.TryGetValue(b.id, out q)) e["pos"] = q;
        if (tot)
        {
            e["resum"] = ma && S(w, "resum") != "" || b.resum == "" ? S(w, "resum") : b.resum;
            e["editorial"] = b.editorial; e["isbn"] = b.isbn; if (S(w, "fontNom") != "") e["fontNom"] = S(w, "fontNom"); if (ma) e["ok"] = true;
            List<object> fs = new List<object>();
            foreach (FitxerLlibre f in b.fitxers) fs.Add(CasaServidor.Dic("ext", f.ext, "m", f.m, "u", Adreca(b, f.ext), "nom", Path.GetFileName(f.p)));
            e["fitxers"] = fs;
            if (PotKepub(b)) e["kepub"] = Adreca(b, "kepub");
            if (De(b, "epub") == null && Convertible(b)) e["epub"] = Adreca(b, "epub");
        }
        return e;
    }
    static string Portada(Llibre b, Dictionary<string, object> w) { return S(w, "ok") == "1" && S(w, "portada") != "" ? S(w, "portada") : b.portada != "" ? b.portada : S(w, "portada"); }

    static string FitxerPortada(Llibre b)
    {
        Dictionary<string, object> w; lock (lk) webs.TryGetValue(b.id, out w);
        string p = Portada(b, w);
        if (p.StartsWith("f:")) return CasaServidor.Ruta("llibres", p.Substring(2));
        if (p.StartsWith("c:")) return Path.Combine(Cau("portades"), p.Substring(2));
        if (p.StartsWith("http")) return Media.ImatgeExterna(p, 10000);
        if (!p.StartsWith("z:")) return null;
        int i = p.IndexOf('|'); string dins = p.Substring(i + 1), f = Path.Combine(Cau("portades"), b.id + "-" + b.sig + Path.GetExtension(dins).ToLowerInvariant());
        if (File.Exists(f)) return f;
        using (ZipLlegeix z = new ZipLlegeix(CasaServidor.Ruta("llibres", p.Substring(2, i - 2))))
        {
            ZipEntrada e = z.Busca(dins); if (e == null) return null;
            string tmp = f + "." + Thread.CurrentThread.ManagedThreadId + ".tmp"; File.WriteAllBytes(tmp, z.Bytes(e));
            if (File.Exists(f)) File.Delete(tmp); else File.Move(tmp, f);
        }
        return f;
    }

    // ---------- Formats ----------
    static readonly object lkConv = new object();
    static readonly Dictionary<string, string> conv = new Dictionary<string, string>();       // conversions en marxa o fallades: "..." o l'error
    static string rutaConv; static DateTime mirat = DateTime.MinValue;

    // El convertidor del Calibre nomes si ja es al PC; Hearth no el necessita per als EPUB
    static string Convertidor()
    {
        if ((DateTime.Now - mirat).TotalMinutes < 5) return rutaConv;
        mirat = DateTime.Now; string r = null; List<string> l = new List<string>();
        foreach (Environment.SpecialFolder s in new Environment.SpecialFolder[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            foreach (string c in new string[] { "Calibre2", "Calibre" }) l.Add(Path.Combine(Path.Combine(Environment.GetFolderPath(s), c), "ebook-convert.exe"));
        l.Add("C:\\Program Files\\Calibre2\\ebook-convert.exe");
        foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) try { l.Add(Path.Combine(d.Trim(), "ebook-convert.exe")); } catch { }
        foreach (string f in l) if (File.Exists(f)) { r = f; break; }
        return rutaConv = r;
    }
    static bool Convertible(Llibre b) { return !b.drm && De(b, "azw3", "mobi", "azw", "prc", "fb2") != null && Convertidor() != null; }
    static bool PotKepub(Llibre b) { return !b.drm && (De(b, "epub", "kepub") != null || Convertible(b)); }
    static bool Llegible(Llibre b) { return !b.drm && (De(b, "epub", "kepub", "cbz") != null || Convertible(b)); }

    // L'EPUB del llibre: el que hi ha, o el convertit. null = s'esta convertint (es fa en segon pla)
    static string FitxerEpub(Llibre b, out string error)
    {
        error = null;
        FitxerLlibre f = De(b, "epub", "kepub"); if (f != null) return Full(f);
        string desti = Path.Combine(Cau("epub"), b.id + "-" + b.sig + ".epub"), clau = b.id + b.sig;
        if (File.Exists(desti)) { try { File.SetLastWriteTime(desti, DateTime.Now); } catch { } return desti; }
        string prog = Convertidor(), de = Full(De(b, "azw3", "mobi", "azw", "prc", "fb2"));
        lock (conv)
        {
            string c; if (conv.TryGetValue(clau, out c)) { if (c != "...") { error = c; conv.Remove(clau); } return null; }
            conv[clau] = "...";
        }
        ThreadPool.QueueUserWorkItem(delegate
        {
            string res = null, tmp = desti.Substring(0, desti.Length - 5) + ".tmp.epub";
            lock (lkConv) try
            {
                ProcessStartInfo si = new ProcessStartInfo(prog, "\"" + de + "\" \"" + tmp + "\"");
                si.UseShellExecute = false; si.CreateNoWindow = true; si.RedirectStandardOutput = true; si.RedirectStandardError = true;
                using (Process p = Process.Start(si))
                {
                    p.OutputDataReceived += delegate { }; p.ErrorDataReceived += delegate { }; p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    if (!p.WaitForExit(600000)) { try { p.Kill(); } catch { } throw new Exception("ha trigat massa"); }
                    if (p.ExitCode != 0 || !File.Exists(tmp)) throw new Exception("codi " + p.ExitCode);
                }
                File.Move(tmp, desti); Neteja("epub");
            }
            catch (Exception e) { res = "No s'ha pogut convertir: " + e.Message; try { File.Delete(tmp); } catch { } }
            lock (conv) { if (res == null) conv.Remove(clau); else conv[clau] = res; }
        });
        return null;
    }
    static readonly object lkKepub = new object();
    static string FitxerKepub(Llibre b, out string error)
    {
        error = null; FitxerLlibre k = De(b, "kepub"); if (k != null) return Full(k);
        string desti = Path.Combine(Cau("kepub"), b.id + "-" + b.sig + ".kepub.epub");
        lock (lkKepub)
        {
            if (File.Exists(desti)) { try { File.SetLastWriteTime(desti, DateTime.Now); } catch { } return desti; }
            string ep = FitxerEpub(b, out error); if (ep == null) return null;
            Epub.FesKepub(ep, desti); Neteja("kepub");
        }
        return desti;
    }
    // Les conversions es poden tornar a fer: com a molt 1 GB per tipus, i fora les mes velles
    static void Neteja(string sub)
    {
        try
        {
            List<FileInfo> l = new List<FileInfo>(new DirectoryInfo(Cau(sub)).GetFiles()); long tot = 0;
            l.Sort(delegate (FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
            for (int i = 0; i < l.Count; i++) { tot += l[i].Length; if (tot > 1073741824L && i > 0) try { l[i].Delete(); } catch { } }
        }
        catch { }
    }

    // Nom per baixar: sense accents ni signes, que hi ha navegadors de lectors que no els entenen (dins del llibre hi ha el titol bo)
    static string NomBaixada(Llibre b)
    {
        Dictionary<string, object> e; lock (lk) e = Element(b, false);
        string n = Regex.Replace(Regex.Replace(S(e, "titol").Normalize(NormalizationForm.FormD), "\\p{Mn}", ""), "[^A-Za-z0-9]+", " ").Trim(), a = Regex.Replace(Regex.Replace(S(e, "autor").Split(',')[0].Normalize(NormalizationForm.FormD), "\\p{Mn}", ""), "[^A-Za-z0-9]+", " ").Trim();
        if (n.Length > 60) n = n.Substring(0, 60).Trim(); if (a.Length > 40) a = a.Substring(0, 40).Trim();
        n = (n + (n != "" && a != "" ? " - " : "") + a).Trim();
        return (n == "" ? b.id : n).Replace(' ', '_');
    }
    static string Adreca(Llibre b, string ext) { return "/books/b/" + b.id + "/" + NomBaixada(b) + (ext == "kepub" ? ".kepub.epub" : "." + ext); }
    static string TipusLlibre(string ext)
    {
        switch (ext)
        {
            case "epub": case "kepub": return "application/epub+zip"; case "pdf": return "application/pdf"; case "mobi": case "prc": return "application/x-mobipocket-ebook";
            case "azw": case "azw3": return "application/vnd.amazon.ebook"; case "cbz": return "application/vnd.comicbook+zip"; case "cbr": return "application/vnd.comicbook-rar"; case "fb2": return "application/x-fictionbook+xml";
        }
        return "application/octet-stream";
    }

    static List<string> Pagines(string cbz)
    {
        List<string> l = new List<string>();
        using (ZipLlegeix z = new ZipLlegeix(cbz)) foreach (ZipEntrada e in z.Entrades) if (Epub.TipusImatge(e.Nom) != null && !e.Nom.Contains("__MACOSX")) l.Add(e.Nom);
        l.Sort(delegate (string a, string b) { return string.CompareOrdinal(Ordre(a), Ordre(b)); });
        return l;
    }
    static string Ordre(string s) { return Regex.Replace(s.ToLowerInvariant(), "\\d+", delegate (Match m) { return m.Value.PadLeft(8, '0'); }); }

    static Llibre Busca(string id) { Llibre b; lock (lk) { Carrega(); return index.TryGetValue(id ?? "", out b) ? b : null; } }

    // ---------- API ----------
    public static void Api(string nom, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        try
        {
            if (Arrel() == null) { CasaServidor.Error(res, 404, "Carpeta no trobada"); return; }
            if (index == null || (DateTime.Now - darrer).TotalMinutes > 20) Indexa();
            lock (lk) Carrega();
            if (nom == "llista")
            {
                RecordaLlengua(CasaServidor.Q(q, "l"), false);
                List<object> l = new List<object>();
                lock (lk) foreach (Llibre x in index.Values) l.Add(Element(x, false));
                CasaServidor.Json(res, CasaServidor.Dic("llibres", l, "estat", estat, "indexant", indexant == 1));
                return;
            }
            if (nom == "reindexa") { Indexa(); CasaServidor.Json(res, CasaServidor.Dic("ok", true)); return; }
            Llibre b = Busca(CasaServidor.Q(q, "id"));
            if (b == null) { CasaServidor.Error(res, 404, "No trobat"); return; }
            string err;
            switch (nom)
            {
                case "llibre": { Dictionary<string, object> e; lock (lk) e = Element(b, true); CasaServidor.Json(res, e); return; }
                case "portada":
                    {
                        string f = FitxerPortada(b); int m;
                        if (f == null || !File.Exists(f)) { CasaServidor.Error(res, 404, "Sense portada"); return; }
                        if (!int.TryParse(CasaServidor.Q(q, "m"), out m)) m = 400;
                        string mini = f.EndsWith(".webp") || f.EndsWith(".svg") ? null : CasaServidor.Miniatura(f, Math.Max(64, Math.Min(1600, m)), true);
                        CasaServidor.EnviarFitxer(ctx, mini ?? f); return;
                    }
                case "obre":
                    {
                        if (!Llegible(b)) { CasaServidor.Error(res, 415, "Aquest format no es pot llegir aqui"); return; }
                        List<object> caps = new List<object>(), toc = new List<object>();
                        FitxerLlibre cb = De(b, "epub", "kepub") == null ? De(b, "cbz") : null;
                        if (cb != null) foreach (string p in Pagines(Full(cb))) caps.Add(1);
                        else
                        {
                            string f = FitxerEpub(b, out err);
                            if (f == null) { if (err != null) CasaServidor.Error(res, 500, err); else CasaServidor.Json(res, CasaServidor.Dic("convertint", true)); return; }
                            using (Epub e = new Epub(f)) { foreach (Epub.Item i in e.Llom) caps.Add(e.Z.Busca(i.Cami).Mida); toc = e.Toc(); }
                        }
                        Dictionary<string, object> el, ps; lock (lk) { el = Element(b, false); pos.TryGetValue(b.id, out ps); }
                        CasaServidor.Json(res, CasaServidor.Dic("titol", el["titol"], "caps", caps, "toc", toc, "pos", ps, "imatges", cb != null));
                        return;
                    }
                case "cap":
                    {
                        int n; if (!int.TryParse(CasaServidor.Q(q, "n"), out n)) n = 0;
                        string rec = "/api/llibres/recurs?id=" + b.id + "&p=";
                        FitxerLlibre cb = De(b, "epub", "kepub") == null ? De(b, "cbz") : null;
                        if (cb != null)
                        {
                            List<string> p = Pagines(Full(cb)); if (n < 0 || n >= p.Count) { CasaServidor.Error(res, 404, "Capitol"); return; }
                            CasaServidor.Text(res, "<img alt=\"\" src=\"" + WebUtility.HtmlEncode(rec + Uri.EscapeDataString(p[n])) + "\">", "text/plain; charset=utf-8"); return;
                        }
                        string f = Llegible(b) ? FitxerEpub(b, out err) : null; if (f == null) { CasaServidor.Error(res, 409, "Encara no"); return; }
                        using (Epub e = new Epub(f))
                        {
                            if (n < 0 || n >= e.Llom.Count) { CasaServidor.Error(res, 404, "Capitol"); return; }
                            CasaServidor.Text(res, e.Capitol(n, rec), "text/plain; charset=utf-8");
                        }
                        return;
                    }
                case "recurs":
                    {
                        string p = CasaServidor.Q(q, "p"), ct = Epub.TipusImatge(p); FitxerLlibre cb = De(b, "epub", "kepub") == null ? De(b, "cbz") : null;
                        string f = cb != null ? Full(cb) : Llegible(b) ? FitxerEpub(b, out err) : null;
                        if (ct == null || f == null) { CasaServidor.Error(res, 404, "No trobat"); return; }
                        using (ZipLlegeix z = new ZipLlegeix(f))
                        {
                            ZipEntrada e = z.Busca(p); if (e == null) { CasaServidor.Error(res, 404, "No trobat"); return; }
                            byte[] d = z.Bytes(e); res.ContentType = ct; res.AddHeader("Cache-Control", "max-age=86400"); res.AddHeader("X-Content-Type-Options", "nosniff");
                            res.ContentLength64 = d.Length; res.OutputStream.Write(d, 0, d.Length);
                        }
                        return;
                    }
                case "pos":
                    {
                        if (ctx.Request.HttpMethod == "POST")
                        {
                            int c; double f, p;
                            lock (lk)
                            {
                                if (CasaServidor.Q(q, "treu") == "1") pos.Remove(b.id);
                                else if (int.TryParse(CasaServidor.Q(q, "c"), out c) && c >= 0 && double.TryParse(CasaServidor.Q(q, "f"), NumberStyles.Float, CultureInfo.InvariantCulture, out f) && double.TryParse(CasaServidor.Q(q, "pc"), NumberStyles.Float, CultureInfo.InvariantCulture, out p) && f >= 0 && f <= 1 && p >= 0 && p <= 1)
                                    pos[b.id] = CasaServidor.Dic("c", c, "f", f, "pc", p, "ts", Ms(DateTime.UtcNow));
                                else { CasaServidor.Error(res, 400, "Posicio"); return; }
                                Desa("pos", pos);
                            }
                        }
                        Dictionary<string, object> ps; lock (lk) pos.TryGetValue(b.id, out ps);
                        CasaServidor.Json(res, CasaServidor.Dic("pos", ps)); return;
                    }
                case "opcions":
                    {
                        List<Dictionary<string, object>> l = new List<Dictionary<string, object>>(); string t = CasaServidor.Q(q, "q").Trim(); int errors = 0;
                        string def = b.titol + (b.autors.Count > 0 ? " " + b.autors[0] : ""); if (t == "") t = def;
                        try { OpenLibrary(l, "q=" + Uri.EscapeDataString(t), 10); } catch { errors++; }
                        try { GoogleBooks(l, t, 12); } catch { errors++; }
                        foreach (Dictionary<string, object> o in l) { o["punts"] = Punts(b.titol, b.autors, o); lock (opcions) { if (opcions.Count > 500) opcions.Clear(); opcions[S(o, "id")] = o; } }
                        l.Sort(delegate (Dictionary<string, object> x, Dictionary<string, object> y) { return D(y, "punts").CompareTo(D(x, "punts")); });
                        CasaServidor.Json(res, CasaServidor.Dic("cerca", t, "fitxer", Path.GetFileName(b.fitxers[0].p), "opcions", l, "errors", errors)); return;
                    }
                case "tria":
                    {
                        string op = CasaServidor.Q(q, "op"); Dictionary<string, object> o = null, e;
                        if (op != "cap" && op != "actual") { lock (opcions) opcions.TryGetValue(op, out o); if (o == null) { CasaServidor.Error(res, 410, "Torna a buscar"); return; } }
                        if (o != null && S(o, "resum") == "") try { o["resum"] = ResumOL(op); } catch { }
                        lock (lk)
                        {
                            if (op == "cap") webs[b.id] = new Dictionary<string, object>();       // torna al que diu el fitxer
                            else if (op == "actual") { Dictionary<string, object> w = CasaServidor.Dic("titol", b.titol, "autor", string.Join(", ", b.autors.ToArray()), "ok", 1); webs[b.id] = w; }
                            else { Dictionary<string, object> w = new Dictionary<string, object>(o); w["ok"] = 1; webs[b.id] = w; }
                            Desa("web", webs); e = Element(b, true);
                        }
                        CasaServidor.Json(res, e); return;
                    }
            }
            CasaServidor.Error(res, 404, "API desconeguda");
        }
        catch (HttpListenerException) { throw; }
        catch (Exception e) { Console.WriteLine("  Llibres " + nom + ": " + e.Message); try { CasaServidor.Error(res, 500, e.Message); } catch { } }
    }
    static readonly Dictionary<string, Dictionary<string, object>> opcions = new Dictionary<string, Dictionary<string, object>>();

    // ---------- /books: per a lectors de tinta electronica. Sense JavaScript, sense flex ni grid, amb pagines curtes ----------
    static readonly Dictionary<string, string[]> TX = new Dictionary<string, string[]> {
        //                    ca               es              en              pt              fr
        { "llibres", new string[] { "Llibres", "Libros", "Books", "Livros", "Livres" } }, { "hint", new string[] { "T\u00edtol o autor", "T\u00edtulo o autor", "Title or author", "T\u00edtulo ou autor", "Titre ou auteur" } },
        { "cerca", new string[] { "Cerca", "Buscar", "Search", "Procurar", "Chercher" } }, { "recents", new string[] { "Recents", "Recientes", "Recent", "Recentes", "R\u00e9cents" } },
        { "autors", new string[] { "Autors", "Autores", "Authors", "Autores", "Auteurs" } }, { "series", new string[] { "S\u00e8ries", "Series", "Series", "S\u00e9ries", "S\u00e9ries" } },
        { "idiomes", new string[] { "Idioma", "Idioma", "Language", "Idioma", "Langue" } }, { "baixa", new string[] { "Baixa", "Bajar", "Get", "Baixar", "Obtenir" } },
        { "baixaK", new string[] { "Baixa al Kobo", "Descargar en el Kobo", "Download to Kobo", "Transferir para o Kobo", "T\u00e9l\u00e9charger sur la Kobo" } },
        { "baixaL", new string[] { "Baixa el llibre", "Descargar el libro", "Download the book", "Transferir o livro", "T\u00e9l\u00e9charger le livre" } },
        { "millors", new string[] { "Millors", "Mejores", "Best", "Melhores", "Meilleurs" } }, { "ordena", new string[] { "Ordena:", "Ordenar:", "Sort:", "Ordenar:", "Trier :" } }, { "otitol", new string[] { "T\u00edtol", "T\u00edtulo", "Title", "T\u00edtulo", "Titre" } },
        { "vots", new string[] { "{0} vots", "{0} votos", "{0} votes", "{0} votos", "{0} votes" } }, { "lletra", new string[] { "Mida", "Tama\u00f1o", "Size", "Tamanho", "Taille" } },
        { "tornar", new string[] { "Tornar", "Volver", "Back", "Voltar", "Retour" } }, { "seguent", new string[] { "Seg\u00fcent", "Siguiente", "Next", "Seguinte", "Suivant" } },
        { "anterior", new string[] { "Anterior", "Anterior", "Previous", "Anterior", "Pr\u00e9c\u00e9dent" } }, { "de", new string[] { "{0} de {1}", "{0} de {1}", "{0} of {1}", "{0} de {1}", "{0} sur {1}" } },
        { "idioma", new string[] { "Idioma", "Idioma", "Language", "Idioma", "Langue" } }, { "any", new string[] { "Any", "A\u00f1o", "Year", "Ano", "Ann\u00e9e" } }, { "nota", new string[] { "Nota", "Nota", "Rating", "Nota", "Note" } },
        { "serie", new string[] { "S\u00e8rie", "Serie", "Series", "S\u00e9rie", "S\u00e9rie" } }, { "original", new string[] { "{0} original", "{0} original", "Original {0}", "{0} original", "{0} original" } },
        { "mes", new string[] { "M\u00e9s d'aquest autor", "M\u00e1s de este autor", "More by this author", "Mais deste autor", "Du m\u00eame auteur" } },
        { "cap", new string[] { "No n'he trobat cap.", "No he encontrado ninguno.", "Nothing found.", "N\u00e3o encontrei nenhum.", "Aucun r\u00e9sultat." } },
        { "drm", new string[] { "Aquest llibre t\u00e9 DRM: es baixa tal com \u00e9s.", "Este libro tiene DRM: se descarga tal cual.", "This book has DRM: it downloads as is.", "Este livro tem DRM: \u00e9 transferido tal como est\u00e1.", "Ce livre a un DRM : il est t\u00e9l\u00e9charg\u00e9 tel quel." } },
        { "conv", new string[] { "S'est\u00e0 convertint el llibre\u2026 Aquesta p\u00e0gina s'actualitza sola.", "Convirtiendo el libro\u2026 Esta p\u00e1gina se actualiza sola.", "Converting the book\u2026 This page refreshes itself.", "A converter o livro\u2026 Esta p\u00e1gina atualiza-se sozinha.", "Conversion du livre\u2026 Cette page s'actualise toute seule." } },
        { "llest", new string[] { "Ja est\u00e0 convertit.", "Ya est\u00e1 convertido.", "Converted.", "J\u00e1 est\u00e1 convertido.", "Conversion termin\u00e9e." } },
        { "sense", new string[] { "Encara no hi ha cap carpeta de llibres. Tria-la a Hearth: Configuraci\u00f3 > Carpetes del PC.", "Todav\u00eda no hay carpeta de libros. El\u00edgela en Hearth: Configuraci\u00f3n > Carpetas del PC.", "There is no books folder yet. Choose it in Hearth: Settings > PC folders.", "Ainda n\u00e3o h\u00e1 pasta de livros. Escolha-a no Hearth: Defini\u00e7\u00f5es > Pastas do PC.", "Aucun dossier de livres pour l'instant. Choisissez-le dans Hearth : R\u00e9glages > Dossiers du PC." } } };
    static readonly string[] Lls = { "ca", "es", "en", "pt", "fr" };
    static readonly string[] LlsNom = { "Catal\u00e0", "Espa\u00f1ol", "English", "Portugu\u00eas", "Fran\u00e7ais" };
    static string llPag;
    static void RecordaLlengua(string l, bool forca)
    {
        if (Array.IndexOf(Lls, l) < 0) return;
        if (llPag == null) llPag = S(Llegeix<Dictionary<string, object>>("ajustos"), "llengua");
        if (llPag == l || llPag != "" && !forca) return;
        llPag = l; DesaAjust("llengua", l);
    }
    static void DesaAjust(string k, object v) { lock (lk) { Dictionary<string, object> a = Llegeix<Dictionary<string, object>>("ajustos"); a[k] = v; Desa("ajustos", a); } }
    // Mida de la lletra de /books, en % de l'amplada de la pantalla (A- i A+ a peu de pagina)
    static double mida = 0;
    static double Mida()
    {
        if (mida == 0) { mida = D(Llegeix<Dictionary<string, object>>("ajustos"), "mida"); if (mida < 2 || mida > 4) mida = 2.8; }
        return mida;
    }
    // Quantes files hi caben sense desplacar-se: la part util de la pantalla d'un Kobo fa unes 1,18 vegades l'amplada
    static int Files(double alt) { return Math.Max(3, (int)((118 / Mida() - 10.9) / alt)); }
    // La llengua triada a peu de pagina (o la de l'app); si no, la del navegador
    static int Llengua(HttpListenerContext ctx)
    {
        if (llPag == null) llPag = S(Llegeix<Dictionary<string, object>>("ajustos"), "llengua");
        string l = llPag; if (l == "") { l = ctx.Request.Headers["Accept-Language"] ?? ""; l = l.Length >= 2 ? l.Substring(0, 2).ToLowerInvariant() : ""; }
        int i = Array.IndexOf(Lls, l); return i < 0 ? 2 : i;
    }
    public static string NomIdioma(string c)
    {
        switch (c)
        {
            case "ca": return "Catal\u00e0"; case "es": return "Espa\u00f1ol"; case "en": return "English"; case "pt": return "Portugu\u00eas"; case "fr": return "Fran\u00e7ais"; case "de": return "Deutsch"; case "it": return "Italiano";
            case "gl": return "Galego"; case "eu": return "Euskara"; case "oc": return "Occitan"; case "nl": return "Nederlands"; case "la": return "Latina"; case "": case null: return "\u2013";
        }
        return c;
    }
    static string H(string s) { return WebUtility.HtmlEncode(s ?? ""); }
    static string U(string s) { return Uri.EscapeDataString(s ?? ""); }
    // El firmware 4 diu "Kobo Touch"; el 6, amb un navegador nou, nomes "eReader/"
    static bool EsKobo(string ua) { return ua.Contains("Kobo") || ua.Contains("eReader/"); }
    static bool EsLector(string ua) { return EsKobo(ua) || Regex.IsMatch(ua, "Kindle|tolino|PocketBook|Nook|BOOX", RegexOptions.IgnoreCase); }

    // Mides en vw (via rem): quadra a qualsevol pantalla, digui la resolucio que digui el lector
    const string Css = "*{-webkit-box-sizing:border-box;box-sizing:border-box}html{font-size:@vw}body{margin:0;padding:.8rem 1.1rem;background:#fff;color:#000;font-family:Georgia,serif;font-size:1rem;line-height:1.3}" +
        "a{color:#000;text-decoration:none}table{width:100%;border-collapse:collapse;table-layout:fixed}td{padding:0;vertical-align:middle}h1{font-size:1.6rem;line-height:1.15;margin:0}form{margin:0}" +
        ".q{width:100%;border:2px solid #000;border-radius:.3rem;padding:.55rem .6rem;font-family:Arial,sans-serif;font-size:1rem;background:#fff;color:#000;-webkit-appearance:none;margin:0}" +
        ".b{display:block;width:100%;text-align:center;border:2px solid #000;border-radius:.3rem;padding:.55rem .2rem;font-family:Arial,sans-serif;font-weight:bold;font-size:.95rem;line-height:1.3;background:#fff;color:#000;-webkit-appearance:none;margin:0;white-space:nowrap;overflow:hidden}" +
        ".p{background:#000;color:#fff}.tabs{margin:.7rem 0 .4rem}.tabs td{padding-right:.35rem}.r td{border-top:1px solid #000;height:4.95rem}.r .c{width:3rem;height:4.25rem}" +
        ".c{overflow:hidden;border:1px solid #000;background:#fff;text-align:center}.c img{display:block;width:100%;height:100%}.c b{display:block;padding:.3rem .15rem;font-size:.5rem;line-height:1.2}" +
        ".t{font-size:1.1rem;line-height:1.15;font-weight:bold;max-height:2.3em;overflow:hidden}.u{max-height:1.3em;overflow:hidden}.m{font-family:Arial,sans-serif;font-size:.82rem;line-height:1.3;margin-top:.1rem;max-height:1.3em;overflow:hidden}" +
        ".l td{border-top:1px solid #000;height:2.55rem}.l a{display:block;padding:.6rem 0;max-height:2.55rem;overflow:hidden}.n{text-align:right;font-family:Arial,sans-serif;width:4rem}.pg{border-top:2px solid #000}.pg td{padding-top:.6rem;text-align:center;font-family:Arial,sans-serif}" +
        ".peu{font-family:Arial,sans-serif;font-size:.8rem;text-align:center;margin-top:.7rem}.o{margin:.1rem 0 .4rem}.o td{height:1.9rem}.o .n{width:15rem;font-size:.95rem}.o a{text-decoration:underline;padding:.3rem 0}.o .u{font-size:1.1rem}.peu a{padding:.3rem .6rem;text-decoration:underline}";

    static string Coberta(Dictionary<string, object> e, int m, string estil)
    {
        object pv; e.TryGetValue("pv", out pv);
        return "<div class=\"c\"" + (estil != "" ? " style=\"" + estil + "\"" : "") + ">" + (pv != null ? "<img alt=\"\" src=\"/api/llibres/portada?id=" + e["id"] + "&amp;m=" + m + "&amp;v=" + pv + "\">" : "<b>" + H(S(e, "titol")) + "</b>") + "</div>";
    }
    static void Pagina(HttpListenerContext ctx, int ll, string titol, string cos, string cap)
    {
        CasaServidor.Text(ctx.Response, "<!DOCTYPE html>\n<html lang=\"" + Lls[ll] + "\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>" + H(titol) + "</title>" + cap + "<style>" + Css.Replace("@", Mida().ToString("0.0#", CultureInfo.InvariantCulture)) + "</style></head><body>" + cos + "</body></html>", "text/html; charset=utf-8");
    }
    // Quin format conve a aquest lector i com se'n diu
    static string FormatPer(Llibre b, string ua)
    {
        if (EsKobo(ua) && PotKepub(b)) return "kepub";
        if (ua.Contains("Kindle") && De(b, "azw3", "mobi", "azw", "prc") != null) return De(b, "azw3", "mobi", "azw", "prc").ext;
        if (De(b, "epub") == null && Convertible(b)) return "epub";
        FitxerLlibre f = De(b, "epub", "kepub", "pdf", "azw3", "mobi", "azw", "prc", "fb2", "cbz", "cbr"); return f.ext;
    }

    public static void Books(string cami, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        string ua = ctx.Request.UserAgent ?? ""; HttpListenerResponse res = ctx.Response;
        cami = cami.Substring(6).Trim('/');
        // Els aparells amb un navegador normal van a l'app; la pagina lleugera la poden demanar amb /books?v=recents
        if (cami == "" && q.Count == 0 && !EsLector(ua)) { res.StatusCode = 302; res.AddHeader("Location", "/#llibres"); res.ContentLength64 = 0; return; }
        if (CasaServidor.Q(q, "l") != "") RecordaLlengua(CasaServidor.Q(q, "l"), true);
        string canvi = CasaServidor.Q(q, "z"); if (canvi == "mes" || canvi == "menys") { mida = Math.Max(2.2, Math.Min(4, Math.Round(Mida() + (canvi == "mes" ? 0.3 : -0.3), 1))); DesaAjust("mida", mida); }
        int ll = Llengua(ctx); Func<string, string> t = delegate (string k) { return TX[k][ll]; };
        if (cami.StartsWith("prova")) { Prova(cami, ctx); return; }
        if (Arrel() == null) { Pagina(ctx, ll, t("llibres"), "<h1>" + t("llibres") + "</h1><p>" + H(t("sense")) + "</p>", ""); return; }
        if (index == null || (DateTime.Now - darrer).TotalMinutes > 20) Indexa();
        string[] p = cami.Split('/');
        if (p[0] == "b" && p.Length >= 2)
        {
            Llibre b = Busca(p[1]);
            if (b == null) { res.StatusCode = 404; Pagina(ctx, ll, "404", "<p>" + H(t("cap")) + "</p><a class=\"b\" href=\"/books?v=recents\">" + H(t("tornar")) + "</a>", ""); return; }
            if (p.Length == 2) FitxaBooks(b, ua, ll, t, ctx); else Baixa(b, p[2], ll, t, ctx);
            return;
        }
        if (cami != "") { CasaServidor.Error(res, 404, "No trobat"); return; }
        LlistaBooks(q, ll, t, ctx);
    }

    // Prova d'audio per a lectors amb Bluetooth: sap el navegador fer sonar un MP3, o baixar-lo empaquetat (.mp3z) per al reproductor del Kobo?
    static void Prova(string cami, HttpListenerContext ctx)
    {
        string mp3 = Path.Combine(CasaServidor.DirWww, "prova.mp3");
        if (cami.EndsWith(".mp3z"))
        {
            string f = Path.Combine(Cau("prova"), "Prova_Hearth.mp3z");
            if (!File.Exists(f)) using (ZipEscriu z = new ZipEscriu(f)) { byte[] b = File.ReadAllBytes(mp3); z.Afegeix("01 Prova.mp3", b, false); z.Afegeix("02 Prova.mp3", b, false); z.Tanca(); }
            ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"Prova_Hearth.mp3z\"");
            CasaServidor.EnviarFitxer(ctx, f, "no-cache", "application/octet-stream"); return;
        }
        if (cami.EndsWith(".mp3")) { ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"Prova_Hearth.mp3\""); CasaServidor.EnviarFitxer(ctx, mp3, "no-cache"); return; }
        Pagina(ctx, 0, "Prova", "<table><tr><td style=\"width:8rem\"><a class=\"b\" href=\"/books?v=recents\">Tornar</a></td><td></td></tr></table><h1 style=\"margin:1rem 0 .4rem\">Prova d'\u00e0udio</h1><p>Connecta abans uns auriculars Bluetooth. Toca cada bot\u00f3 i mira qu\u00e8 passa.</p>" +
            "<p><a class=\"b p\" href=\"#\" onclick=\"var a=document.getElementById('a'),r=document.getElementById('r');try{a.play();r.innerHTML='He dit que soni: sents dos tons?'}catch(e){r.innerHTML='Aquest navegador no fa sonar MP3.'}return false\">1. Fes sonar un MP3 aqu\u00ed</a></p><p id=\"r\"></p>" +
            "<p><a class=\"b p\" href=\"/books/prova/Prova_Hearth.mp3z\">2. Baixa un .mp3z</a></p><p><a class=\"b p\" href=\"/books/prova/Prova_Hearth.mp3\">3. Baixa un .mp3</a></p>" +
            "<p>Si el 2 o el 3 es baixen, busca \u00abProva_Hearth\u00bb a Els meus llibres i obre'l.</p><p class=\"m\" id=\"i\" style=\"max-height:none\"></p><audio id=\"a\" src=\"/prova.mp3\" preload=\"none\"></audio>" +
            "<script>var a=document.getElementById('a');document.getElementById('i').innerHTML='Pantalla: '+window.innerWidth+' x '+window.innerHeight+' (x'+(window.devicePixelRatio||1)+'). MP3: '+(a&&a.canPlayType?(a.canPlayType('audio/mpeg')||'no'):'sense audio')</script>", "");
    }

    static void Baixa(Llibre b, string nom, int ll, Func<string, string> t, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response; string n, ext = ExtDe(nom, out n), err = null, f = null;
        if (ext == "kepub") { if (PotKepub(b)) f = FitxerKepub(b, out err); }
        else if (ext == "epub" && De(b, "epub") == null) { if (Convertible(b) || De(b, "kepub") != null) f = FitxerEpub(b, out err); }
        else if (ext != null) { FitxerLlibre x = De(b, ext); if (x != null) f = Full(x); }
        if (f == null && err == null && (ext == "kepub" || ext == "epub") && Convertible(b))
        {
            Pagina(ctx, ll, t("llibres"), "<p style=\"margin:3rem 0;text-align:center;font-size:1.2rem\">" + H(t("conv")) + "</p><a class=\"b\" href=\"/books/b/" + b.id + "\">" + H(t("tornar")) + "</a>", "<meta http-equiv=\"refresh\" content=\"6;url=/books/b/" + b.id + "?c=1\">");
            return;
        }
        if (f == null || !File.Exists(f)) { res.StatusCode = 404; Pagina(ctx, ll, "404", "<p>" + H(err ?? t("cap")) + "</p><a class=\"b\" href=\"/books/b/" + b.id + "\">" + H(t("tornar")) + "</a>", ""); return; }
        string net = Regex.Replace(nom, "[^A-Za-z0-9._ -]", "_");
        // El PDF s'obre al navegador si es demana amb ?obre=1; la resta es baixa sempre
        res.AddHeader("Content-Disposition", (ext == "pdf" && ctx.Request.RawUrl.EndsWith("?obre=1") ? "inline" : "attachment") + "; filename=\"" + net + "\"");
        CasaServidor.EnviarFitxer(ctx, f, "no-cache", TipusLlibre(ext));
    }

    static void FitxaBooks(Llibre b, string ua, int ll, Func<string, string> t, HttpListenerContext ctx)
    {
        Dictionary<string, object> e; lock (lk) e = Element(b, true);
        string fmt = FormatPer(b, ua), er; FitxerLlibre orig = De(b, fmt); bool pend = orig == null && De(b, "epub", "kepub") == null, llest = false;
        // una conversio en marxa: la fitxa es refresca fins que es pot baixar
        if (pend && CasaServidor.Q(ConsultaDe(ctx), "c") == "1") { if (FitxerEpub(b, out er) != null) llest = true; else if (er == null) { Pagina(ctx, ll, S(e, "titol"), "<p style=\"margin:3rem 0;text-align:center;font-size:1.2rem\">" + H(t("conv")) + "</p><a class=\"b\" href=\"/books?v=recents\">" + H(t("tornar")) + "</a>", "<meta http-equiv=\"refresh\" content=\"6\">"); return; } }
        StringBuilder s = new StringBuilder();
        s.Append("<table><tr><td style=\"width:8rem\"><a class=\"b\" href=\"/books?v=recents\">").Append(H(t("tornar"))).Append("</a></td><td></td></tr></table><table style=\"margin:.9rem 0\"><tr><td style=\"width:10.4rem;vertical-align:top\">")
            .Append(Coberta(e, 700, "width:9.4rem;height:13.8rem;font-size:2.4rem")).Append("</td><td style=\"vertical-align:top\"><h1>").Append(H(S(e, "titol"))).Append("</h1><div style=\"font-size:1.15rem;margin:.2rem 0 .7rem\">").Append(H(S(e, "autor"))).Append("</div><div style=\"font-family:Arial,sans-serif;line-height:1.55\">");
        List<string> d = new List<string>();
        if (S(e, "serie") != "") d.Add(t("serie") + ": " + S(e, "serie") + (b.num > 0 ? " " + b.num.ToString("0.##", CultureInfo.InvariantCulture) : ""));
        if (S(e, "idioma") != "") d.Add(t("idioma") + ": " + NomIdioma(S(e, "idioma"))); if (S(e, "any") != "") d.Add(t("any") + ": " + S(e, "any"));
        if (D(e, "nota") > 0) d.Add(t("nota") + ": " + D(e, "nota").ToString("0.#", ll == 2 ? CultureInfo.InvariantCulture : new CultureInfo("es-ES")) + " / 5" + (D(e, "vots") > 0 ? " (" + string.Format(t("vots"), D(e, "vots")) + ")" : ""));
        foreach (string x in d) s.Append(H(x)).Append("<br>");
        s.Append("</div></td></tr></table>");
        if (llest) s.Append("<p style=\"text-align:center;margin:.4rem\">").Append(H(t("llest"))).Append("</p>");
        s.Append("<a class=\"b p\" style=\"font-size:1.25rem;padding:.9rem\" href=\"").Append(H(Adreca(b, fmt))).Append("\">").Append(H(t(EsKobo(ua) ? "baixaK" : "baixaL"))).Append("</a><div class=\"m\" style=\"text-align:center;margin:.4rem 0 .9rem;max-height:none\">")
            .Append(fmt.ToUpperInvariant());
        FitxerLlibre mm = orig ?? b.fitxers[0]; if (mm.m > 0) s.Append(" \u00b7 ").Append(Math.Max(0.1, mm.m / 1048576.0).ToString("0.0", ll == 2 ? CultureInfo.InvariantCulture : new CultureInfo("es-ES"))).Append(" MB");
        if (b.drm) s.Append("<br>").Append(H(t("drm")));
        s.Append("</div>");
        string r = S(e, "resum"); if (r.Length > 1200) { int c = r.LastIndexOf(' ', 1200); r = r.Substring(0, c > 0 ? c : 1200) + "\u2026"; }
        if (r != "") s.Append("<div style=\"line-height:1.45\">").Append(H(r).Replace("\n", "<br><br>")).Append("</div>");
        s.Append("<table style=\"margin-top:1rem\">");
        foreach (FitxerLlibre f in b.fitxers) if (f.ext != fmt) s.Append("<tr><td style=\"padding-bottom:.5rem\"><a class=\"b\" href=\"").Append(H(Adreca(b, f.ext))).Append("\">").Append(H(string.Format(t("original"), f.ext.ToUpperInvariant()))).Append("</a></td></tr>");
        if (b.autors.Count > 0) s.Append("<tr><td><a class=\"b\" href=\"/books?a=").Append(U(b.autors[0])).Append("\">").Append(H(t("mes"))).Append("</a></td></tr>");
        s.Append("</table>");
        Pagina(ctx, ll, S(e, "titol"), s.ToString(), "");
    }
    static Dictionary<string, string> ConsultaDe(HttpListenerContext ctx) { string u = ctx.Request.RawUrl; int i = u.IndexOf('?'); return CasaServidor.Consulta(i < 0 ? "" : u.Substring(i + 1)); }

    static void LlistaBooks(Dictionary<string, string> q, int ll, Func<string, string> t, HttpListenerContext ctx)
    {
        string v = CasaServidor.Q(q, "v"), txt = CasaServidor.Q(q, "q").Trim(), a = CasaServidor.Q(q, "a"), sr = CasaServidor.Q(q, "s"), idm = CasaServidor.Q(q, "i"); int pag;
        if (!int.TryParse(CasaServidor.Q(q, "n"), out pag) || pag < 1) pag = 1;
        List<Dictionary<string, object>> l = new List<Dictionary<string, object>>(); Dictionary<string, Llibre> per = new Dictionary<string, Llibre>();
        lock (lk) { Carrega(); foreach (Llibre b in index.Values) { l.Add(Element(b, false)); per[b.id] = b; } }
        string ord = CasaServidor.Q(q, "o"); if (ord != "v") ord = "";
        string pest = v == "millors" ? "millors" : v == "cerca" ? "" : v == "autors" || a != "" ? "autors" : v == "series" || sr != "" ? "series" : v == "idiomes" || idm != "" ? "idiomes" : txt != "" ? "" : "recents", ua = ctx.Request.UserAgent ?? "";
        StringBuilder s = new StringBuilder("<table><tr><td><h1>" + H(t("llibres")) + "</h1></td><td style=\"width:9rem\"><a class=\"b" + (v == "cerca" || txt != "" ? " p" : "") + "\" href=\"/books?v=cerca\">" + H(t("cerca")) + "</a></td></tr></table><table class=\"tabs\"><tr>");
        string[] ps = { "recents", "millors", "autors", "series", "idiomes" };
        for (int i = 0; i < ps.Length; i++) s.Append("<td").Append(i == ps.Length - 1 ? " style=\"padding:0\"" : "").Append("><a class=\"b").Append(ps[i] == pest ? " p" : "").Append("\" href=\"/books?v=").Append(ps[i]).Append("\">").Append(H(t(ps[i]))).Append("</a></td>");
        s.Append("</tr></table>");
        if (v == "cerca")
        {
            s.Append("<form action=\"/books\" method=\"get\" style=\"margin-top:1rem\"><input class=\"q\" type=\"text\" name=\"q\" placeholder=\"").Append(H(t("hint"))).Append("\"><input type=\"submit\" class=\"b p\" style=\"margin-top:.6rem\" value=\"").Append(H(t("cerca"))).Append("\"></form>");
            Pagina(ctx, ll, t("cerca"), s.ToString(), ""); return;
        }
        string mes = v != "" ? "v=" + U(v) : txt != "" ? "q=" + U(txt) : a != "" ? "a=" + U(a) : sr != "" ? "s=" + U(sr) : idm != "" ? "i=" + U(idm) : "v=recents", base1 = mes; int per1, tot; if (ord != "") mes += "&amp;o=" + ord;
        if (v == "autors" || v == "series" || v == "idiomes")
        {
            SortedDictionary<string, int> g = new SortedDictionary<string, int>(StringComparer.Create(new CultureInfo("ca-ES"), true));
            foreach (Dictionary<string, object> e in l)
                foreach (string k0 in v == "autors" ? S(e, "autor").Split(new string[] { ", " }, StringSplitOptions.None) : new string[] { S(e, v == "series" ? "serie" : "idioma") }) { string k = k0; if (k == "") continue; int c; g.TryGetValue(k, out c); g[k] = c + 1; }
            per1 = Files(2.55); tot = (g.Count + per1 - 1) / per1; pag = Math.Min(pag, Math.Max(1, tot)); int n = 0;
            s.Append("<table class=\"l\">");
            foreach (KeyValuePair<string, int> kv in g) { if (n / per1 == pag - 1) s.Append("<tr><td><a href=\"/books?").Append(v == "autors" ? "a" : v == "series" ? "s" : "i").Append('=').Append(U(kv.Key)).Append("\">").Append(H(v == "idiomes" ? NomIdioma(kv.Key) : kv.Key)).Append("</a></td><td class=\"n\">").Append(kv.Value).Append("</td></tr>"); n++; }
            s.Append("</table>"); if (g.Count == 0) s.Append("<p>").Append(H(t("cap"))).Append("</p>");
        }
        else
        {
            string cerc = Net(txt);
            l.RemoveAll(delegate (Dictionary<string, object> e)
            {
                if (cerc != "") return !(Net(S(e, "titol") + " " + S(e, "autor") + " " + S(e, "serie"))).Contains(cerc);
                if (a != "") return !(", " + S(e, "autor") + ", ").Contains(", " + a + ", ");
                return sr != "" ? S(e, "serie") != sr : idm != "" && S(e, "idioma") != idm;
            });
            l.Sort(delegate (Dictionary<string, object> x, Dictionary<string, object> y)
            {
                if (pest == "millors" || ord == "v") { int c = Punt(y).CompareTo(Punt(x)); if (c != 0) return c; }
                else if (sr != "") return D(x, "num").CompareTo(D(y, "num"));
                if (pest == "recents") return D(y, "t").CompareTo(D(x, "t"));
                return string.Compare(S(x, "titol"), S(y, "titol"), StringComparison.CurrentCultureIgnoreCase);
            });
            if (pest != "recents" && pest != "millors")
                s.Append("<table class=\"o\"><tr><td><div class=\"u\">").Append(H(idm != "" ? NomIdioma(idm) : txt != "" ? "\u00ab" + txt + "\u00bb" : a + sr)).Append("</div></td><td class=\"n\">").Append(H(t("ordena"))).Append(' ')
                    .Append(ord == "" ? "<b>" + H(t(sr != "" ? "serie" : "otitol")) + "</b>" : "<a href=\"/books?" + base1 + "\">" + H(t(sr != "" ? "serie" : "otitol")) + "</a>").Append(" \u00b7 ").Append(ord == "v" ? "<b>" + H(t("nota")) + "</b>" : "<a href=\"/books?" + base1 + "&amp;o=v\">" + H(t("nota")) + "</a>").Append("</td></tr></table>");
            per1 = Files(4.95); tot = (l.Count + per1 - 1) / per1; pag = Math.Min(pag, Math.Max(1, tot));
            s.Append("<table>");
            for (int i = (pag - 1) * per1; i < Math.Min(l.Count, pag * per1); i++)
            {
                Dictionary<string, object> e = l[i]; Llibre b = per[(string)e["id"]]; string fit = "/books/b/" + b.id, sub = S(e, "idioma") != "" ? NomIdioma(S(e, "idioma")) : ""; if (S(e, "any") != "") sub += (sub != "" ? " \u00b7 " : "") + S(e, "any");
                s.Append("<tr class=\"r\"><td style=\"width:3.9rem\"><a href=\"").Append(fit).Append("\">").Append(Coberta(e, 260, "")).Append("</a></td><td style=\"padding-right:.4rem\"><a href=\"").Append(fit).Append("\"><div class=\"t\">").Append(H(S(e, "titol"))).Append("</div><div class=\"u\">").Append(H(S(e, "autor"))).Append("</div><div class=\"m\">").Append(D(e, "nota") > 0 ? "<b>" + D(e, "nota").ToString("0.0", ll == 2 ? CultureInfo.InvariantCulture : new CultureInfo("es-ES")) + " / 5</b>" + (sub != "" ? " \u00b7 " : "") : "").Append(H(sub))
                    .Append("</div></a></td><td style=\"width:6.2rem\"><a class=\"b p\" href=\"").Append(H(Adreca(b, FormatPer(b, ua)))).Append("\">").Append(H(t("baixa"))).Append("</a></td></tr>");
            }
            s.Append("</table>"); if (l.Count == 0) s.Append("<p>").Append(H(estat != "" ? estat : t("cap"))).Append("</p>");
        }
        if (tot > 1)
            s.Append("<table class=\"pg\"><tr><td style=\"width:32%\">").Append(pag > 1 ? "<a class=\"b\" href=\"/books?" + mes + "&amp;n=" + (pag - 1) + "\">" + H(t("anterior")) + "</a>" : "").Append("</td><td>").Append(H(string.Format(t("de"), pag, tot))).Append("</td><td style=\"width:32%\">")
                .Append(pag < tot ? "<a class=\"b\" href=\"/books?" + mes + "&amp;n=" + (pag + 1) + "\">" + H(t("seguent")) + "</a>" : "").Append("</td></tr></table>");
        s.Append("<div class=\"peu\">").Append(H(t("lletra"))).Append(" <a href=\"/books?").Append(mes).Append("&amp;z=menys\">A\u2212</a><a href=\"/books?").Append(mes).Append("&amp;z=mes\">A+</a></div><div class=\"peu\">"); for (int i = 0; i < Lls.Length; i++) s.Append(i == ll ? "<b>" + LlsNom[i] + "</b> " : "<a href=\"/books?v=recents&amp;l=" + Lls[i] + "\">" + LlsNom[i] + "</a> ");
        Pagina(ctx, ll, t("llibres"), s.Append("</div>").ToString(), "");
    }
}
