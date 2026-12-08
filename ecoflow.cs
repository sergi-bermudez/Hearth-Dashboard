// EcoFlow (River Max i altres de la mateixa generacio): les dades en directe pel mateix cami que l'app.
// S'entra amb el correu i la contrasenya del compte d'EcoFlow, se'n reben les credencials MQTT i el servidor
// es queda escoltant el tema de l'aparell (/app/device/property/<numero de serie>). Les ordres (sortides AC, 12 V,
// X-Boost) es publiquen a /app/<usuari>/<serie>/thing/property/set. No es una API oficial: si EcoFlow la canvia,
// pot deixar de funcionar. Client MQTT 3.1.1 minim (sense biblioteques), sobre TLS. C# 5.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

public static class EcoFlow
{
    static readonly object lk = new object();
    static readonly Dictionary<string, object> estat = new Dictionary<string, object>();
    static DateTime darrera = DateTime.MinValue;
    static bool connectat, online = true;
    static string error = "", usuari = "";
    static Thread fil;
    static int generacio;
    static Stream canal;
    static readonly object lkEsc = new object();
    static readonly Random rnd = new Random();

    static string Fitxer { get { return Path.Combine(CasaServidor.DirDades, "ecoflow.json"); } }
    static Dictionary<string, object> Ajustos()
    {
        try { if (File.Exists(Fitxer)) { Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Fitxer, Encoding.UTF8)) as Dictionary<string, object>; if (d != null) return d; } }
        catch { }
        return new Dictionary<string, object>();
    }
    static string S(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : ""; }
    static bool Configurat(Dictionary<string, object> a) { return S(a, "correu") != "" && S(a, "pass") != "" && S(a, "sn") != ""; }

    // Engega (o reengega) la connexio si hi ha dades
    public static void Inicia()
    {
        lock (lk)
        {
            generacio++;
            int gen = generacio;
            try { if (canal != null) canal.Close(); } catch { }
            if (!Configurat(Ajustos())) { connectat = false; return; }
            fil = new Thread(delegate () { Bucle(gen); });
            fil.IsBackground = true; fil.Start();
        }
    }

    static void Bucle(int gen)
    {
        int espera = 15;
        while (gen == generacio)
        {
            try
            {
                Connecta(gen);
                espera = 15;
            }
            catch (Exception e)
            {
                lock (lk) { connectat = false; error = e.Message; }
                Console.WriteLine("  EcoFlow: " + e.Message);
                if (e.Message.StartsWith("Login:")) { espera = 600; }
            }
            try { if (canal != null) canal.Close(); } catch { }
            canal = null;
            for (int i = 0; i < espera && gen == generacio; i++) Thread.Sleep(1000);
            espera = Math.Min(espera * 2, 300);
        }
    }

    // ---------- HTTP: entrar i demanar les credencials MQTT ----------
    static Dictionary<string, object> Http(string metode, string url, string cos, string token)
    {
        HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
        rq.Method = metode; rq.Timeout = 20000;
        rq.Headers["lang"] = "en_US";
        rq.ContentType = "application/json";
        if (token != null) rq.Headers["authorization"] = "Bearer " + token;
        if (cos != null) { byte[] b = Encoding.UTF8.GetBytes(cos); using (Stream s = rq.GetRequestStream()) s.Write(b, 0, b.Length); }
        string t;
        try { using (WebResponse rs = rq.GetResponse()) using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8)) t = sr.ReadToEnd(); }
        catch (WebException we) { if (we.Response == null) throw; using (StreamReader sr = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8)) t = sr.ReadToEnd(); }
        Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(t) as Dictionary<string, object>;
        if (d == null) throw new Exception("resposta estranya");
        return d;
    }

    static void Connecta(int gen)
    {
        Dictionary<string, object> a = Ajustos();
        string sn = S(a, "sn").Trim().ToUpperInvariant();
        string pass = Convert.ToBase64String(Encoding.UTF8.GetBytes(S(a, "pass")));
        string cos = new JavaScriptSerializer().Serialize(CasaServidor.Dic("email", S(a, "correu").Trim(), "password", pass, "scene", "IOT_APP", "userType", "ECOFLOW"));
        Dictionary<string, object> r = null;
        string host = null;
        foreach (string h in new string[] { "api.ecoflow.com", "api-e.ecoflow.com" })
        {
            try { r = Http("POST", "https://" + h + "/auth/login", cos, null); host = h; if (S(r, "code") == "0") break; }
            catch (Exception e) { if (h == "api-e.ecoflow.com" && r == null) throw new Exception("No es pot connectar amb EcoFlow: " + e.Message); }
        }
        if (r == null || S(r, "code") != "0") throw new Exception("Login: " + (r != null ? S(r, "message") : "sense resposta") + " (comprova el correu i la contrasenya)");
        Dictionary<string, object> dd = r["data"] as Dictionary<string, object>;
        string token = S(dd, "token");
        string uid = S(dd["user"] as Dictionary<string, object>, "userId");
        Dictionary<string, object> c = Http("GET", "https://" + host + "/iot-auth/app/certification?userId=" + Uri.EscapeDataString(uid), null, token);
        if (S(c, "code") != "0") throw new Exception("Credencials MQTT: " + S(c, "message"));
        Dictionary<string, object> m = c["data"] as Dictionary<string, object>;
        string url = S(m, "url"), usr = S(m, "certificateAccount"), pw = S(m, "certificatePassword");
        int port = int.Parse(S(m, "port"));
        string client = "ANDROID_" + Guid.NewGuid().ToString("N").ToUpperInvariant() + "_" + uid;
        lock (lk) usuari = uid;

        using (TcpClient tc = new TcpClient())
        {
            tc.Connect(url, port);
            tc.ReceiveTimeout = 70000; tc.SendTimeout = 20000;
            SslStream ss = new SslStream(tc.GetStream(), false);
            ss.AuthenticateAsClient(url, null, (SslProtocols)3072, false);   // TLS 1.2
            canal = ss;
            // CONNECT
            List<byte> v = new List<byte>();
            Cadena(v, "MQTT"); v.Add(4); v.Add(0xC2); v.Add(0); v.Add(30);
            Cadena(v, client); Cadena(v, usr); Cadena(v, pw);
            Envia(0x10, v.ToArray());
            int tipus; byte[] p = Llegeix(ss, out tipus);
            if (tipus != 0x20 || p.Length < 2 || p[1] != 0) throw new Exception("MQTT no ha acceptat la connexio (" + (p.Length > 1 ? p[1].ToString() : "?") + ")");
            // SUBSCRIBE (QoS 0)
            List<byte> s = new List<byte>(); s.Add(0); s.Add(1);
            foreach (string t in new string[] { "/app/device/property/" + sn, "/app/" + uid + "/" + sn + "/thing/property/get_reply", "/app/" + uid + "/" + sn + "/thing/property/set_reply" }) { Cadena(s, t); s.Add(0); }
            Envia(0x82, s.ToArray());
            lock (lk) { connectat = true; error = ""; }
            Console.WriteLine("  EcoFlow: connectat (" + sn + ")");
            // cada 20 s un ping; cada minut es demana l'estat complet (sense, l'aparell nomes envia els canvis)
            int volta = 0;
            string get = "/app/" + uid + "/" + sn + "/thing/property/get";
            Timer t2 = new Timer(delegate
            {
                try
                {
                    if (volta++ % 3 == 0) Publica(get, CasaServidor.Dic("moduleType", 0, "operateType", "latestQuotas", "params", new Dictionary<string, object>()));
                    else Envia(0xC0, new byte[0]);
                }
                catch { try { tc.Close(); } catch { } }
            }, null, 500, 20000);
            try
            {
                while (gen == generacio)
                {
                    p = Llegeix(ss, out tipus);
                    if (tipus == 0x30) Rep(p);
                }
            }
            finally { t2.Dispose(); }
        }
    }

    // ---------- MQTT ----------
    static void Cadena(List<byte> l, string s) { byte[] b = Encoding.UTF8.GetBytes(s); l.Add((byte)(b.Length >> 8)); l.Add((byte)(b.Length & 255)); l.AddRange(b); }
    static void Envia(int capcalera, byte[] cos)
    {
        List<byte> l = new List<byte>(); l.Add((byte)capcalera);
        int n = cos.Length;
        do { int x = n % 128; n /= 128; if (n > 0) x |= 128; l.Add((byte)x); } while (n > 0);
        l.AddRange(cos);
        byte[] b = l.ToArray();
        Stream c = canal;
        if (c == null) throw new Exception("EcoFlow no esta connectat");
        lock (lkEsc) { c.Write(b, 0, b.Length); c.Flush(); }
    }
    static byte[] Llegeix(Stream s, out int tipus)
    {
        int h = s.ReadByte();
        if (h < 0) throw new Exception("MQTT tancat");
        tipus = h & 0xF0;
        int qos = (h >> 1) & 3;
        int n = 0, mult = 1, b;
        do { b = s.ReadByte(); if (b < 0) throw new Exception("MQTT tancat"); n += (b & 127) * mult; mult *= 128; } while ((b & 128) != 0);
        byte[] p = new byte[n];
        int fet = 0;
        while (fet < n) { int r = s.Read(p, fet, n - fet); if (r <= 0) throw new Exception("MQTT tancat"); fet += r; }
        if (tipus == 0x30 && qos > 0)
        {
            // es confirma (PUBACK) i es treu l'identificador del paquet
            int tl = (p[0] << 8) | p[1];
            byte[] id = { p[2 + tl], p[3 + tl] };
            try { Envia(0x40, id); } catch { }
            byte[] q = new byte[n - 2]; Buffer.BlockCopy(p, 0, q, 0, 2 + tl); Buffer.BlockCopy(p, 4 + tl, q, 2 + tl, n - 4 - tl); p = q;
        }
        return p;
    }
    static void Publica(string tema, Dictionary<string, object> cos)
    {
        cos["from"] = "Hearth"; cos["id"] = (999900000 + rnd.Next(10000, 99999)).ToString(); cos["version"] = "1.0";
        List<byte> l = new List<byte>(); Cadena(l, tema);
        l.AddRange(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(cos)));
        Envia(0x30, l.ToArray());
    }
    static void Rep(byte[] p)
    {
        int tl = (p[0] << 8) | p[1];
        string tema = Encoding.UTF8.GetString(p, 2, tl);
        string t = Encoding.UTF8.GetString(p, 2 + tl, p.Length - 2 - tl);
        Dictionary<string, object> d;
        try { d = new JavaScriptSerializer().DeserializeObject(t) as Dictionary<string, object>; } catch { return; }
        if (d == null) return;
        Dictionary<string, object> ps = null;
        if (S(d, "operateType") == "latestQuotas" && d.ContainsKey("data"))
        {
            Dictionary<string, object> da = d["data"] as Dictionary<string, object>;
            if (da != null)
            {
                lock (lk) online = S(da, "online") == "1" || S(da, "online") == "True";
                ps = da.ContainsKey("quotaMap") ? da["quotaMap"] as Dictionary<string, object> : null;
            }
        }
        else if (d.ContainsKey("params")) ps = d["params"] as Dictionary<string, object>;
        if (ps == null || tema.EndsWith("set_reply")) return;
        lock (lk) { foreach (KeyValuePair<string, object> kv in ps) estat[kv.Key] = kv.Value; darrera = DateTime.Now; if (ps.Count > 0) online = true; }
    }

    // ---------- API ----------
    static double N(string k) { object v; lock (lk) if (estat.TryGetValue(k, out v) && v != null) { try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { } } return double.NaN; }
    static object Num(double v) { return double.IsNaN(v) ? null : (object)Math.Round(v, 1); }

    public static void Api(string nom, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        Dictionary<string, object> a = Ajustos();
        if (nom == "estat")
        {
            if (fil == null && Configurat(a)) Inicia();
            Dictionary<string, object> o = new Dictionary<string, object>();
            lock (lk)
            {
                o["configurat"] = Configurat(a); o["connectat"] = connectat; o["online"] = online; o["error"] = error;
                o["fa"] = darrera == DateTime.MinValue ? -1 : (int)(DateTime.Now - darrera).TotalSeconds;
                o["dades"] = estat.Count > 0;
            }
            double soc = N("pd.soc"); if (double.IsNaN(soc)) soc = N("bmsMaster.soc");
            o["soc"] = Num(soc);
            o["entrada"] = Num(N("pd.wattsInSum")); o["sortida"] = Num(N("pd.wattsOutSum"));
            o["min"] = Num(N("pd.remainTime"));
            o["acIn"] = Num(N("inv.inputWatts")); o["acOut"] = Num(N("inv.outputWatts"));
            double sv = N("inv.dcInVol"), sa = N("inv.dcInAmp");
            o["solar"] = double.IsNaN(sv) || double.IsNaN(sa) ? null : (object)Math.Round(sv * sa / 1e6);
            double usb = 0; bool hiUsb = false;
            foreach (string k in new string[] { "pd.usb1Watts", "pd.usb2Watts", "pd.usb3Watts", "pd.typecWatts" }) { double x = N(k); if (!double.IsNaN(x)) { usb += x; hiUsb = true; } }
            o["usb"] = hiUsb ? (object)usb : null;
            o["dcOut"] = Num(N("pd.carWatts"));
            o["temp"] = Num(N("bmsMaster.temp"));
            o["max"] = Num(N("bmsMaster.maxChargeSoc"));
            o["ac"] = Num(N("inv.cfgAcEnabled")); o["dc"] = Num(N("pd.carSwitch")); o["xboost"] = Num(N("inv.cfgAcXboost"));
            // configuracio: so (0 = activat a l'aparell), ventilador automatic (1), apagats per inactivitat (minuts)
            double bp = N("pd.beepState"), fm = N("inv.cfgFanMode");
            o["beep"] = double.IsNaN(bp) ? null : (object)(bp == 0 ? 1 : 0);
            o["fan"] = double.IsNaN(fm) ? null : (object)(fm == 1 ? 1 : 0);
            o["standby"] = Num(N("pd.standByMode")); o["acStandby"] = Num(N("inv.cfgStandbyMin")); o["dcStandby"] = Num(N("pd.carDelayOffMin"));
            o["ciclesBat"] = Num(N("bmsMaster.cycles"));
            CasaServidor.Json(res, o);
            return;
        }
        if (nom == "ordre")
        {
            string o = CasaServidor.Q(q, "o"); int v; int.TryParse(CasaServidor.Q(q, "v"), out v);
            Dictionary<string, object> ps; string clau; object nou = v;
            // les ordres del River Max (les mateixes que fa l'app)
            if (o == "ac") { ps = CasaServidor.Dic("id", 66, "enabled", v); clau = "inv.cfgAcEnabled"; }
            else if (o == "dc") { ps = CasaServidor.Dic("id", 34, "enabled", v); clau = "pd.carSwitch"; }
            else if (o == "xboost") { ps = CasaServidor.Dic("id", 66, "xboost", v); clau = "inv.cfgAcXboost"; }
            else if (o == "beep") { ps = CasaServidor.Dic("id", 38, "enabled", v == 1 ? 0 : 1); clau = "pd.beepState"; nou = v == 1 ? 0 : 1; }
            else if (o == "fan") { ps = CasaServidor.Dic("id", 73, "fanMode", v == 1 ? 1 : 3); clau = "inv.cfgFanMode"; nou = v == 1 ? 1 : 3; }
            else if (o == "maxsoc") { v = Math.Max(30, Math.Min(100, v)); ps = CasaServidor.Dic("id", 49, "maxChgSoc", v); clau = "bmsMaster.maxChargeSoc"; nou = v; }
            else if (o == "standby") { ps = CasaServidor.Dic("id", 33, "standByMode", v); clau = "pd.standByMode"; }
            else if (o == "acstandby") { ps = CasaServidor.Dic("id", 153, "standByMins", v); clau = "inv.cfgStandbyMin"; }
            else if (o == "dcstandby") { ps = CasaServidor.Dic("cmdSet", 32, "id", 84, "carDelayOffMin", v); clau = "pd.carDelayOffMin"; }
            else { CasaServidor.Error(res, 400, "ordre"); return; }
            string u; lock (lk) u = usuari;
            try { Publica("/app/" + u + "/" + S(a, "sn").Trim().ToUpperInvariant() + "/thing/property/set", CasaServidor.Dic("moduleType", 0, "operateType", "TCP", "params", ps)); }
            catch (Exception e) { CasaServidor.Error(res, 503, e.Message); return; }
            lock (lk) estat[clau] = nou;
            CasaServidor.Json(res, CasaServidor.Dic("ok", true));
            return;
        }
        CasaServidor.Error(res, 404, "EcoFlow");
    }

    // Configuracio: correu, contrasenya (mai es torna) i numero de serie
    public static void Ajusta(HttpListenerContext ctx)
    {
        Dictionary<string, object> a = Ajustos();
        if (ctx.Request.HttpMethod == "POST")
        {
            string cos;
            using (StreamReader sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) cos = sr.ReadToEnd();
            Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(cos) as Dictionary<string, object>;
            if (d == null) { CasaServidor.Error(ctx.Response, 400, "JSON"); return; }
            if (d.ContainsKey("correu")) a["correu"] = S(d, "correu").Trim();
            if (d.ContainsKey("sn")) a["sn"] = S(d, "sn").Trim().ToUpperInvariant();
            if (S(d, "pass") != "") a["pass"] = S(d, "pass");
            if (d.ContainsKey("treu")) a = new Dictionary<string, object>();
            File.WriteAllText(Fitxer, new JavaScriptSerializer().Serialize(a), new UTF8Encoding(false));
            lock (lk) { estat.Clear(); darrera = DateTime.MinValue; error = ""; connectat = false; }
            Inicia();
        }
        CasaServidor.Json(ctx.Response, CasaServidor.Dic("correu", S(a, "correu"), "sn", S(a, "sn"), "tePass", S(a, "pass") != ""));
    }
}
