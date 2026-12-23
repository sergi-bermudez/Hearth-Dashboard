// Identitat d'aquest Hearth i mobils vinculats (l'app del mobil). El protocol es a docs/vincle.md, igual que a Agora.
// Cap clau viatja mai per la xarxa: el secret va al QR, la clau se'n deriva i cada ordre va signada (HMAC-SHA256). C# 5.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

public static class Aparells
{
    class Ap { public string Id = "", Nom = "", Clau = ""; public long Des, Vist; }
    class Codi { public string V = "", Secret = ""; public DateTime Fins; public int Errors; }

    static readonly object lk = new object();
    static string id, nom;
    static List<Ap> llista;
    static Codi codi;
    static readonly Dictionary<string, DateTime> unics = new Dictionary<string, DateTime>();
    static readonly ConditionalWeakTable<HttpListenerContext, byte[]> cossos = new ConditionalWeakTable<HttpListenerContext, byte[]>();
    const int Marge = 120;                 // segons de diferencia permesos entre el rellotge del mobil i el del PC
    const int MaxCos = 1024 * 1024;        // una ordre signada no necessita mes

    // Amb guio al nom: /api/dades nomes deixa llegir noms amb lletres, xifres i "_", i aqui hi ha les claus
    static string Fitxer { get { return Path.Combine(CasaServidor.DirDades, "aparells-vinculats.json"); } }

    // ---------- Desar i llegir ----------
    static string S(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : ""; }
    static long L(Dictionary<string, object> d, string k) { long n; return long.TryParse(S(d, k), out n) ? n : 0; }

    static void Carrega()
    {
        if (llista != null) return;
        List<Ap> l = new List<Ap>();
        bool llegit = false;
        if (File.Exists(Fitxer))
        {
            Dictionary<string, object> d = null;
            try { d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Fitxer, Encoding.UTF8)) as Dictionary<string, object>; } catch (ArgumentException) { }
            if (d == null)
            {
                // malmes: es guarda a part, no es perd
                try { File.Copy(Fitxer, Fitxer + ".malmes", true); } catch { }
            }
            else
            {
                id = S(d, "id"); nom = S(d, "nom");
                object v;
                object[] a = d.TryGetValue("aparells", out v) ? v as object[] : null;
                if (a != null) foreach (object o in a)
                    {
                        Dictionary<string, object> e = o as Dictionary<string, object>;
                        if (S(e, "id") == "" || S(e, "clau") == "") continue;
                        Ap p = new Ap(); p.Id = S(e, "id"); p.Nom = S(e, "nom"); p.Clau = S(e, "clau"); p.Des = L(e, "des"); p.Vist = L(e, "vist");
                        l.Add(p);
                    }
                llegit = Regex.IsMatch(id, "^[0-9a-f]{16}$");
            }
        }
        if (!llegit) id = Atzar(8);
        if (string.IsNullOrEmpty(nom)) nom = Environment.MachineName;
        llista = l;
        if (!llegit) Desa();
    }

    static void Desa()
    {
        List<object> a = new List<object>();
        foreach (Ap p in llista) a.Add(CasaServidor.Dic("id", p.Id, "nom", p.Nom, "clau", p.Clau, "des", p.Des, "vist", p.Vist));
        string tmp = Fitxer + ".nou";
        File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(CasaServidor.Dic("id", id, "nom", nom, "aparells", a)), new UTF8Encoding(false));
        if (File.Exists(Fitxer)) File.Delete(Fitxer);
        File.Move(tmp, Fitxer);
    }

    public static string Id { get { lock (lk) { Carrega(); return id; } } }
    public static string Nom { get { lock (lk) { Carrega(); return nom; } } }
    public static void PosaNom(string n)
    {
        n = Net(n, 40);
        if (n == "") return;
        lock (lk) { Carrega(); if (n == nom) return; nom = n; Desa(); }
        Mdns.Reanuncia();
    }

    // ---------- Criptografia ----------
    static string Hex(byte[] b) { StringBuilder s = new StringBuilder(); foreach (byte x in b) s.Append(x.ToString("x2")); return s.ToString(); }
    static byte[] DeHex(string h) { byte[] b = new byte[h.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(i * 2, 2), 16); return b; }
    static string Atzar(int n) { byte[] b = new byte[n]; using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b); return Hex(b); }
    static byte[] Hmac(byte[] clau, params string[] parts) { using (HMACSHA256 h = new HMACSHA256(clau)) return h.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", parts))); }
    static bool Igual(string a, string b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int d = 0;
        for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
        return d == 0;
    }
    static string Net(string t, int max) { t = Regex.Replace(t ?? "", "[\\x00-\\x1f<>\"&]", " ").Trim(); return t.Length > max ? t.Substring(0, max).Trim() : t; }
    static long Ara() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
    static bool EsUnic(string t) { return t != null && Regex.IsMatch(t, "^[A-Za-z0-9_-]{16,64}$"); }
    static Ap Troba(string a) { foreach (Ap p in llista) if (p.Id == a) return p; return null; }

    // ---------- Peticions ----------
    // El cos d'una peticio: el que ja s'ha llegit per comprovar la signatura o, si no anava signada, el de sempre
    public static Stream Cos(HttpListenerContext ctx)
    {
        byte[] b;
        return cossos.TryGetValue(ctx, out b) ? new MemoryStream(b, false) : ctx.Request.InputStream;
    }

    // Una ordre feta des d'una altra web (oberta en qualsevol navegador de casa) no s'accepta
    public static bool DUnaAltraWeb(HttpListenerRequest r, string nomApi)
    {
        string o = r.Headers["Origin"];
        bool ordre = r.HttpMethod != "GET" && r.HttpMethod != "HEAD";
        if (string.IsNullOrEmpty(o) && nomApi == "tuya/escena") { o = r.Headers["Referer"]; ordre = true; }
        if (!ordre || string.IsNullOrEmpty(o)) return false;
        Uri u;
        if (!Uri.TryCreate(o, UriKind.Absolute, out u)) return true;      // "null": una pagina aillada o un fitxer
        string h = r.Headers["Host"] ?? "";
        return !string.Equals(u.Authority, h, StringComparison.OrdinalIgnoreCase) && !string.Equals(u.Host + ":" + u.Port, h, StringComparison.OrdinalIgnoreCase);
    }

    // Les respostes que cap altra web ha de poder llegir (la resta son per al Chromecast, que si que ho necessita)
    public static bool Privada(string nomApi)
    {
        foreach (string p in new string[] { "admin/", "tuya/", "ecoflow/", "agenda", "compra/", "dades", "pantalles/", "qui", "vincula", "aparell" })
            if (nomApi.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    // Si la peticio va signada, ha de ser bona. Torna false (i ja ha respost) si no ho es
    public static bool Comprova(HttpListenerContext ctx)
    {
        HttpListenerRequest r = ctx.Request;
        string a = r.Headers["X-Aparell"];
        if (string.IsNullOrEmpty(a)) return true;
        string hora = r.Headers["X-Hora"], unic = r.Headers["X-Unic"], signa = r.Headers["X-Signa"];
        long h;
        if (!long.TryParse(hora, out h) || !EsUnic(unic) || signa == null) { No(ctx, "Signatura incompleta"); return false; }
        if (Math.Abs(Ara() - h) > Marge * 1000L) { No(ctx, "L'hora no coincideix"); return false; }
        byte[] cos = new byte[0];
        if (r.HasEntityBody)
            using (MemoryStream m = new MemoryStream())
            {
                byte[] buf = new byte[16384]; int n;
                while ((n = r.InputStream.Read(buf, 0, buf.Length)) > 0) { m.Write(buf, 0, n); if (m.Length > MaxCos) { No(ctx, "Massa gran"); return false; } }
                cos = m.ToArray();
            }
        string resum;
        using (SHA256 s = SHA256.Create()) resum = Hex(s.ComputeHash(cos));
        lock (lk)
        {
            Carrega();
            Ap p = Troba(a);
            if (p == null || !Igual(Hex(Hmac(DeHex(p.Clau), r.HttpMethod, r.RawUrl, hora, unic, resum)), signa)) { No(ctx, "Aparell no vinculat"); return false; }
            // una ordre copiada de la xarxa no es pot tornar a enviar
            DateTime ara = DateTime.UtcNow;
            List<string> vells = new List<string>();
            foreach (KeyValuePair<string, DateTime> kv in unics) if (kv.Value < ara) vells.Add(kv.Key);
            foreach (string k in vells) unics.Remove(k);
            if (unics.ContainsKey(a + unic)) { No(ctx, "Ordre repetida"); return false; }
            unics[a + unic] = ara.AddSeconds(Marge * 2 + 10);
            if (Ara() - p.Vist > 3600000) { p.Vist = Ara(); try { Desa(); } catch { } }
        }
        cossos.Add(ctx, cos);
        return true;
    }
    static void No(HttpListenerContext ctx, string per) { CasaServidor.Error(ctx.Response, 401, per); }

    // ---------- /api/qui, /api/vincula, /api/aparell ----------
    public static bool Api(string nomApi, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        if (nomApi == "qui")
        {
            string a = CasaServidor.Q(q, "a"), r = CasaServidor.Q(q, "r");
            lock (lk)
            {
                Carrega();
                Dictionary<string, object> d = CasaServidor.Dic("tipus", "hearth", "v", 1, "id", id, "nom", nom, "versio", Actualitza.Local(), "hora", Ara());
                Ap p = Troba(a);
                // nomes qui te la clau pot fer la prova: aixi el mobil sap que es aquest Hearth i no un que se'n fa dir
                if (p != null && EsUnic(r)) d["prova"] = Hex(Hmac(DeHex(p.Clau), "qui", id, a, r));
                CasaServidor.Json(ctx.Response, d);
            }
            return true;
        }
        if (nomApi == "vincula") { Vincula(ctx); return true; }
        if (nomApi == "aparell")
        {
            string a = ctx.Request.Headers["X-Aparell"];
            if (string.IsNullOrEmpty(a)) { No(ctx, "Cal la signatura"); return true; }
            lock (lk)
            {
                Ap p = Troba(a);
                if (p == null) { No(ctx, "Aparell no vinculat"); return true; }
                if (ctx.Request.HttpMethod == "DELETE") { llista.Remove(p); Desa(); CasaServidor.Json(ctx.Response, CasaServidor.Dic("ok", true)); return true; }
                CasaServidor.Json(ctx.Response, CasaServidor.Dic("ok", true, "aparell", p.Id, "nom", p.Nom, "servidor", nom));
            }
            return true;
        }
        return false;
    }

    static void Vincula(HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        if (ctx.Request.HttpMethod != "POST") { CasaServidor.Error(res, 405, "POST"); return; }
        if (ctx.Request.ContentLength64 > 4096 || ctx.Request.ContentLength64 < 0) { CasaServidor.Error(res, 400, "Peticio no valida"); return; }
        Dictionary<string, object> d = null;
        try { using (StreamReader sr = new StreamReader(Cos(ctx), Encoding.UTF8)) d = new JavaScriptSerializer().DeserializeObject(sr.ReadToEnd()) as Dictionary<string, object>; } catch (ArgumentException) { }
        string n = S(d, "n"), nomAp = S(d, "nom");
        lock (lk)
        {
            Carrega();
            if (codi != null && codi.Fins < DateTime.UtcNow) codi = null;
            if (codi == null || S(d, "v") != codi.V) { CasaServidor.Error(res, 403, "El codi ha caducat: torna a obrir el QR"); return; }
            byte[] s = Encoding.UTF8.GetBytes(codi.Secret);
            if (!EsUnic(n) || !Igual(Hex(Hmac(s, "vincula", codi.V, n, nomAp)), S(d, "m")))
            {
                if (++codi.Errors >= 5) codi = null;
                CasaServidor.Error(res, 403, "El codi no es correcte"); return;
            }
            Ap p = new Ap();
            p.Id = Atzar(8); p.Nom = Net(nomAp, 40); if (p.Nom == "") p.Nom = "M\u00f2bil";
            p.Clau = Hex(Hmac(s, "clau", id, p.Id, n)); p.Des = p.Vist = Ara();
            codi = null;                     // un sol us
            llista.Add(p); Desa();
            Console.WriteLine("  Mobil vinculat: " + p.Nom);
            CasaServidor.Json(res, CasaServidor.Dic("tipus", "hearth", "id", id, "nom", nom, "aparell", p.Id, "m", Hex(Hmac(DeHex(p.Clau), "vinculat", id, p.Id))));
        }
    }

    // ---------- /api/admin/aparells/... (pagina de configuracio) ----------
    public static void Admin(string nomApi, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        bool post = ctx.Request.HttpMethod == "POST";
        if (nomApi == "llista")
        {
            List<object> a = new List<object>();
            lock (lk) { Carrega(); foreach (Ap p in llista) a.Add(CasaServidor.Dic("id", p.Id, "nom", p.Nom, "des", p.Des, "vist", p.Vist)); }
            CasaServidor.Json(res, CasaServidor.Dic("id", Id, "nom", Nom, "aparells", a));
            return;
        }
        if (!post) { CasaServidor.Error(res, 405, "POST"); return; }
        if (nomApi == "codi")
        {
            // sense contrasenya, qualsevol de la Wi-Fi podria obrir aquesta pagina i vincular-se: nomes des del PC
            if (!ctx.Request.IsLocal && !CasaServidor.TeClau) { CasaServidor.Error(res, 403, "Nomes des del PC del Hearth, o amb contrasenya de configuracio"); return; }
            lock (lk)
            {
                Carrega();
                codi = new Codi(); codi.V = Atzar(4); codi.Secret = Atzar(16); codi.Fins = DateTime.UtcNow.AddMinutes(5);
                // l'adreca per on t'han obert la configuracio o, si es localhost, la de la xarxa
                string ip = Mdns.IpPrincipal(ctx.Request.IsLocal ? null : ctx.Request.RemoteEndPoint.Address);
                CasaServidor.Json(res, CasaServidor.Dic("qr", "HRV1;h;" + (ip ?? "") + ":" + CasaServidor.PortHttp + ";" + id + ";" + codi.V + ";" + codi.Secret, "segons", 300));
            }
            return;
        }
        if (nomApi == "treu") { lock (lk) { Carrega(); Ap p = Troba(CasaServidor.Q(q, "id")); if (p != null) { llista.Remove(p); Desa(); } } CasaServidor.Json(res, CasaServidor.Dic("ok", true)); return; }
        if (nomApi == "nom") { PosaNom(CasaServidor.Q(q, "nom")); CasaServidor.Json(res, CasaServidor.Dic("ok", true, "nom", Nom)); return; }
        CasaServidor.Error(res, 404, "API desconeguda");
    }
}
