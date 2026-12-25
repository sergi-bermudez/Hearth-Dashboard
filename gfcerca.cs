// Cerca en directe a Google Fotos (persones, llocs, coses): es pregunta a la web de Google Fotos a l'Edge del servidor
// i nomes se'n guarda la llista; cada foto es baixa quan algu la mira. Una cerca es pot desar com a album. C# 5.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public static partial class GFotos
{
    public const string PrefixCerca = "Google Fotos (cerca)";
    const int MaxCerca = 500, MaxCerques = 20, HoresCerca = 12;

    class Cerca
    {
        public string Text; public DateTime Quan = DateTime.MinValue; public bool EnMarxa; public string Error = "";
        public List<object> Fotos = new List<object>();
    }
    static readonly object lkCerca = new object();
    static Dictionary<string, Cerca> cerques;
    static readonly SemaphoreSlim semCerca = new SemaphoreSlim(1);
    static volatile string cercaVolguda = "";
    static bool albumEnMarxa; static string albumNom = "", albumError = ""; static int albumFetes, albumTotal, albumFallades;

    static string FitxerCerques { get { return Path.Combine(CasaServidor.DirDades, "gfotos-cerques.json"); } }

    public static bool EsRemota(string rel) { return rel.StartsWith(PrefixNuvol + "/") || rel.StartsWith(PrefixCerca + "/"); }

    static string ClauCerca(string t) { return Regex.Replace((t ?? "").Trim().ToLowerInvariant(), @"\s+", " "); }

    // sempre amb lkCerca agafat
    static void CarregaCerques()
    {
        if (cerques != null) return;
        cerques = new Dictionary<string, Cerca>();
        try
        {
            if (!File.Exists(FitxerCerques)) return;
            object[] l = new JavaScriptSerializer() { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(FitxerCerques, Encoding.UTF8)) as object[];
            if (l == null) return;
            foreach (object o in l)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null) continue;
                Cerca x = new Cerca();
                x.Text = d["text"].ToString(); x.Quan = DateTime.Parse(d["quan"].ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind);
                object[] f = d["fotos"] as object[]; if (f != null) x.Fotos.AddRange(f);
                cerques[ClauCerca(x.Text)] = x;
            }
        }
        catch { }
    }
    static void DesaCerques()
    {
        try
        {
            List<Cerca> l = new List<Cerca>();
            foreach (Cerca x in cerques.Values) if (!x.EnMarxa && x.Quan != DateTime.MinValue) l.Add(x);
            l.Sort(delegate (Cerca a, Cerca b) { return b.Quan.CompareTo(a.Quan); });
            for (int i = MaxCerques; i < l.Count; i++) cerques.Remove(ClauCerca(l[i].Text));
            List<object> r = new List<object>();
            for (int i = 0; i < l.Count && i < MaxCerques; i++) r.Add(CasaServidor.Dic("text", l[i].Text, "quan", l[i].Quan.ToString("o"), "fotos", l[i].Fotos));
            File.WriteAllText(FitxerCerques, new JavaScriptSerializer() { MaxJsonLength = int.MaxValue }.Serialize(r), new UTF8Encoding(false));
        }
        catch { }
    }

    static Dictionary<string, object> DeCerca(string rel)
    {
        if (!rel.StartsWith(PrefixCerca + "/")) return null;
        lock (lkCerca)
        {
            CarregaCerques();
            foreach (Cerca x in cerques.Values)
                foreach (object o in x.Fotos) { Dictionary<string, object> e = o as Dictionary<string, object>; if (e != null && e["rel"].ToString() == rel) return e; }
        }
        return null;
    }

    // Nomes els aparells que ho tenen activat (Configuracio > Aquest aparell > Fotos)
    static bool AparellPotCercar(string id)
    {
        if (!Regex.IsMatch(id ?? "", "^[a-z0-9_]{1,34}$")) return false;
        try
        {
            string f = Path.Combine(CasaServidor.DirDades, "disp_" + id + ".json"), t;
            if (!File.Exists(f)) return false;
            lock (CasaServidor.DadesLock) t = File.ReadAllText(f, Encoding.UTF8);
            Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(t) as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue("gfCerca", out v) && v is bool && (bool)v;
        }
        catch { return false; }
    }

    public static void ApiCerca(string nom, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        if (!AparellPotCercar(CasaServidor.Q(q, "d"))) { CasaServidor.Error(res, 403, "La cerca a Google Fotos no est\u00e0 activada en aquest aparell"); return; }
        string text = CasaServidor.Q(q, "q").Trim(), clau = ClauCerca(text);
        if (text.Length > 100) { CasaServidor.Error(res, 400, "Text massa llarg"); return; }
        bool post = ctx.Request.HttpMethod == "POST";
        if (nom == "gfcerca/album")
        {
            if (post)
            {
                List<object> l = null;
                lock (lkCerca)
                {
                    CarregaCerques();
                    Cerca x;
                    if (cerques.TryGetValue(clau, out x)) l = new List<object>(x.Fotos);
                    if (l == null || l.Count == 0) { CasaServidor.Error(res, 404, "Cap foto per desar"); return; }
                    if (albumEnMarxa) { CasaServidor.Error(res, 409, "Ja s'est\u00e0 desant un altre \u00e0lbum"); return; }
                    if (CasaServidor.RutaArrel("fotos") == null) { CasaServidor.Error(res, 400, "No hi ha carpeta de fotos configurada"); return; }
                    string n = CasaServidor.Q(q, "nom"); if (n.Length > 80) n = n.Substring(0, 80);
                    albumNom = NomNet(n.Trim() == "" ? text : n); albumEnMarxa = true; albumFetes = 0; albumFallades = 0; albumTotal = l.Count; albumError = "";
                }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { DesaAlbum(l, albumNom); }
                    catch (Exception e) { albumError = e.Message; }
                    finally { albumEnMarxa = false; }
                });
            }
            CasaServidor.Json(res, CasaServidor.Dic("enMarxa", albumEnMarxa, "nom", albumNom, "fetes", albumFetes, "total", albumTotal, "fallades", albumFallades, "error", albumError));
            return;
        }
        if (clau == "") { CasaServidor.Error(res, 400, "Falta el text"); return; }
        Cerca c; bool comenca = false;
        lock (lkCerca)
        {
            CarregaCerques();
            if (!cerques.TryGetValue(clau, out c)) { c = new Cerca(); c.Text = text; cerques[clau] = c; }
            // "inici": la pagina la demana per primer cop (les altres crides nomes miren com va)
            if (CasaServidor.Q(q, "inici") == "1" && !c.EnMarxa && (CasaServidor.Q(q, "nou") == "1" || c.Fotos.Count == 0 || (DateTime.Now - c.Quan).TotalHours > HoresCerca))
            { c.EnMarxa = true; c.Error = ""; comenca = true; }
            if (c.EnMarxa) cercaVolguda = clau;
        }
        if (comenca) ThreadPool.QueueUserWorkItem(delegate { FesCerca(c, clau); });
        List<object[]> fotos = new List<object[]>();
        lock (lkCerca) foreach (object o in c.Fotos) { Dictionary<string, object> e = o as Dictionary<string, object>; if (e != null) fotos.Add(new object[] { e["rel"], e["data"] }); }
        CasaServidor.Json(res, CasaServidor.Dic("enMarxa", c.EnMarxa, "error", c.Error, "fotos", fotos));
    }

    static void FesCerca(Cerca c, string clau)
    {
        string target = null; Cdp p = new Cdp(); bool agafat = false, sencera = false;
        List<object> noves = new List<object>(); Dictionary<string, bool> vistes = new Dictionary<string, bool>();
        try
        {
            semCerca.Wait(); agafat = true;
            if (cercaVolguda != clau) return;      // mentre s'esperava, algu n'ha demanat una altra
            target = Edge.NovaPagina("about:blank");
            p.Connecta(Edge.WsPagina(target));
            p.Envia("Page.enable", null, 5000);
            p.Envia("Emulation.setDeviceMetricsOverride", CasaServidor.Dic("width", 1400, "height", 1000, "deviceScaleFactor", 1, "mobile", false), 5000);
            try { p.Envia("Page.addScriptToEvaluateOnNewDocument", CasaServidor.Dic("source", Pont()), 5000); } catch { }
            p.Envia("Page.navigate", CasaServidor.Dic("url", "https://photos.google.com/search/" + Uri.EscapeDataString(c.Text)), 15000);
            Thread.Sleep(2000);
            if (!(bool)Crida(p, "sessio()", 10000)) throw new Exception("Cal iniciar sessi\u00f3 a Google Fotos (Configuraci\u00f3 \u25b8 Google Fotos)");
            GuardaGaletes(p);
            DateTime inici = DateTime.Now; int buides = 0;
            while (noves.Count < MaxCerca && (DateTime.Now - inici).TotalSeconds < 120)
            {
                if (cercaVolguda != clau) return;
                object[] items = Crida(p, "pasCerca()", 20000) as object[];
                int abans = noves.Count;
                if (items != null) foreach (object o in items)
                {
                    Dictionary<string, object> it = o as Dictionary<string, object>;
                    if (it == null || noves.Count >= MaxCerca) continue;
                    string id = it["id"].ToString();
                    if (vistes.ContainsKey(id)) continue;
                    vistes[id] = true;
                    long ms = 0; try { ms = Convert.ToInt64(it["data"]); } catch { }
                    string rel = PrefixCerca + "/" + (ms > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd_HHmmss") : "0000-00-00_000000") + "_" + (id.Length > 8 ? id.Substring(id.Length - 8) : id) + ".jpg";
                    ApuntaMida(CasaServidor.Hash(rel) + ".jpg", it);
                    noves.Add(CasaServidor.Dic("rel", rel, "url", it["url"].ToString(), "data", ms));
                }
                // les primeres fotos es veuen de seguida, sense esperar el final
                if (noves.Count > abans) { buides = 0; lock (lkCerca) if (noves.Count >= c.Fotos.Count || c.Quan == DateTime.MinValue) c.Fotos = new List<object>(noves); }
                else buides++;
                if (buides >= (noves.Count == 0 ? 12 : 5)) break;
            }
            sencera = true;
            if (noves.Count == 0) try { File.AppendAllText(Path.Combine(CasaServidor.DirDades, "gfotos-diagnostic.txt"), "=== " + DateTime.Now + " cerca\r\n" + new JavaScriptSerializer().Serialize(Crida(p, "diagCerca()", 10000)) + "\r\n", new UTF8Encoding(false)); } catch { }
            DesaMides();
        }
        catch (Exception e) { c.Error = e.Message; Console.WriteLine("  Google Fotos (cerca): " + e.Message); }
        finally
        {
            p.Tanca();
            if (target != null) try { Edge.TancaPagina(target); } catch { }
            lock (lkCerca)
            {
                c.EnMarxa = false;
                if (sencera) { c.Fotos = noves; c.Quan = DateTime.Now; DesaCerques(); }
            }
            if (agafat) semCerca.Release();
        }
    }

    // Les galetes de la sessio, per baixar les fotos despres sense obrir l'Edge
    static void GuardaGaletes(Cdp p)
    {
        try
        {
            object[] gl = p.Envia("Network.getCookies", CasaServidor.Dic("urls", new string[] { "https://photos.google.com/", "https://photos.fife.usercontent.google.com/", "https://lh3.googleusercontent.com/" }), 5000)["cookies"] as object[];
            StringBuilder sb = new StringBuilder();
            if (gl != null) foreach (object o in gl) { Dictionary<string, object> g = o as Dictionary<string, object>; if (g != null) sb.Append(g["name"]).Append('=').Append(g["value"]).Append("; "); }
            if (sb.Length > 0) File.WriteAllText(FitxerGaletes, sb.ToString());
        }
        catch { }
    }

    // Copia les fotos de la cerca a Fotos\Google Fotos\<nom>: queden al PC com un album mes
    static void DesaAlbum(List<object> l, string nom)
    {
        string dir = Path.Combine(Path.Combine(CasaServidor.RutaArrel("fotos"), "Google Fotos"), nom);
        Directory.CreateDirectory(dir);
        foreach (object o in l)
        {
            Dictionary<string, object> e = o as Dictionary<string, object>;
            string rel = e["rel"].ToString(), desti = Path.Combine(dir, NomNet(Path.GetFileName(rel)));
            try
            {
                if (!File.Exists(desti))
                {
                    string f = Local(rel);
                    if (f == null) { albumFallades++; continue; }
                    File.Copy(f, desti + ".part", true);
                    File.Move(desti + ".part", desti);
                    long ms = Convert.ToInt64(e["data"]);
                    if (ms > 0) File.SetLastWriteTime(desti, new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime());
                    int[] m = Mida(f);
                    if (m != null) lock (lkMides) mides[Path.GetFileName(desti).ToLowerInvariant()] = m;
                }
                albumFetes++;
            }
            catch (Exception ex) { albumFallades++; albumError = ex.Message; }
        }
        DesaMides();
        CasaServidor.RefrescaFotos();
    }
}
