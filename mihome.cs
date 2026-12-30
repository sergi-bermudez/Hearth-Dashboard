// Mi Home (Xiaomi): endolls, llums, interruptors i sensors del compte de Mi Home, com a rajoles de Casa.
// S'hi entra escanejant un codi QR amb el mobil (Hearth no veu mai la contrasenya). Del nuvol de Xiaomi surten la llista
// d'aparells i la clau de cadascun; despres es controlen per la xarxa de casa (miIO, UDP 54321) i, si algun no hi respon
// (Bluetooth, Zigbee, models antics, una altra xarxa), pel nuvol. No es una API oficial: si Xiaomi la canvia pot deixar de funcionar.
// El protocol segueix el que documenten Xiaomi-cloud-tokens-extractor, MiService i python-miio. Que sap fer cada model es
// llegeix de miot-spec.org. Els aparells es tornen amb la mateixa forma que els de Tuya (id amb el prefix "mi:"). C# 5.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public static class MiHome
{
    class Prop { public string codi, tipus, unitat; public int siid, piid; public double min, max, pas; }
    class Fitxa { public string cat; public List<Prop> props = new List<Prop>(); }
    class Disp
    {
        public string did, nom, token, ip, model, regio;
        public bool llegit, fill, nuvolOnline, online, nomesNuvol, perXarxa;
        public DateTime senseXarxaFins = DateTime.MinValue;
        public readonly Dictionary<string, object> vals = new Dictionary<string, object>();
        // el que s'acaba de demanar: durant uns segons mana per sobre del que digui el nuvol, que va una mica endarrerit
        public readonly Dictionary<string, KeyValuePair<DateTime, object>> demanat = new Dictionary<string, KeyValuePair<DateTime, object>>();
        public readonly object lkXarxa = new object();
    }
    class Caducat : Exception { public Caducat() : base("La sessi\u00f3 de Mi Home ha caducat: torna a escanejar el codi.") { } }
    class NoHoSap : Exception { public NoHoSap(string m) : base(m) { } }

    static readonly object lk = new object();          // estat en memoria
    static readonly object lkSessio = new object();    // renovar la sessio
    static readonly object lkRefresca = new object();  // una sola lectura a la vegada
    static readonly object lkFitxer = new object();
    static List<Disp> disps;
    static List<string> senseResposta = new List<string>();
    static readonly Dictionary<string, Fitxa> fitxes = new Dictionary<string, Fitxa>();
    static readonly Dictionary<string, DateTime> fitxaFallada = new Dictionary<string, DateTime>();
    static DateTime llistaData = DateTime.MinValue, estatData = DateTime.MinValue, nuvolData = DateTime.MinValue, renovaNo = DateTime.MinValue;
    static bool llistant, caducada;
    static int genLogin;
    static string loginEstat = "", loginError = "", loginUrl = "", loginQr = "";
    static int comptador = new Random().Next(1000, 9000);

    // (es canvien nomes a les proves)
    internal static string BaseCompte = "https://account.xiaomi.com", BaseFitxes = "https://miot-spec.org/miot-spec-v2", BaseApi = "https://{0}api.io.mi.com/app";
    internal static bool Proves = false;
    static readonly string[] Regions = { "de", "sg", "us", "ru", "i2", "in", "tw", "cn" };

    // El nom porta un guionet expressament: api/dades nomes serveix noms sense, i aqui hi ha les claus
    static string Fitxer { get { return Path.Combine(CasaServidor.DirDades, "mi-home.json"); } }
    static string FitxerFitxes { get { return Path.Combine(CasaServidor.DirDades, "mi-home-models.json"); } }

    // ---------- utilitats ----------
    static string S(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture).Trim() : ""; }
    static Dictionary<string, object> D(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }
    static object[] L(Dictionary<string, object> d, string k) { object v; return (d != null && d.TryGetValue(k, out v) ? v as object[] : null) ?? new object[0]; }
    static object Json(string t) { JavaScriptSerializer js = new JavaScriptSerializer(); js.MaxJsonLength = int.MaxValue; return js.DeserializeObject(t); }
    static bool Cert(string s) { return s == "True" || s == "true" || s == "1"; }
    static double Num(object v) { try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; } }

    static Dictionary<string, object> Ajustos()
    {
        lock (lkFitxer)
        {
            try { if (File.Exists(Fitxer)) { Dictionary<string, object> d = Json(File.ReadAllText(Fitxer, Encoding.UTF8)) as Dictionary<string, object>; if (d != null) return d; } }
            catch { }
            return new Dictionary<string, object>();
        }
    }
    static void Desa(Dictionary<string, object> a)
    {
        lock (lkFitxer) File.WriteAllText(Fitxer, CasaServidor.ToJson(a), new UTF8Encoding(false));
    }
    static bool Configurat(Dictionary<string, object> a) { return S(a, "userId") != "" && S(a, "passToken") != ""; }

    // ---------- HTTP ----------
    class Resposta { public int codi; public byte[] cos; public string galetes = "", desti = ""; public string Text { get { return Encoding.UTF8.GetString(cos); } } }
    static Resposta Http(string metode, string url, string galetes, string agent, string formulari, Dictionary<string, string> caps, int ms)
    {
        HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
        rq.Method = metode; rq.Timeout = ms; rq.ReadWriteTimeout = ms; rq.AllowAutoRedirect = false;
        if (!string.IsNullOrEmpty(agent)) rq.UserAgent = agent;
        if (!string.IsNullOrEmpty(galetes)) rq.Headers["Cookie"] = galetes;
        if (caps != null) foreach (KeyValuePair<string, string> c in caps) rq.Headers[c.Key] = c.Value;
        if (formulari != null)
        {
            rq.ContentType = "application/x-www-form-urlencoded";
            byte[] b = Encoding.UTF8.GetBytes(formulari);
            rq.ContentLength = b.Length;
            using (Stream s = rq.GetRequestStream()) s.Write(b, 0, b.Length);
        }
        HttpWebResponse rs;
        try { rs = (HttpWebResponse)rq.GetResponse(); }
        catch (WebException e) { rs = e.Response as HttpWebResponse; if (rs == null) throw; }
        using (rs)
        using (Stream s = rs.GetResponseStream())
        using (MemoryStream m = new MemoryStream())
        {
            s.CopyTo(m);
            Resposta r = new Resposta();
            r.codi = (int)rs.StatusCode; r.cos = m.ToArray();
            r.galetes = rs.Headers["Set-Cookie"] ?? ""; r.desti = rs.Headers["Location"] ?? "";
            return r;
        }
    }
    static string Galeta(string setCookie, string nom)
    {
        Match m = Regex.Match(setCookie, "(?:^|[,;\\s])" + Regex.Escape(nom) + "=([^;,]+)");
        return m.Success ? m.Groups[1].Value.Trim().Trim('"') : "";
    }
    // Les respostes del compte comencen amb &&&START&&&
    static Dictionary<string, object> JsonCompte(string t)
    {
        Dictionary<string, object> d = null;
        try { d = Json(t.Replace("&&&START&&&", "")) as Dictionary<string, object>; } catch { }
        if (d == null) throw new Exception("Resposta estranya de Xiaomi");
        return d;
    }

    // ---------- Entrar amb el codi QR ----------
    static void Entra()
    {
        string disp = Aleatori(16, 'A', 26), agent = "Android-7.1.1-1.0.0-ONEPLUS A3010-136-" + disp + " APP/xiaomi.smarthome APPV/62830";
        string url = BaseCompte + "/longPolling/loginUrl?_qrsize=480&qs=%253Fsid%253Dxiaomiio%2526_json%253Dtrue&callback=" + Uri.EscapeDataString("https://sts.api.io.mi.com/sts") +
            "&_hasLogo=false&sid=xiaomiio&serviceParam=&_locale=en_GB&_dc=" + Millis();
        Dictionary<string, object> d = JsonCompte(Http("GET", url, "deviceId=" + disp + "; sdkVersion=3.8.6", agent, null, null, 20000).Text);
        string qr = S(d, "qr"), lp = S(d, "lp");
        if (qr == "" || lp == "") throw new Exception("Xiaomi no ha donat cap codi QR");
        Resposta im = Http("GET", qr, null, agent, null, null, 20000);
        if (im.codi != 200 || im.cos.Length < 100) throw new Exception("Xiaomi no ha donat cap codi QR");
        string tipus = im.cos[0] == 0x89 ? "image/png" : "image/jpeg";
        int segons; if (!int.TryParse(S(d, "timeout"), out segons) || segons < 30 || segons > 900) segons = 300;
        int gen;
        lock (lk)
        {
            gen = ++genLogin; loginEstat = "espera"; loginError = "";
            loginUrl = S(d, "loginUrl"); loginQr = "data:" + tipus + ";base64," + Convert.ToBase64String(im.cos);
        }
        Thread t = new Thread(delegate ()
        {
            try { EsperaEscaneig(gen, lp, segons, disp, agent); }
            catch (Exception e)
            {
                Console.WriteLine("  Mi Home: " + e.Message);
                lock (lk) if (gen == genLogin) { loginEstat = "error"; loginError = e.Message; loginQr = ""; }
            }
        });
        t.IsBackground = true; t.Start();
    }
    static void EsperaEscaneig(int gen, string lp, int segons, string disp, string agent)
    {
        DateTime fi = DateTime.Now.AddSeconds(segons);
        Dictionary<string, object> d = null;
        while (d == null)
        {
            if (gen != genLogin) return;
            if (DateTime.Now > fi) throw new Exception("El codi QR ha caducat: demana'n un altre.");
            try
            {
                Resposta r = Http("GET", lp, "deviceId=" + disp, agent, null, null, 25000);
                if (r.codi == 200 && r.cos.Length > 0) d = JsonCompte(r.Text); else Thread.Sleep(2000);
            }
            catch (WebException e) { if (e.Status != WebExceptionStatus.Timeout) Thread.Sleep(2000); }
        }
        if (S(d, "ssecurity") == "" || S(d, "passToken") == "" || S(d, "location") == "") throw new Exception("Xiaomi no ha deixat entrar" + (S(d, "desc") != "" ? ": " + S(d, "desc") : ""));
        if (gen != genLogin) return;
        Dictionary<string, object> a = CasaServidor.Dic("userId", S(d, "userId"), "passToken", S(d, "passToken"), "ssecurity", S(d, "ssecurity"), "deviceId", disp, "agent", agent);
        a["serviceToken"] = DemanaServei(S(d, "location"), S(d, "nonce"), S(d, "ssecurity"), agent);
        lock (lk)
        {
            if (gen != genLogin) return;
            loginEstat = "llista"; loginQr = "";
            disps = new List<Disp>(); caducada = false; renovaNo = DateTime.MinValue;
            Desa(a);
        }
        Llista(true);
        lock (lk) if (gen == genLogin) loginEstat = "fet";
        Console.WriteLine("  Mi Home: connectat");
    }
    // L'adreca que dona el compte canvia les credencials per la galeta del servei
    static string DemanaServei(string desti, string nonce, string ssecurity, string agent)
    {
        for (int prova = 0; prova < 2; prova++)
        {
            string url = desti;
            if (prova == 1)
            {
                if (nonce == "") break;
                using (SHA1 h = SHA1.Create()) url += (url.IndexOf('?') < 0 ? "?" : "&") + "clientSign=" + Uri.EscapeDataString(Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes("nonce=" + nonce + "&" + ssecurity))));
            }
            for (int salt = 0; salt < 6 && url != ""; salt++)
            {
                Uri u = new Uri(url);
                if (!Proves && (u.Scheme != "https" || !(u.Host.EndsWith(".mi.com") || u.Host.EndsWith(".xiaomi.com")))) throw new Exception("Resposta estranya de Xiaomi");
                Resposta r = Http("GET", url, null, agent, null, null, 20000);
                string g = Galeta(r.galetes, "serviceToken");
                if (g != "" && g != "EXPIRED") return g;
                url = r.desti == "" ? "" : new Uri(u, r.desti).ToString();
            }
        }
        throw new Exception("Xiaomi no ha deixat entrar");
    }
    // Quan la galeta del servei caduca, se'n demana una altra amb el passToken, sense tornar a escanejar
    static void Renova(string vella)
    {
        lock (lkSessio)
        {
            Dictionary<string, object> a = Ajustos();
            if (!Configurat(a)) throw new Caducat();
            if (S(a, "serviceToken") != vella) return;   // ja ho ha fet un altre fil
            if (DateTime.Now < renovaNo) throw new Caducat();
            renovaNo = DateTime.Now.AddMinutes(10);
            Dictionary<string, object> d = JsonCompte(Http("GET", BaseCompte + "/pass/serviceLogin?sid=xiaomiio&_json=true",
                "sdkVersion=3.8.6; deviceId=" + S(a, "deviceId") + "; userId=" + S(a, "userId") + "; passToken=" + S(a, "passToken"), S(a, "agent"), null, null, 20000).Text);
            if (S(d, "code") != "0" || S(d, "ssecurity") == "" || S(d, "location") == "") { lock (lk) caducada = true; throw new Caducat(); }
            string st = DemanaServei(S(d, "location"), S(d, "nonce"), S(d, "ssecurity"), S(a, "agent"));
            // es torna a llegir: mentrestant s'ha pogut treure el compte o entrar-ne un altre
            Dictionary<string, object> b = Ajustos();
            if (S(b, "userId") != S(a, "userId") || S(b, "serviceToken") != vella) return;
            b["ssecurity"] = S(d, "ssecurity"); b["serviceToken"] = st;
            if (S(d, "passToken") != "") b["passToken"] = S(d, "passToken");
            Desa(b);
            lock (lk) caducada = false;
            renovaNo = DateTime.MinValue;
        }
    }
    static string Millis() { return ((long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds).ToString(CultureInfo.InvariantCulture); }
    static byte[] Bytes(int n) { byte[] b = new byte[n]; using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b); return b; }
    static string Aleatori(int n, char des, int quants) { StringBuilder sb = new StringBuilder(); foreach (byte b in Bytes(n)) sb.Append((char)(des + b % quants)); return sb.ToString(); }

    // ---------- API del nuvol (xifrada amb RC4) ----------
    static byte[] Rc4(byte[] clau, byte[] dades)
    {
        byte[] s = new byte[256], o = new byte[dades.Length];
        int i, j = 0; byte t;
        for (i = 0; i < 256; i++) s[i] = (byte)i;
        for (i = 0; i < 256; i++) { j = (j + s[i] + clau[i % clau.Length]) & 255; t = s[i]; s[i] = s[j]; s[j] = t; }
        i = 0; j = 0;
        for (int k = -1024; k < dades.Length; k++)   // els primers 1024 bytes es descarten
        {
            i = (i + 1) & 255; j = (j + s[i]) & 255; t = s[i]; s[i] = s[j]; s[j] = t;
            if (k >= 0) o[k] = (byte)(dades[k] ^ s[(s[i] + s[j]) & 255]);
        }
        return o;
    }
    static string Signa(string cami, List<KeyValuePair<string, string>> ps, string clau)
    {
        StringBuilder sb = new StringBuilder("POST&" + cami);
        foreach (KeyValuePair<string, string> p in ps) sb.Append('&').Append(p.Key).Append('=').Append(p.Value);
        sb.Append('&').Append(clau);
        using (SHA1 h = SHA1.Create()) return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
    }
    static string Codifica(string s)   // Uri.EscapeDataString te un limit de llargada
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < s.Length; i += 20000) sb.Append(Uri.EscapeDataString(s.Substring(i, Math.Min(20000, s.Length - i))));
        return sb.ToString();
    }
    static Dictionary<string, object> Nuvol(string regio, string cami, object dades)
    {
        for (int prova = 0; ; prova++)
        {
            Dictionary<string, object> a = Ajustos();
            if (!Configurat(a)) throw new Exception("Mi Home no est\u00e0 configurat");
            string st = S(a, "serviceToken"), ss = S(a, "ssecurity");
            bool caduc = st == "" || ss == "";
            if (!caduc)
            {
                List<byte> n = new List<byte>(Bytes(8));
                int minuts = (int)((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMinutes);
                n.Add((byte)(minuts >> 24)); n.Add((byte)(minuts >> 16)); n.Add((byte)(minuts >> 8)); n.Add((byte)minuts);
                string nonce = Convert.ToBase64String(n.ToArray());
                List<byte> x = new List<byte>(Convert.FromBase64String(ss)); x.AddRange(n);
                byte[] clau; using (SHA256 h = SHA256.Create()) clau = h.ComputeHash(x.ToArray());
                string clau64 = Convert.ToBase64String(clau);
                List<KeyValuePair<string, string>> ps = new List<KeyValuePair<string, string>>(), xs = new List<KeyValuePair<string, string>>();
                ps.Add(new KeyValuePair<string, string>("data", CasaServidor.ToJson(dades)));
                ps.Add(new KeyValuePair<string, string>("rc4_hash__", Signa(cami, ps, clau64)));
                foreach (KeyValuePair<string, string> p in ps) xs.Add(new KeyValuePair<string, string>(p.Key, Convert.ToBase64String(Rc4(clau, Encoding.UTF8.GetBytes(p.Value)))));
                xs.Add(new KeyValuePair<string, string>("signature", Signa(cami, xs, clau64)));
                xs.Add(new KeyValuePair<string, string>("ssecurity", ss));
                xs.Add(new KeyValuePair<string, string>("_nonce", nonce));
                StringBuilder f = new StringBuilder();
                foreach (KeyValuePair<string, string> p in xs) { if (f.Length > 0) f.Append('&'); f.Append(p.Key).Append('=').Append(Codifica(p.Value)); }
                Dictionary<string, string> caps = new Dictionary<string, string>();
                caps["Accept-Encoding"] = "identity"; caps["x-xiaomi-protocal-flag-cli"] = "PROTOCAL-HTTP2"; caps["MIOT-ENCRYPT-ALGORITHM"] = "ENCRYPT-RC4";
                Resposta r = Http("POST", string.Format(BaseApi, regio == "cn" ? "" : regio + ".") + cami,
                    "userId=" + S(a, "userId") + "; yetAnotherServiceToken=" + st + "; serviceToken=" + st + "; locale=en_GB; timezone=GMT+00:00; is_daylight=0; dst_offset=0; channel=MI_APP_STORE",
                    S(a, "agent"), f.ToString(), caps, 15000);
                if (r.codi == 401) caduc = true;
                else
                {
                    string t = r.Text.Trim();
                    Dictionary<string, object> d = null;
                    try { d = Json(t.StartsWith("{") ? t : Encoding.UTF8.GetString(Rc4(clau, Convert.FromBase64String(t)))) as Dictionary<string, object>; } catch { }
                    if (d == null) throw new Exception("Xiaomi: error " + r.codi);
                    string codi = S(d, "code"), msg = S(d, "message");
                    if (codi == "2" || codi == "3" || msg.Contains("auth err") || msg == "SERVICETOKEN_EXPIRED" || msg == "invalid signature") caduc = true;
                    else if (codi != "0" && codi != "") throw new Exception("Xiaomi: " + (msg != "" ? msg : "error") + " (" + codi + ")");
                    else return d;
                }
            }
            if (caduc && prova > 0) { lock (lk) caducada = true; throw new Caducat(); }
            Renova(st);
        }
    }

    // ---------- Llista d'aparells ----------
    static void Llista(bool totes)
    {
        lock (lk) { if (llistant) return; llistant = true; }
        try
        {
            Dictionary<string, object> a = Ajustos();
            string compte = S(a, "userId");
            List<string> regions = new List<string>();
            // (fins a la 4.57.1 es desaven tambe les regions velles: es tornen a mirar totes un cop)
            if (!totes && S(a, "triaRegio") == "2") foreach (object r in L(a, "regions")) regions.Add(Convert.ToString(r));
            if (regions.Count == 0) regions.AddRange(Regions);
            Dictionary<string, List<Dictionary<string, object>>> perRegio = new Dictionary<string, List<Dictionary<string, object>>>();
            List<string> fallades = new List<string>();
            Exception err = null;
            foreach (string reg in regions)
            {
                try { perRegio[reg] = LlistaRegio(reg, compte); }
                catch (Caducat) { throw; }
                catch (Exception e) { err = e; fallades.Add(reg); Console.WriteLine("  Mi Home: regi\u00f3 " + reg + ": " + e.Message); }
            }
            if (perRegio.Count == 0 && err != null) throw err;
            List<Disp> nous = new List<Disp>(), abansL;
            lock (lk) abansL = disps ?? DeFitxer(a);
            // si falla la regio d'algun aparell que ja teniem, la llista no es toca fins que torni a respondre
            if (abansL.Exists(delegate (Disp x) { return fallades.Contains(x.regio); })) throw err;
            // Un mateix aparell pot constar a dues regions (si algun cop s'ha canviat la de l'app): el registre vell hi queda,
            // desconnectat i amb el nom d'abans. Mana la regio que te mes aparells connectats.
            List<string> ordreR = new List<string>(perRegio.Keys);
            ordreR.Sort(delegate (string x, string y) { int c = Connectats(perRegio[y]).CompareTo(Connectats(perRegio[x])); return c != 0 ? c : regions.IndexOf(x).CompareTo(regions.IndexOf(y)); });
            bool algunConnectat = ordreR.Count > 0 && Connectats(perRegio[ordreR[0]]) > 0;
            Dictionary<string, Dictionary<string, object>> tots = new Dictionary<string, Dictionary<string, object>>();
            List<string> ambAparells = new List<string>(), ordre = new List<string>();
            foreach (string reg in ordreR)
            {
                if (algunConnectat && Connectats(perRegio[reg]) == 0) continue;   // una regio on tot esta desconnectat son registres vells
                foreach (Dictionary<string, object> d in perRegio[reg])
                {
                    string did = S(d, "did");
                    Dictionary<string, object> hi;
                    if (did == "") continue;
                    if (tots.TryGetValue(did, out hi)) { if (Cert(S(hi, "isOnline")) || !Cert(S(d, "isOnline"))) continue; } else ordre.Add(did);
                    d["regio"] = reg; tots[did] = d;
                }
            }
            foreach (string did in ordre) { nous.Add(Crea(tots[did], abansL)); if (!ambAparells.Contains(S(tots[did], "regio"))) ambAparells.Add(S(tots[did], "regio")); }
            foreach (Disp v in nous) CarregaFitxa(v.model);
            lock (lkCarrega) cataleg = null;
            List<object> desat = new List<object>();
            foreach (Disp v in nous) desat.Add(CasaServidor.Dic("did", v.did, "name", v.nom, "token", v.token, "localip", v.ip, "model", v.model, "regio", v.regio, "fill", v.fill));
            lock (lk)
            {
                Dictionary<string, object> b = Ajustos();
                if (S(b, "userId") != compte) return;   // s'ha tret el compte mentrestant
                b["aparells"] = desat;
                if (ambAparells.Count > 0 && algunConnectat && err == null) b["regions"] = ambAparells; else b.Remove("regions");
                b["triaRegio"] = 2;
                Desa(b);
                senseResposta = fallades; disps = nous; llistaData = DateTime.Now; estatData = DateTime.MinValue; nuvolData = DateTime.MinValue;
            }
        }
        finally { lock (lk) llistant = false; }
    }
    static int Connectats(List<Dictionary<string, object>> l)
    {
        HashSet<string> h = new HashSet<string>();
        foreach (Dictionary<string, object> d in l) if (Cert(S(d, "isOnline"))) h.Add(S(d, "did"));
        return h.Count;
    }
    static List<Dictionary<string, object>> LlistaRegio(string reg, string compte)
    {
        List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
        Exception err = null; bool algun = false;
        try
        {
            Dictionary<string, object> r = Nuvol(reg, "/home/device_list", CasaServidor.Dic("getVirtualModel", false, "getHuamiDevices", 0, "get_split_device", false, "support_smart_home", true));
            algun = true;
            foreach (object o in L(D(r, "result"), "list")) if (o is Dictionary<string, object>) l.Add((Dictionary<string, object>)o);
        }
        catch (Caducat) { throw; }
        catch (Exception e) { err = e; }
        // les cases, amb les compartides: hi ha comptes on la llista general no ho dona tot
        try
        {
            Dictionary<string, object> h = D(Nuvol(reg, "/v2/homeroom/gethome", CasaServidor.Dic("fg", true, "fetch_share", true, "fetch_share_dev", true, "limit", 300, "app_ver", 7)), "result");
            algun = true;
            List<object> cases = new List<object>(L(h, "homelist")); cases.AddRange(L(h, "share_home_list"));
            foreach (object o in cases)
            {
                Dictionary<string, object> c = o as Dictionary<string, object>;
                long id, amo;
                if (!long.TryParse(S(c, "id"), out id)) continue;
                if (!long.TryParse(S(c, "uid"), out amo) && !long.TryParse(compte, out amo)) continue;
                Dictionary<string, object> r = D(Nuvol(reg, "/v2/home/home_device_list", CasaServidor.Dic("home_owner", amo, "home_id", id, "limit", 200, "get_split_device", false, "support_smart_home", true)), "result");
                foreach (object x in L(r, "device_info")) if (x is Dictionary<string, object>) l.Add((Dictionary<string, object>)x);
            }
        }
        catch (Caducat) { throw; }
        catch (Exception e) { err = e; }
        if (!algun && err != null) throw err;
        return l;
    }
    static Disp Crea(Dictionary<string, object> d, List<Disp> abans)
    {
        Disp v = null;
        string did = S(d, "did");
        if (abans != null) foreach (Disp x in abans) if (x.did == did) v = x;
        if (v == null) v = new Disp();
        string ip = S(d, "localip"), tk = S(d, "token").ToLowerInvariant();
        lock (lk)
        {
            if (v.ip != ip || v.token != tk || v.regio != S(d, "regio")) { v.senseXarxaFins = DateTime.MinValue; v.nomesNuvol = false; }
            v.did = did; v.nom = S(d, "name") == "" ? S(d, "model") : S(d, "name"); v.token = tk; v.ip = ip; v.model = S(d, "model"); v.regio = S(d, "regio");
            v.fill = Cert(S(d, "fill")) || S(d, "parent_id") != "";
            if (d.ContainsKey("isOnline")) v.nuvolOnline = Cert(S(d, "isOnline"));
        }
        return v;
    }
    static List<Disp> DeFitxer(Dictionary<string, object> a)
    {
        List<Disp> l = new List<Disp>();
        foreach (object o in L(a, "aparells")) if (o is Dictionary<string, object>) l.Add(Crea((Dictionary<string, object>)o, null));
        return l;
    }

    // ---------- Que sap fer cada model (miot-spec.org), desat a dades ----------
    static readonly object lkCarrega = new object();
    static string cataleg; static DateTime catalegData = DateTime.MinValue;
    static void CarregaFitxa(string model)
    {
        lock (lkCarrega)   // baixar-la pot trigar: el diccionari nomes es bloqueja un moment
        {
            if (model == "") return;
            lock (fitxes) if (fitxes.ContainsKey(model)) return;
            Dictionary<string, object> desades = null;
            try { if (File.Exists(FitxerFitxes)) desades = Json(File.ReadAllText(FitxerFitxes, Encoding.UTF8)) as Dictionary<string, object>; } catch { }
            if (desades == null) desades = new Dictionary<string, object>();
            Dictionary<string, object> sp = D(desades, model);
            if (sp == null)
            {
                DateTime f;
                if (fitxaFallada.TryGetValue(model, out f) && (DateTime.Now - f).TotalMinutes < 30) return;
                try
                {
                    if (cataleg == null || (DateTime.Now - catalegData).TotalMinutes > 10) { cataleg = Http("GET", BaseFitxes + "/instances?status=all", null, "Hearth", null, null, 60000).Text; catalegData = DateTime.Now; }
                    string urn = Urn(cataleg, model);
                    if (urn == "") throw new Exception("model sense fitxa");
                    sp = Json(Http("GET", BaseFitxes + "/instance?type=" + Uri.EscapeDataString(urn), null, "Hearth", null, null, 30000).Text) as Dictionary<string, object>;
                    if (L(sp, "services").Length == 0) throw new Exception("fitxa buida");
                    desades[model] = sp;
                    File.WriteAllText(FitxerFitxes, CasaServidor.ToJson(desades), new UTF8Encoding(false));
                }
                catch (Exception e) { fitxaFallada[model] = DateTime.Now; Console.WriteLine("  Mi Home: " + model + ": " + e.Message); return; }
            }
            try { Fitxa fx = LlegeixFitxa(sp); lock (fitxes) fitxes[model] = fx; } catch (Exception e) { fitxaFallada[model] = DateTime.Now; Console.WriteLine("  Mi Home: " + model + ": " + e.Message); }
        }
    }
    // Al cataleg (uns 4 MB) hi ha {"status":"released","model":"...","version":1,"type":"urn:..."}: la versio publicada mes alta
    static string Urn(string t, string model)
    {
        string urn = ""; double millor = -1;
        foreach (Match m in Regex.Matches(t, "\"model\"\\s*:\\s*\"" + Regex.Escape(model) + "\""))
        {
            int a = t.LastIndexOf('{', m.Index), b = t.IndexOf('}', m.Index);
            if (a < 0 || b < 0) continue;
            Dictionary<string, object> d = null;
            try { d = Json(t.Substring(a, b - a + 1)) as Dictionary<string, object>; } catch { }
            if (d == null || S(d, "type") == "") continue;
            double v = Num(S(d, "version") == "" ? "0" : S(d, "version")) + (S(d, "status") == "released" ? 100000 : 0);
            if (v > millor) { millor = v; urn = S(d, "type"); }
        }
        return urn;
    }
    static string NomUrn(string urn) { string[] p = urn.Split(':'); return p.Length > 3 ? p[3] : ""; }
    static Fitxa LlegeixFitxa(Dictionary<string, object> sp)
    {
        Fitxa f = new Fitxa();
        string tipus = NomUrn(S(sp, "type"));
        f.cat = tipus == "light" ? "dj" : tipus == "outlet" ? "cz" : tipus == "switch" || tipus == "relay" ? "kg" : tipus == "temperature-humidity-sensor" ? "wsdcg" : tipus.EndsWith("sensor") ? "ldcg" : "mi";
        List<Prop> botons = new List<Prop>(); Prop altre = null; bool llum = false;
        foreach (object so in L(sp, "services"))
        {
            Dictionary<string, object> s = so as Dictionary<string, object>;
            string ns = NomUrn(S(s, "type"));
            bool esLlum = ns == "light", esBoto = ns == "switch" || ns == "outlet" || ns == "usb-switch", ambient = ns.EndsWith("sensor") || ns == "environment";
            foreach (object po in L(s, "properties"))
            {
                Dictionary<string, object> p = po as Dictionary<string, object>;
                string np = NomUrn(S(p, "type"));
                bool llegir = false, escriure = false;
                foreach (object x in L(p, "access")) { if (Convert.ToString(x) == "read") llegir = true; if (Convert.ToString(x) == "write") escriure = true; }
                if (!llegir) continue;
                Prop q = new Prop();
                q.siid = (int)Num(S(s, "iid")); q.piid = (int)Num(S(p, "iid")); q.min = 0; q.max = 100; q.pas = 1; q.unitat = S(p, "unit");
                object[] rang = L(p, "value-range");
                if (rang.Length >= 2) { q.min = Num(rang[0]); q.max = Num(rang[1]); if (rang.Length > 2 && Num(rang[2]) > 0) q.pas = Num(rang[2]); }
                if (np == "on" && escriure)
                {
                    q.tipus = "bool";
                    if (esLlum && !llum) { llum = true; q.codi = "switch_led"; f.props.Add(q); }
                    else if (esBoto) botons.Add(q);
                    else if (altre == null && ns != "indicator-light" && !esLlum) altre = q;
                    continue;
                }
                if (esLlum && escriure && rang.Length >= 2 && q.max > q.min)
                {
                    if (np == "brightness") { q.codi = "bright_value_v2"; q.tipus = "brillo"; }
                    else if (np == "color-temperature") { q.codi = "temp_value_v2"; q.tipus = "num"; }
                    else if (np == "color") { q.codi = "colour_rgb"; q.tipus = "num"; }
                }
                else if (ambient && np == "temperature") { q.codi = "va_temperature"; q.tipus = "x10"; }
                else if (ambient && np == "relative-humidity") { q.codi = "va_humidity"; q.tipus = "lectura"; }
                else if (ambient && np == "pm2.5-density") { q.codi = "pm25_value"; q.tipus = "lectura"; }
                else if (np == "battery-level") { q.codi = "battery_percentage"; q.tipus = "lectura"; }
                else if (np == "electric-power") { q.codi = "cur_power"; q.tipus = "x10"; }
                if (q.codi != null && !f.props.Exists(delegate (Prop z) { return z.codi == q.codi; })) f.props.Add(q);
            }
        }
        if (botons.Count == 0 && !llum && altre != null) botons.Add(altre);
        for (int i = 0; i < botons.Count && i < 4; i++) { botons[i].codi = botons.Count == 1 ? "switch" : "switch_" + (i + 1); f.props.Insert(i, botons[i]); }
        return f;
    }
    static Fitxa FitxaDe(Disp d) { Fitxa f; lock (fitxes) return fitxes.TryGetValue(d.model, out f) ? f : null; }

    // ---------- valors: de Xiaomi a la forma de les rajoles, i a l'inreves ----------
    static object CapACasa(Prop p, object v)
    {
        if (v == null) return null;
        if (p.tipus == "bool") return v is bool ? v : (object)(Num(v) != 0);
        double n = Num(v);
        if (p.tipus == "brillo") return (int)Math.Round(10 + 990 * Math.Max(0, Math.Min(1, (n - p.min) / (p.max - p.min))));
        if (p.tipus == "x10") return (int)Math.Round(n * 10);
        return (int)Math.Round(n);
    }
    static object CapAXiaomi(Prop p, object v)
    {
        if (p.tipus == "bool") return v is bool ? (bool)v : Num(v) != 0;
        double n = Num(v);
        if (p.tipus == "brillo") n = p.min + (n - 10) / 990 * (p.max - p.min);
        n = p.min + Math.Round((Math.Max(p.min, Math.Min(p.max, n)) - p.min) / p.pas) * p.pas;
        return (int)Math.Round(n);
    }

    // ---------- Per la xarxa de casa: miIO (UDP 54321, AES amb la clau de l'aparell) ----------
    static bool TeXarxa(Disp d)
    {
        IPAddress ip;
        if (d.fill || d.nomesNuvol || DateTime.Now < d.senseXarxaFins || !Regex.IsMatch(d.token ?? "", "^[0-9a-f]{32}$") || !IPAddress.TryParse(d.ip ?? "", out ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (Proves && b[0] == 127);
    }
    static byte[] Md5(params byte[][] parts)
    {
        using (MD5 h = MD5.Create()) { List<byte> l = new List<byte>(); foreach (byte[] p in parts) l.AddRange(p); return h.ComputeHash(l.ToArray()); }
    }
    static byte[] Aes(byte[] token, byte[] dades, bool xifra)
    {
        byte[] clau = Md5(token), iv = Md5(clau, token);
        using (RijndaelManaged a = new RijndaelManaged())
        {
            a.KeySize = 128; a.BlockSize = 128; a.Mode = CipherMode.CBC; a.Padding = PaddingMode.PKCS7;
            using (ICryptoTransform t = xifra ? a.CreateEncryptor(clau, iv) : a.CreateDecryptor(clau, iv)) return t.TransformFinalBlock(dades, 0, dades.Length);
        }
    }
    static object[] Xarxa(Disp d, string metode, object parametres)
    {
        byte[] token = new byte[16];
        for (int i = 0; i < 16; i++) token[i] = Convert.ToByte(d.token.Substring(i * 2, 2), 16);
        lock (d.lkXarxa)
        using (UdpClient u = new UdpClient(AddressFamily.InterNetwork))
        {
            u.Connect(IPAddress.Parse(d.ip), 54321);
            IPEndPoint de = new IPEndPoint(IPAddress.Any, 0);
            byte[] hola = new byte[32], r = null;
            for (int i = 4; i < 32; i++) hola[i] = 0xff;
            hola[0] = 0x21; hola[1] = 0x31; hola[2] = 0; hola[3] = 32;
            for (int i = 0; i < 3 && r == null; i++)
            {
                u.Client.ReceiveTimeout = 600;
                try { u.Send(hola, 32); byte[] x = u.Receive(ref de); if (x.Length == 32 && x[0] == 0x21 && x[1] == 0x31) r = x; }
                catch (SocketException) { }
            }
            if (r == null) throw new TimeoutException("no respon per la xarxa");
            byte[] aparell = { r[8], r[9], r[10], r[11] };
            uint segell = (uint)(r[12] << 24 | r[13] << 16 | r[14] << 8 | r[15]);
            for (int prova = 0; prova < 2; prova++)
            {
                int id = Interlocked.Increment(ref comptador) & 0x7fffffff;
                segell++;
                byte[] cos = Aes(token, Encoding.UTF8.GetBytes(CasaServidor.ToJson(CasaServidor.Dic("id", id, "method", metode, "params", parametres))), true);
                byte[] cap = { 0x21, 0x31, (byte)((cos.Length + 32) >> 8), (byte)(cos.Length + 32), 0, 0, 0, 0, aparell[0], aparell[1], aparell[2], aparell[3], (byte)(segell >> 24), (byte)(segell >> 16), (byte)(segell >> 8), (byte)segell };
                byte[] suma = Md5(cap, token, cos), p = new byte[32 + cos.Length];
                Buffer.BlockCopy(cap, 0, p, 0, 16); Buffer.BlockCopy(suma, 0, p, 16, 16); Buffer.BlockCopy(cos, 0, p, 32, cos.Length);
                try
                {
                    u.Send(p, p.Length);
                    DateTime fi = DateTime.Now.AddMilliseconds(1800);
                    while (true)
                    {
                        int queda = (int)(fi - DateTime.Now).TotalMilliseconds;
                        if (queda <= 0) break;
                        u.Client.ReceiveTimeout = queda;
                        byte[] x = u.Receive(ref de);
                        if (x.Length <= 32) continue;
                        byte[] c = new byte[x.Length - 32]; Buffer.BlockCopy(x, 32, c, 0, c.Length);
                        Dictionary<string, object> j;
                        try { j = Json(Encoding.UTF8.GetString(Aes(token, c, false)).TrimEnd('\0', ' ', '\n', '\r')) as Dictionary<string, object>; }
                        catch { throw new NoHoSap("resposta il\u00b7legible"); }
                        if (S(j, "id") != id.ToString()) continue;
                        if (j.ContainsKey("error")) throw new NoHoSap(CasaServidor.ToJson(j["error"]));
                        object[] res = j.ContainsKey("result") ? j["result"] as object[] : null;
                        if (res == null || res.Length == 0 || !(res[0] is Dictionary<string, object>)) throw new NoHoSap("resposta antiga");
                        return res;
                    }
                }
                catch (SocketException) { }
            }
            throw new TimeoutException("no respon per la xarxa");
        }
    }

    // ---------- Llegir l'estat ----------
    static List<object> Demanda(Disp d, Fitxa f)
    {
        List<object> l = new List<object>();
        foreach (Prop p in f.props) l.Add(CasaServidor.Dic("did", d.did, "siid", p.siid, "piid", p.piid));
        return l;
    }
    static int Aplica(Disp d, Fitxa f, Dictionary<string, object> r)
    {
        // torna 1 si hi ha valor, 0 si no; -1 si l'aparell esta desconnectat
        string codi = S(r, "code");
        if (codi == "-704042011" || codi == "-704090001") return -1;
        if ((codi != "0" && codi != "" && codi != "1") || !r.ContainsKey("value")) return 0;
        foreach (Prop p in f.props) if (p.siid.ToString() == S(r, "siid") && p.piid.ToString() == S(r, "piid"))
            {
                object v = CapACasa(p, r["value"]);
                if (v == null) return 0;
                lock (lk)
                {
                    KeyValuePair<DateTime, object> dem;
                    if (d.demanat.TryGetValue(p.codi, out dem)) { if (DateTime.Now < dem.Key) v = dem.Value; else d.demanat.Remove(p.codi); }
                    d.vals[p.codi] = v;
                }
                return 1;
            }
        return 0;
    }
    static void Refresca(bool fresc)
    {
        lock (lkRefresca)
        {
            if ((DateTime.Now - estatData).TotalSeconds < (fresc ? 1 : 5)) return;
            List<Disp> l; lock (lk) l = new List<Disp>(disps ?? new List<Disp>());
            List<Disp> nuvol = new List<Disp>();
            List<Thread> fils = new List<Thread>();
            foreach (Disp d0 in l)
            {
                Disp d = d0; Fitxa f = FitxaDe(d);
                if (f == null || f.props.Count == 0) { lock (lk) { d.online = d.nuvolOnline; d.perXarxa = false; } continue; }
                if (!TeXarxa(d)) { lock (nuvol) nuvol.Add(d); continue; }
                Thread t = new Thread(delegate ()
                {
                    try
                    {
                        List<object> dem = Demanda(d, f); int be = 0;
                        for (int i = 0; i < dem.Count; i += 12)
                            foreach (object o in Xarxa(d, "get_properties", dem.GetRange(i, Math.Min(12, dem.Count - i)))) if (Aplica(d, f, o as Dictionary<string, object>) > 0) be++;
                        if (be == 0) throw new NoHoSap("sense valors");
                        lock (lk) { d.online = true; d.perXarxa = true; }
                        return;
                    }
                    catch (NoHoSap) { lock (lk) d.nomesNuvol = true; }
                    catch { lock (lk) d.senseXarxaFins = DateTime.Now.AddMinutes(5); }
                    lock (nuvol) nuvol.Add(d);
                });
                t.IsBackground = true; t.Start(); fils.Add(t);
            }
            foreach (Thread t in fils) t.Join(8000);
            // la resta, pel nuvol (cada 15 s com a molt, o de seguida despres d'una ordre)
            List<Disp> perNuvol; lock (nuvol) perNuvol = new List<Disp>(nuvol);
            bool toca = fresc || (DateTime.Now - nuvolData).TotalSeconds >= 15 || perNuvol.Exists(delegate (Disp x) { return x.perXarxa || x.vals.Count == 0; });
            if (perNuvol.Count > 0 && toca)
            {
                nuvolData = DateTime.Now;
                Dictionary<string, List<Disp>> regs = new Dictionary<string, List<Disp>>();
                foreach (Disp d in perNuvol) { List<Disp> g; if (!regs.TryGetValue(d.regio, out g)) regs[d.regio] = g = new List<Disp>(); g.Add(d); }
                foreach (KeyValuePair<string, List<Disp>> g in regs)
                    try { RefrescaNuvol(g.Key, g.Value); }
                    catch (Exception e)
                    {
                        // sense nuvol no se'n sap res: es donen per desconnectats en lloc d'ensenyar un estat vell com si fos bo
                        Console.WriteLine("  Mi Home: " + e.Message);
                        lock (lk) foreach (Disp d in g.Value) { d.online = false; d.perXarxa = false; }
                    }
            }
            lock (lk) foreach (Disp d in l) d.llegit = true;
            estatData = DateTime.Now;
        }
    }
    static void RefrescaNuvol(string regio, List<Disp> l)
    {
        List<object> dem = new List<object>();
        foreach (Disp d in l) dem.AddRange(Demanda(d, FitxaDe(d)));
        Dictionary<string, int> estat = new Dictionary<string, int>();
        for (int i = 0; i < dem.Count; i += 100)
            foreach (object o in L(Nuvol(regio, "/miotspec/prop/get", CasaServidor.Dic("params", dem.GetRange(i, Math.Min(100, dem.Count - i)))), "result"))
            {
                Dictionary<string, object> r = o as Dictionary<string, object>;
                Disp d = l.Find(delegate (Disp x) { return x.did == S(r, "did"); });
                if (d == null) continue;
                int e = Aplica(d, FitxaDe(d), r), abans;
                if (!estat.TryGetValue(d.did, out abans) || e == -1 || (e == 1 && abans == 0)) estat[d.did] = e;
            }
        foreach (Disp d in l) { int e; lock (lk) { d.online = estat.TryGetValue(d.did, out e) && e == 1 && d.nuvolOnline; d.perXarxa = false; } }
    }
    static void Prepara(bool fresc)
    {
        bool cal, buida;
        lock (lk)
        {
            if (disps == null)
            {
                disps = DeFitxer(Ajustos());
                foreach (Disp d in disps) d.nuvolOnline = true;   // fins que arribi la llista
            }
            buida = disps.Count == 0;
            cal = !llistant && !caducada && (DateTime.Now - llistaData).TotalMinutes >= 5;
            if (cal) llistaData = DateTime.Now.AddMinutes(-4);    // si falla, es torna a provar d'aqui a un minut
        }
        if (cal)
        {
            if (buida) Llista(false);
            else ThreadPool.QueueUserWorkItem(delegate { try { Llista(false); } catch (Exception e) { Console.WriteLine("  Mi Home: " + e.Message); } });
        }
        List<Disp> l; lock (lk) l = new List<Disp>(disps);
        if (!llistant) foreach (Disp d in l) if (FitxaDe(d) == null) CarregaFitxa(d.model);
        Refresca(fresc);
    }

    // ---------- Ordres ----------
    static void Ordre(string id, string codi, object valor)
    {
        Disp d = Troba(id);
        Fitxa f = d == null ? null : FitxaDe(d);
        Prop p = f == null ? null : f.props.Find(delegate (Prop x) { return x.codi == codi; });
        if (p == null || p.tipus == "x10" || p.tipus == "lectura") throw new Exception("Aquest aparell no ho sap fer");
        object v = CapAXiaomi(p, valor);
        object[] ps = { CasaServidor.Dic("did", d.did, "siid", p.siid, "piid", p.piid, "value", v) };
        bool fet = false;
        if (TeXarxa(d))
        {
            try { fet = Acceptada(Xarxa(d, "set_properties", ps)); }
            catch (NoHoSap) { lock (lk) d.nomesNuvol = true; }
            catch (TimeoutException) { lock (lk) d.senseXarxaFins = DateTime.Now.AddMinutes(5); }
            catch (SocketException) { lock (lk) d.senseXarxaFins = DateTime.Now.AddMinutes(5); }
        }
        bool perNuvol = !fet;
        if (!fet && !Acceptada(L(Nuvol(d.regio, "/miotspec/prop/set", CasaServidor.Dic("params", ps)), "result"))) throw new Exception("L'aparell no ha respost");
        lock (lk)
        {
            object c = CapACasa(p, v);
            d.vals[codi] = c;
            if (perNuvol) d.demanat[codi] = new KeyValuePair<DateTime, object>(DateTime.Now.AddSeconds(4), c); else d.demanat.Remove(codi);
            estatData = DateTime.MinValue;
        }
    }
    static bool Acceptada(object[] r)
    {
        if (r == null || r.Length == 0) return false;
        string c = S(r[0] as Dictionary<string, object>, "code");
        return c == "0" || c == "1";
    }
    static Disp Troba(string id)
    {
        if (id.StartsWith("mi:")) id = id.Substring(3);
        lock (lk) { if (disps == null) disps = DeFitxer(Ajustos()); return disps.Find(delegate (Disp x) { return x.did == id; }); }
    }

    // ---------- API ----------
    static object Especificacions(Disp d)
    {
        List<object> est = new List<object>(), fun = new List<object>();
        Fitxa f = d == null ? null : FitxaDe(d);
        if (f != null) foreach (Prop p in f.props)
            {
                Dictionary<string, object> v;
                if (p.tipus == "bool") v = new Dictionary<string, object>();
                else if (p.tipus == "brillo") v = CasaServidor.Dic("min", 10, "max", 1000, "scale", 0, "step", 10);
                else if (p.codi == "temp_value_v2") v = CasaServidor.Dic("min", p.min, "max", p.max, "scale", 0, "step", p.unitat == "kelvin" ? Math.Max(p.pas, 50) : p.pas, "unit", p.unitat == "kelvin" ? "K" : p.unitat == "percentage" ? "%" : "");
                else v = CasaServidor.Dic("min", p.min, "max", p.max, "scale", p.tipus == "x10" ? 1 : 0, "step", 1);
                object e = CasaServidor.Dic("code", p.codi, "type", p.tipus == "bool" ? "Boolean" : "Integer", "values", v);
                est.Add(e);
                if (p.tipus != "x10" && p.tipus != "lectura") fun.Add(e);
            }
        return CasaServidor.Dic("status", est, "functions", fun);
    }
    public static void Api(string nom, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        try
        {
            if (nom == "dispositius")
            {
                if (!Configurat(Ajustos())) { CasaServidor.Json(res, CasaServidor.Dic("configurat", false, "l", new object[0])); return; }
                string err = "";
                try { Prepara(CasaServidor.Q(q, "fresc") == "1"); } catch (Exception e) { err = e.Message; }
                List<object> l = new List<object>();
                lock (lk)
                {
                    if (caducada) err = new Caducat().Message;
                    if (disps != null) foreach (Disp d in disps)
                        {
                            Fitxa f = FitxaDe(d);
                            if (f != null && f.props.Count == 0) continue;   // res per ensenyar ni per tocar (p. ex. el comandament del mobil)
                            l.Add(CasaServidor.Dic("id", "mi:" + d.did, "nom", d.nom, "cat", f == null ? "mi" : f.cat, "online", d.online, "icona", "", "estat", new Dictionary<string, object>(d.vals)));
                        }
                }
                CasaServidor.Json(res, CasaServidor.Dic("configurat", true, "error", err, "l", l));
                return;
            }
            if (nom == "ordre")
            {
                if (ctx.Request.HttpMethod != "POST") { CasaServidor.Error(res, 405, "POST"); return; }
                string cos;
                using (StreamReader sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) cos = sr.ReadToEnd();
                Dictionary<string, object> d = Json(cos) as Dictionary<string, object>;
                if (S(d, "id") == "" || S(d, "codi") == "" || !d.ContainsKey("valor") || d["valor"] == null) { CasaServidor.Error(res, 400, "Falta l'aparell"); return; }
                Ordre(S(d, "id"), S(d, "codi"), d["valor"]);
                CasaServidor.Json(res, CasaServidor.Dic("ok", true));
                return;
            }
            if (nom == "especificacions") { CasaServidor.Json(res, Especificacions(Troba(CasaServidor.Q(q, "id")))); return; }
            if (nom == "historial") { CasaServidor.Json(res, CasaServidor.Dic("punts", new object[0])); return; }
            CasaServidor.Error(res, 404, "API desconeguda");
        }
        catch (Exception e) { try { CasaServidor.Error(res, 502, e.Message); } catch { } }
    }

    // Configuracio (nomes administracio). Ni la sessio ni les claus dels aparells no surten mai d'aqui
    public static void Admin(string nom, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        bool post = ctx.Request.HttpMethod == "POST";
        try
        {
            if (nom == "entra" && post) Entra();
            else if (nom == "cancela" && post) { lock (lk) { genLogin++; loginEstat = ""; loginQr = ""; loginUrl = ""; } }
            else if (nom == "treu" && post)
            {
                lock (lk)
                {
                    genLogin++; loginEstat = ""; loginError = ""; loginQr = ""; loginUrl = ""; disps = null; caducada = false; llistaData = DateTime.MinValue;
                    lock (lkFitxer) if (File.Exists(Fitxer)) File.Delete(Fitxer);
                }
            }
            else if (nom != "ajustos") { CasaServidor.Error(res, 404, "API desconeguda"); return; }
            bool dins = Configurat(Ajustos());
            List<object> l = new List<object>();
            lock (lk)
            {
                if (dins && disps != null) foreach (Disp d in disps)
                    {
                        Fitxa f = FitxaDe(d);
                        l.Add(CasaServidor.Dic("nom", d.nom, "model", d.model, "regio", d.regio, "llegit", d.llegit, "online", d.online, "xarxa", d.perXarxa, "sap", f != null && f.props.Count > 0));
                    }
                CasaServidor.Json(res, CasaServidor.Dic("dins", dins, "caducada", caducada, "estat", loginEstat, "error", loginError, "qr", loginEstat == "espera" ? loginQr : "", "url", loginEstat == "espera" ? loginUrl : "", "aparells", l, "regionsMal", senseResposta));
            }
        }
        catch (Exception e) { try { CasaServidor.Error(res, 502, e.Message); } catch { } }
    }
}
