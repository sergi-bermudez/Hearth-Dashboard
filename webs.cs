// Captura de webs: cada web s'obre en una finestra amagada de l'Edge del servidor
// i l'iPad en rep imatges (una cada pocs segons, o seguides com si fos video).
// Tocar la imatge a l'iPad fa un clic a la web. C# 5.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

public static class Webs
{
    class Captura
    {
        public string Id, Target, Url;
        public Cdp Pag;
        public byte[] Darrera;
        public DateTime Quan = DateTime.MinValue, Vist = DateTime.Now;
        public readonly object Lk = new object();
        public int W, H; public double Dsf = 1, Zoom = 1, Sx, Sy; public bool Mobil;
        public double Cx, Cy, Cw, Ch;
        public bool Retall;
        public string Clica = ""; public DateTime Clicat = DateTime.MinValue;
        public string DarrerPas = ""; public DateTime DarrerPasQuan = DateTime.MinValue;
        public bool Camera, VideoTrobat, Aparcada; public DateTime Buscat = DateTime.MinValue, Entrat = DateTime.MinValue;
    }
    static readonly Dictionary<string, Captura> obertes = new Dictionary<string, Captura>();
    static readonly object lk = new object();
    static Timer neteja;

    static List<Dictionary<string, object>> Definicions()
    {
        List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
        string f = Path.Combine(CasaServidor.DirDades, "webs.json");
        try
        {
            if (File.Exists(f))
            {
                object[] a = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as object[];
                if (a != null) foreach (object o in a) { Dictionary<string, object> d = o as Dictionary<string, object>; if (d != null) l.Add(d); }
            }
        }
        catch { }
        return l;
    }

    static double Num(Dictionary<string, object> d, string k, double def)
    {
        object v;
        if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
        try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return def; }
    }

    // ---------- Navegador: una pagina de l'Edge per a cada aparell, de la mida de la seva pantalla ----------
    // L'aparell nomes rep una captura quan la demana (despres de tocar, moure o escriure), no un video.
    const string NAV_INICI = "https://www.google.com/";
    const string NAV_SCRIPT = "(function(){try{window.open=function(u){if(u)location.href=u;return window;};" +
        "document.addEventListener('click',function(e){var a=e.target;while(a&&a.tagName!='A')a=a.parentElement;if(a&&a.target&&a.target!='_self')a.target='_self';},true);}catch(e){}})();";

    // La mida de la pantalla i l'adre\u00e7a de cada aparell: si l'Edge es tanca (o es reinicia), la pagina es torna a obrir igual
    static readonly Dictionary<string, object[]> navRecord = new Dictionary<string, object[]>();
    static readonly Dictionary<string, string> navAdreca = new Dictionary<string, string>();

    static Captura ObreNav(string id, int w, int h, bool mobil, double dsf)
    {
        Captura c;
        lock (lk)
        {
            object[] rec;
            if (w > 0 && h > 0) navRecord[id] = new object[] { w, h, mobil, dsf };
            else if (navRecord.TryGetValue(id, out rec)) { w = (int)rec[0]; h = (int)rec[1]; mobil = (bool)rec[2]; dsf = (double)rec[3]; }
            obertes.TryGetValue(id, out c);
            if (c == null || c.Pag == null || !c.Pag.Viu)
            {
                if (c != null) { try { c.Pag.Tanca(); } catch { } try { Edge.TancaPagina(c.Target); } catch { } }
                c = new Captura();
                c.Id = id; c.Url = ""; c.W = w > 0 ? w : 1024; c.H = h > 0 ? h : 700;
                c.Target = Edge.NovaPagina("about:blank");
                RegistraPestanya(c.Target);
                c.Pag = new Cdp();
                c.Pag.Connecta(Edge.WsPagina(c.Target));
                c.Pag.Envia("Page.enable", null, 5000);
                c.Pag.Envia("Page.addScriptToEvaluateOnNewDocument", CasaServidor.Dic("source", NAV_SCRIPT), 5000);
                Edge.FesVisible(c.Pag);
                c.Dsf = dsf > 0 ? dsf : 1; c.Mobil = mobil;
                c.Pag.Envia("Emulation.setDeviceMetricsOverride", CasaServidor.Dic("width", c.W, "height", c.H, "deviceScaleFactor", c.Dsf, "mobile", mobil), 5000);
                if (mobil) try { c.Pag.Envia("Emulation.setTouchEmulationEnabled", CasaServidor.Dic("enabled", true, "maxTouchPoints", 1), 5000); } catch { }
                string tornar;
                if (!navAdreca.TryGetValue(id, out tornar) || !tornar.StartsWith("http")) tornar = NAV_INICI;
                c.Pag.Envia("Page.navigate", CasaServidor.Dic("url", tornar), 10000);
                c.Cx = 0; c.Cy = 0; c.Cw = c.W; c.Ch = c.H; c.Retall = false;
                obertes[id] = c;
                if (neteja == null) neteja = new Timer(Neteja, null, 60000, 60000);
            }
            else if (w > 0 && h > 0 && (w != c.W || h != c.H || (dsf > 0 && Math.Abs(dsf - c.Dsf) > 0.01) || mobil != c.Mobil))
            {
                c.W = w; c.H = h; c.Cw = w; c.Ch = h; c.Quan = DateTime.MinValue;
                if (dsf > 0) c.Dsf = dsf;
                c.Mobil = mobil;
                c.Pag.Envia("Emulation.setDeviceMetricsOverride", CasaServidor.Dic("width", w, "height", h, "deviceScaleFactor", c.Dsf, "mobile", mobil), 5000);
                try { c.Pag.Envia("Emulation.setTouchEmulationEnabled", CasaServidor.Dic("enabled", mobil, "maxTouchPoints", 1), 5000); } catch { }
            }
            c.Vist = DateTime.Now;
        }
        return c;
    }

    static string NavUrl(string u)
    {
        u = (u ?? "").Trim();
        if (u == "") return NAV_INICI;
        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^https?://", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return u;
        if (!u.Contains(" ") && System.Text.RegularExpressions.Regex.IsMatch(u, @"^[\w-]+(\.[\w-]+)+(:\d+)?(/.*)?$")) return "https://" + u;
        return "https://www.google.com/search?q=" + Uri.EscapeDataString(u);
    }

    static void NavTecla(Cdp p, string tecla)
    {
        int codi = tecla == "Enter" ? 13 : tecla == "Backspace" ? 8 : tecla == "Tab" ? 9 : tecla == "Escape" ? 27 : tecla == "End" ? 35 : 0;
        if (codi == 0) return;
        Dictionary<string, object> d = CasaServidor.Dic("type", "rawKeyDown", "key", tecla, "code", tecla, "windowsVirtualKeyCode", codi, "nativeVirtualKeyCode", codi);
        p.Envia("Input.dispatchKeyEvent", d, 5000);
        if (tecla == "Enter") p.Envia("Input.dispatchKeyEvent", CasaServidor.Dic("type", "char", "key", "Enter", "text", "\r", "unmodifiedText", "\r", "windowsVirtualKeyCode", 13), 5000);
        d = CasaServidor.Dic("type", "keyUp", "key", tecla, "code", tecla, "windowsVirtualKeyCode", codi, "nativeVirtualKeyCode", codi);
        p.Envia("Input.dispatchKeyEvent", d, 5000);
    }

    const string NAV_INFO = "(function(){var e=document.activeElement,ed=false,v='',t='';" +
        "if(e){t=(e.tagName||'').toLowerCase();var ty=(e.type||'').toLowerCase();" +
        "ed=(t=='textarea')||(t=='input'&&!/^(button|submit|checkbox|radio|range|color|file|image|reset|hidden)$/.test(ty))||e.isContentEditable===true;" +
        "if(ed)v=e.isContentEditable?(e.innerText||''):(e.value||'');}" +
        "return {url:location.href,titol:document.title,carregant:document.readyState!='complete',sx:window.scrollX,sy:window.scrollY,zoom:parseFloat(document.documentElement.style.zoom)||1,edita:ed,valor:v.substring(0,2000),contrasenya:!!(e&&e.type=='password'),cercador:!!(e&&(e.type=='search'||e.getAttribute&&e.getAttribute('role')=='combobox'))};})()";

    static Captura Obre(string id)
    {
        if (id.StartsWith("nav-")) return ObreNav(id, 0, 0, false, 0);
        Dictionary<string, object> def = null;
        foreach (Dictionary<string, object> d in Definicions()) if (d.ContainsKey("id") && d["id"].ToString() == id) def = d;
        if (def == null) throw new Exception("Aquesta web no existeix");
        string url = def.ContainsKey("url") ? def["url"].ToString() : "";
        int w = (int)Num(def, "w", 1280), h = (int)Num(def, "h", 800);
        // una camera s'obre sempre a la mateixa mida gran (el retall segueix el video), sigui quin sigui l'aparell on es va retallar
        bool esCam = def.ContainsKey("lloc") && Convert.ToString(def["lloc"]) == "casa";
        if (esCam) { w = 1600; h = 900; }
        Captura c;
        lock (lk)
        {
            obertes.TryGetValue(id, out c);
            if (c != null && c.Pag != null && c.Pag.Viu && c.Url == url && c.W == w && c.H == h) { Clip(c, def); c.Vist = DateTime.Now; return c; }
            if (c != null) { try { c.Pag.Tanca(); } catch { } try { Edge.TancaPagina(c.Target); } catch { } }
            c = new Captura();
            c.Id = id; c.Url = url; c.W = w; c.H = h;
            // s'obre en blanc per preparar-la abans que carregui la web
            c.Target = Edge.NovaPagina("about:blank");
            RegistraPestanya(c.Target);
            c.Pag = new Cdp();
            c.Pag.Connecta(Edge.WsPagina(c.Target));
            c.Pag.Envia("Page.enable", null, 5000);
            Edge.FesVisible(c.Pag);
            bool mob = !esCam && def.ContainsKey("mobil") && def["mobil"] is bool && (bool)def["mobil"];
            c.Mobil = mob;
            c.Pag.Envia("Emulation.setDeviceMetricsOverride", CasaServidor.Dic("width", w, "height", h, "deviceScaleFactor", 1, "mobile", mob), 5000);
            if (mob) try { c.Pag.Envia("Emulation.setTouchEmulationEnabled", CasaServidor.Dic("enabled", true, "maxTouchPoints", 1), 5000); } catch { }
            Clip(c, def);
            c.Pag.Envia("Page.navigate", CasaServidor.Dic("url", url), 10000);
            obertes[id] = c;
            if (neteja == null) neteja = new Timer(Neteja, null, 60000, 60000);
        }
        Thread.Sleep(2500);
        return c;
    }

    static void Clip(Captura c, Dictionary<string, object> def)
    {
        // un widget retallat des del navegador: la pagina desplacada i ampliada com estava quan es va retallar
        c.Sx = Num(def, "sx", 0); c.Sy = Num(def, "sy", 0); c.Zoom = Num(def, "zoom", 1);
        Dictionary<string, object> cl = def.ContainsKey("clip") ? def["clip"] as Dictionary<string, object> : null;
        c.Camera = def.ContainsKey("lloc") && Convert.ToString(def["lloc"]) == "casa";
        if (!c.Camera) c.VideoTrobat = false;
        if (!c.VideoTrobat)
        {
            c.Retall = !c.Camera && cl != null && Num(cl, "w", 0) > 10 && Num(cl, "h", 0) > 10;
            if (c.Retall) { c.Cx = Num(cl, "x", 0); c.Cy = Num(cl, "y", 0); c.Cw = Num(cl, "w", c.W); c.Ch = Num(cl, "h", c.H); }
            else { c.Cx = 0; c.Cy = 0; c.Cw = c.W; c.Ch = c.H; }
        }
        c.Clica = def.ContainsKey("clica") && def["clica"] != null ? def["clica"].ToString().Trim() : "";
    }

    // Tanca les webs que ningu mira fa estona
    // Les pestanyes que obre aquest modul, desades en un fitxer: si el servidor es reinicia (actualitzacions), l'Edge continua
    // obert amb les pestanyes d'abans, que ja no fa servir ningu (i una camera hi podria continuar emetent). Es tanquen.
    static HashSet<string> nostres;
    static string FitxerPestanyes { get { return Path.Combine(CasaServidor.DirDades, "webs-pestanyes.txt"); } }
    static void DesaPestanyes() { try { File.WriteAllLines(FitxerPestanyes, new List<string>(nostres).ToArray()); } catch { } }
    static void CarregaPestanyes()
    {
        if (nostres != null) return;
        nostres = new HashSet<string>();
        try { if (File.Exists(FitxerPestanyes)) foreach (string l in File.ReadAllLines(FitxerPestanyes)) if (l.Trim() != "") nostres.Add(l.Trim()); } catch { }
    }
    static void RegistraPestanya(string t) { lock (lk) { CarregaPestanyes(); nostres.Add(t); DesaPestanyes(); } }

    public static void Inicia()
    {
        // en engegar el servidor, al cap d'un minut es tanquen les pestanyes que hagin quedat d'abans
        lock (lk) { if (neteja == null) neteja = new Timer(Neteja, null, 60000, 60000); }
    }

    static void Neteja(object o)
    {
        try { TancaOrfes(); } catch { }
        List<Captura> velles = new List<Captura>();
        lock (lk)
        {
            // les cameres es queden obertes (aixi no cal tornar a iniciar la sessio), tret que ningu les miri en un dia
            foreach (Captura c in obertes.Values) if ((DateTime.Now - c.Vist).TotalMinutes > (c.Camera ? 1440 : 15)) velles.Add(c);
            foreach (Captura c in velles) obertes.Remove(c.Id);
        }
        foreach (Captura c in velles) { try { c.Pag.Tanca(); } catch { } try { Edge.TancaPagina(c.Target); } catch { } }
        // una camera que fa un minut que ningu mira: s'atura el directe (les cameres solars gasten bateria mentre emeten)
        // tornant la pestanya a la web d'inici; la sessio es mante perque la pestanya no es tanca
        List<Captura> aparca = new List<Captura>();
        lock (lk) foreach (Captura c in obertes.Values) if (c.Camera && !c.Aparcada && (DateTime.Now - c.Vist).TotalSeconds > 50) aparca.Add(c);
        foreach (Captura c in aparca)
        {
            lock (c.Lk) { c.Aparcada = true; c.VideoTrobat = false; c.Retall = false; c.Cx = 0; c.Cy = 0; c.Cw = c.W; c.Ch = c.H; c.Darrera = null; }
            try { c.Pag.Envia("Page.navigate", CasaServidor.Dic("url", c.Url), 10000); Registre(c, "ningu la mira: s'atura el directe"); } catch { }
        }
    }

    static void TancaOrfes()
    {
        List<string> orfes = new List<string>();
        lock (lk)
        {
            CarregaPestanyes();
            if (nostres.Count == 0) return;
            HashSet<string> vives = new HashSet<string>();
            foreach (Captura c in obertes.Values) if (c.Target != null) vives.Add(c.Target);
            foreach (string t in nostres) if (!vives.Contains(t)) orfes.Add(t);
            if (orfes.Count == 0) return;
            foreach (string t in orfes) nostres.Remove(t);
            DesaPestanyes();
        }
        if (!Edge.Viu()) return;
        HashSet<string> existents = new HashSet<string>();
        foreach (string[] p in Edge.Pagines()) existents.Add(p[0]);
        foreach (string t in orfes) if (existents.Contains(t)) { try { Edge.TancaPagina(t); Console.WriteLine("  Webs: tancada una pestanya que ja no es feia servir"); } catch { } }
    }

    static byte[] Imatge(string id, bool completa, int minMs)
    {
        Captura c = Obre(id);
        // el zoom del pessic es mant\u00e9 en canviar de pagina
        if (id.StartsWith("nav-") && Math.Abs(c.Zoom - 1) > 0.01)
            try { Edge.Avalua(c.Pag, string.Format(System.Globalization.CultureInfo.InvariantCulture, "(function(){{var d=document.documentElement;if(d&&d.style.zoom!='{0}')d.style.zoom='{0}';return 1;}})()", c.Zoom), 3000); } catch { }
        // un widget: cada cop, la pagina a la posicio i l'ampliacio de quan es va retallar (si s'ha recarregat, tornaria a dalt)
        if (!id.StartsWith("nav-") && (c.Sx > 0 || c.Sy > 0 || Math.Abs(c.Zoom - 1) > 0.01))
            try { Edge.Avalua(c.Pag, string.Format(System.Globalization.CultureInfo.InvariantCulture, "(function(){{var d=document.documentElement;if(d&&{2}!=1&&d.style.zoom!='{2}')d.style.zoom='{2}';if(Math.abs(window.scrollX-{0})>2||Math.abs(window.scrollY-{1})>2)window.scrollTo({0},{1});return 1;}})()", c.Sx, c.Sy, c.Zoom), 3000); } catch { }
        if (!id.StartsWith("nav-") && (DateTime.Now - c.Clicat).TotalSeconds > 10) EngegaDirecte(c);
        if (c.Camera && (DateTime.Now - c.Buscat).TotalSeconds > 5) BuscaVideo(c);
        c.Aparcada = false;
        lock (c.Lk)
        {
            c.Vist = DateTime.Now;
            if (!completa && c.Darrera != null && (DateTime.Now - c.Quan).TotalMilliseconds < minMs) return c.Darrera;
            // a pantalles de retina la captura ja ve al doble: una mica mes comprimida perque l'iPad antic la rebi de pressa
            Dictionary<string, object> p = CasaServidor.Dic("format", "jpeg", "quality", c.Dsf > 1.2 ? 68 : 78);
            if (!completa && c.Retall) p["clip"] = CasaServidor.Dic("x", c.Cx, "y", c.Cy, "width", c.Cw, "height", c.Ch, "scale", 1);
            Dictionary<string, object> r = c.Pag.Envia("Page.captureScreenshot", p, 15000);
            byte[] b = Convert.FromBase64String((string)r["data"]);
            if (!completa) { c.Darrera = b; c.Quan = DateTime.Now; }
            return b;
        }
    }

    // Les cameres del nuvol (CloudEdge...): la web s'obre amb la llista d'aparells i cal tocar la camera per veure el directe.
    // Si a la pagina no hi ha cap video o canvas gran en marxa, es toca l'element que te exactament aquest text.
    // Les passes per arribar al directe, escrites a la camera: els textos que cal tocar, per ordre, separats per comes
    // (p. ex. "Entrar, Jard\u00ed"). Cada volta, si no hi ha video en marxa, es toca el darrer text que es vegi a la pagina
    // (aixi, si ja s'ha entrat al compte, es toca directament la camera). Si un formulari te contrasenya, primer un clic
    // al camp perque l'Edge deixi fer servir la contrasenya desada.
    // ---------- Marcs (iframes): moltes webs posen el login o la llista dins d'una pagina dins de la pagina ----------
    // Cada marc s'avalua en un mon aillat propi (funciona encara que el marc vingui d'una altra adreca).
    class Marc { public string Id; public bool Principal; }

    static List<Marc> Marcs(Captura c)
    {
        List<Marc> l = new List<Marc>();
        try
        {
            Dictionary<string, object> r = c.Pag.Envia("Page.getFrameTree", null, 4000);
            AfegeixMarcs(r.ContainsKey("frameTree") ? r["frameTree"] as Dictionary<string, object> : null, l, true);
        }
        catch { }
        if (l.Count == 0) l.Add(new Marc { Id = "", Principal = true });
        return l;
    }

    static void AfegeixMarcs(Dictionary<string, object> t, List<Marc> l, bool principal)
    {
        if (t == null) return;
        Dictionary<string, object> f = t.ContainsKey("frame") ? t["frame"] as Dictionary<string, object> : null;
        if (f != null && f.ContainsKey("id")) l.Add(new Marc { Id = f["id"].ToString(), Principal = principal });
        object[] fills = t.ContainsKey("childFrames") ? t["childFrames"] as object[] : null;
        if (fills != null) foreach (object o in fills) AfegeixMarcs(o as Dictionary<string, object>, l, false);
    }

    static object AvaluaMarc(Captura c, Marc m, string expr, int ms)
    {
        if (m.Principal) return Edge.Avalua(c.Pag, expr, ms);
        object ctxId;
        Dictionary<string, object> w = c.Pag.Envia("Page.createIsolatedWorld", CasaServidor.Dic("frameId", m.Id, "worldName", "hearth", "grantUniveralAccess", true), 4000);
        if (!w.TryGetValue("executionContextId", out ctxId)) return null;
        return Edge.Valor(c.Pag.Envia("Runtime.evaluate", CasaServidor.Dic("expression", expr, "contextId", ctxId, "awaitPromise", true, "returnByValue", true), ms));
    }

    // On comenca el marc dins la finestra (per sumar-ho a les coordenades de dins del marc)
    static double[] OrigenMarc(Captura c, Marc m)
    {
        if (m.Principal) return new double[] { 0, 0 };
        try
        {
            c.Pag.Envia("DOM.getDocument", CasaServidor.Dic("depth", 0), 4000);
            Dictionary<string, object> o = c.Pag.Envia("DOM.getFrameOwner", CasaServidor.Dic("frameId", m.Id), 4000);
            Dictionary<string, object> b = c.Pag.Envia("DOM.getBoxModel", CasaServidor.Dic("backendNodeId", o["backendNodeId"]), 4000);
            object[] q = (b["model"] as Dictionary<string, object>)["content"] as object[];
            return new double[] { Convert.ToDouble(q[0], System.Globalization.CultureInfo.InvariantCulture), Convert.ToDouble(q[1], System.Globalization.CultureInfo.InvariantCulture) };
        }
        catch { return new double[] { 0, 0 }; }
    }

    static string MouXY(string xy, double[] o)
    {
        string[] a = xy.Split(',');
        return (double.Parse(a[0], System.Globalization.CultureInfo.InvariantCulture) + o[0]).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + (double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture) + o[1]).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    static void EngegaDirecte(Captura c)
    {
        c.Clicat = DateTime.Now;
        try
        {
            List<string> passes = new List<string>();
            foreach (string t in c.Clica.Split(new char[] { ',', '>', '\u203a', ';' })) if (t.Trim() != "") passes.Add(t.Trim());
            if (passes.Count > 0)
            {
                string js = "(function(ts){function vis(e){var r=e.getBoundingClientRect();return r.width>4&&r.height>4&&getComputedStyle(e).visibility!='hidden';}" +
                    "function mig(e){e.scrollIntoView({block:'center'});var r=e.getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);}" +
                    "function net(s){return (s||'').replace(/\\s+/g,' ').replace(/^ | $/g,'').toLowerCase();}" +
                    "var v=document.querySelectorAll('video,canvas'),i,j,r;" +
                    "for(i=0;i<v.length;i++){r=v[i].getBoundingClientRect();if(r.width>200&&r.height>100&&(v[i].tagName!='VIDEO'||(!v[i].paused&&v[i].readyState>1)))return 'V';}" +
                    "var e=document.querySelectorAll('body *,input[type=submit],input[type=button]');" +
                    "for(j=ts.length-1;j>=0;j--){var t=net(ts[j]),b=null;for(i=0;i<e.length;i++){var x=e[i],tx=x.tagName=='INPUT'?x.value:x.textContent;if(net(tx)==t&&vis(x))b=x;}" +
                    "if(b){var o=document.querySelectorAll('[data-hearth-pas]');for(i=0;i<o.length;i++)o[i].removeAttribute('data-hearth-pas');" +
                    "(b.closest('button,a,input,select,textarea,[tabindex],[role=button]')||b).setAttribute('data-hearth-pas','1');" +
                    "var p=null,ps=document.querySelectorAll('input[type=password]');for(i=0;i<ps.length;i++)if(vis(ps[i])){p=ps[i];break;}" +
                    "return (p?mig(p):'')+'|'+mig(b)+'|'+j;}}return '';})(" + new JavaScriptSerializer().Serialize(passes) + ")";
                // a tots els marcs: si n'hi ha un amb video, res; si no, el pas mes avancat que es vegi
                string r = null; Marc mr = null; int millor = -1;
                foreach (Marc m in Marcs(c))
                {
                    string rm;
                    try { rm = Convert.ToString(AvaluaMarc(c, m, js, 4000)); } catch { continue; }
                    if (rm == "V") { Registre(c, "video en marxa"); return; }
                    if (string.IsNullOrEmpty(rm) || rm.IndexOf('|') < 0) continue;
                    int jm = int.Parse(rm.Split('|')[2]);
                    if (jm > millor) { millor = jm; r = rm; mr = m; }
                }
                if (r != null)
                {
                    string[] pp = r.Split('|');
                    // despres de tocar un pas, la web pot trigar a respondre (entrar al compte triga): no es torna a tocar
                    // el mateix pas fins al cap de 45 s, perque tocar-lo mentre carrega torna a comencar
                    string pas = passes[int.Parse(pp[2])];
                    if (pas == c.DarrerPas && (DateTime.Now - c.DarrerPasQuan).TotalSeconds < 45) { Registre(c, "esperant despres de tocar \"" + pas + "\""); return; }
                    c.DarrerPas = pas; c.DarrerPasQuan = DateTime.Now;
                    // amb el teclat, com una persona: focus al boto i Enter (no depen de les coordenades); si no s'hi pot posar
                    // el focus, Tab des del camp de la contrasenya; i si tampoc, un clic
                    if (!PremMarcat(c, mr)) ClicReal(c, MouXY(pp[1], OrigenMarc(c, mr)));
                    Registre(c, "toca \"" + passes[int.Parse(pp[2])] + "\"" + (mr.Principal ? "" : " (dins d'un marc)"));
                    Thread.Sleep(2500);
                    // despres de tocar, la pagina torna a la posicio del retall
                    if (c.Sx > 0 || c.Sy > 0) Edge.Avalua(c.Pag, string.Format(System.Globalization.CultureInfo.InvariantCulture, "(function(){{window.scrollTo({0},{1});return 1;}})()", c.Sx, c.Sy), 3000);
                    return;
                }
            }
        }
        catch (Exception e) { Registre(c, "error a les passes: " + e.Message); }
        // cap text de les passes a la vista: si la web demana iniciar sessio i l'Edge ja hi ha posat les dades, s'entra sol
        try { if (!EntraSol(c)) Registre(c, "cap pas a la vista (" + (c.Clica == "" ? "sense passes" : c.Clica) + ") i cap formulari amb contrasenya"); }
        catch (Exception e) { Registre(c, "error a l'inici de sessio: " + e.Message); }
    }

    // Formulari d'inici de sessio emplenat per l'Edge (contrasenyes desades): un clic de debo al camp (perque l'Edge
    // deixi llegir el que ha emplenat) i un altre al boto d'entrar
    const string LOGIN_JS = "(function(){function vis(e){var r=e.getBoundingClientRect();return r.width>20&&r.height>8&&getComputedStyle(e).visibility!='hidden';}" +
        "function mig(e){e.scrollIntoView({block:'center'});var r=e.getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);}" +
        "var ps=document.querySelectorAll('input[type=password]'),p=null,i;for(i=0;i<ps.length;i++)if(vis(ps[i])){p=ps[i];break;}if(!p)return '';" +
        "var f=p.form||p.closest('form')||p.parentElement;for(i=0;i<6&&f&&f.parentElement&&!f.querySelector('button,input[type=submit],[role=button],a');i++)f=f.parentElement;" +
        "var re=/^(log ?in|sign ?in|entrar|iniciar|acceder|login|connexi|connecter|se connecter|anmelden|aceder|inicio)/i,bs=(f||document).querySelectorAll('button,input[type=submit],[role=button],a,div,span'),b=null;" +
        "for(i=0;i<bs.length;i++){var t=(bs[i].innerText||bs[i].value||'').replace(/\\s+/g,' ').replace(/^ | $/g,'');if(t.length<30&&re.test(t)&&vis(bs[i])&&(!b||b.contains(bs[i])))b=bs[i];}" +
        "if(!b){b=(f||document).querySelector('button[type=submit],input[type=submit]')||(f||document).querySelector('button');}" +
        "var o=document.querySelectorAll('[data-hearth-pas]');for(i=0;i<o.length;i++)o[i].removeAttribute('data-hearth-pas');if(b&&vis(b))b.setAttribute('data-hearth-pas','1');" +
        "return mig(p)+'|'+(b&&vis(b)?mig(b):'');})()";

    // Una camera: el retall segueix el video (el mes gran de la pagina), sigui on sigui, encara que la web canvi\u00ef de disseny
    // ---------- Directe d'una camera com a video (nomes quan es demana "Stream") ----------
    // L'Edge envia els fotogrames de la pagina (Page.startScreencast; si no n'envia, captures); se'n passen 10 per segon a
    // ffmpeg, que retalla el video de la camera i en fa HLS (com un canal de tele: es pot mirar a qualsevol aparell i enviar
    // a la tele). Es para sol quan fa 45 s que ningu el mira (les cameres solars gasten bateria mentre el directe es obert).
    class Directe { public string Error = ""; public string Id, Dir; public System.Diagnostics.Process P; public Captura C; public byte[] Darrer; public DateTime DarrerQuan = DateTime.MinValue, Vist = DateTime.Now; public bool Viu = true; public int Sessio = -1; }
    static readonly Dictionary<string, Directe> directes = new Dictionary<string, Directe>();
    static readonly Dictionary<string, string> darrerErrorDirecte = new Dictionary<string, string>();

    static Directe IniciaDirecte(string id)
    {
        lock (lk)
        {
            Directe ja;
            if (directes.TryGetValue(id, out ja) && ja.Viu && ja.P != null && !ja.P.HasExited) { ja.Vist = DateTime.Now; return ja; }
        }
        string ff = SoPC.RutaFfmpeg();
        if (ff == null) throw new Exception("Falta ffmpeg.exe");
        Captura c = Obre(id);
        try { Imatge(id, false, 300); } catch { }   // engega el directe de la web i busca on es el video
        Directe d = new Directe(); d.Id = id; d.C = c;
        d.Dir = Path.Combine(Path.Combine(CasaServidor.DirDades, "cam-hls"), id);
        try { if (Directory.Exists(d.Dir)) Directory.Delete(d.Dir, true); } catch { }
        Directory.CreateDirectory(d.Dir);
        int x, y, w, h;
        lock (c.Lk) { x = (int)c.Cx; y = (int)c.Cy; w = (int)c.Cw; h = (int)c.Ch; if (!c.Retall) { x = 0; y = 0; w = c.W; h = c.H; } }
        w -= w % 2; h -= h % 2;
        string args = "-nostdin -loglevel error -f image2pipe -c:v mjpeg -framerate 10 -i - " +
            // els fotogrames de l'Edge poden venir a una altra mida que la pagina: primer a la mida de la pagina (on es va mesurar
            // on es el video), despres el retall
            "-vf \"scale=" + c.W + ":" + c.H + ",crop=" + w + ":" + h + ":" + x + ":" + y + ",scale='min(1280,iw)':-2\" -c:v libx264 -preset veryfast -tune zerolatency -pix_fmt yuv420p -g 10 -sc_threshold 0 -an " +
            "-f hls -hls_time 1 -hls_list_size 6 -hls_flags delete_segments+omit_endlist -hls_segment_filename \"" + Path.Combine(d.Dir, "s%05d.ts") + "\" \"" + Path.Combine(d.Dir, "index.m3u8") + "\"";
        System.Diagnostics.ProcessStartInfo si = new System.Diagnostics.ProcessStartInfo(ff, args);
        si.UseShellExecute = false; si.CreateNoWindow = true; si.RedirectStandardInput = true; si.RedirectStandardError = true;
        d.P = System.Diagnostics.Process.Start(si);
        d.P.ErrorDataReceived += delegate (object o, System.Diagnostics.DataReceivedEventArgs e) { if (!string.IsNullOrEmpty(e.Data)) { Console.WriteLine("  Camera (directe): " + e.Data); d.Error = e.Data; lock (lk) darrerErrorDirecte[id] = e.Data; } };
        d.P.BeginErrorReadLine();
        // els fotogrames de l'Edge (es confirmen fora del fil que els llegeix)
        c.Pag.Esdeveniment = delegate (string m, Dictionary<string, object> pr)
        {
            if (m != "Page.screencastFrame" || pr == null) return;
            try { d.Darrer = Convert.FromBase64String((string)pr["data"]); d.DarrerQuan = DateTime.Now; } catch { }
            object sid = pr.ContainsKey("sessionId") ? pr["sessionId"] : 0;
            ThreadPool.QueueUserWorkItem(delegate { try { c.Pag.Envia("Page.screencastFrameAck", CasaServidor.Dic("sessionId", sid), 3000); } catch { } });
        };
        try { c.Pag.Envia("Page.startScreencast", CasaServidor.Dic("format", "jpeg", "quality", 80, "everyNthFrame", 1), 5000); } catch { }
        lock (lk) directes[id] = d;
        Thread t = new Thread(delegate () { Bomba(d); });
        t.IsBackground = true; t.Start();
        return d;
    }

    static void Bomba(Directe d)
    {
        Stream entrada = d.P.StandardInput.BaseStream;
        DateTime revisa = DateTime.Now, captura = DateTime.MinValue;
        try
        {
            while (d.Viu && !d.P.HasExited)
            {
                DateTime t0 = DateTime.Now;
                if ((t0 - d.Vist).TotalSeconds > 45) break;
                d.C.Vist = t0; d.C.Aparcada = false;
                // si l'Edge no envia fotogrames (finestra amagada...), una captura cada mig segon
                if ((t0 - d.DarrerQuan).TotalMilliseconds > 1000 && (t0 - captura).TotalMilliseconds > 500)
                {
                    captura = t0;
                    try { Dictionary<string, object> r = d.C.Pag.Envia("Page.captureScreenshot", CasaServidor.Dic("format", "jpeg", "quality", 80), 5000); d.Darrer = Convert.FromBase64String((string)r["data"]); } catch { }
                }
                // de tant en tant, que la web continui al directe (tornar-hi si ha sortit)
                if ((t0 - revisa).TotalSeconds > 8) { revisa = t0; try { Imatge(d.Id, false, 300); } catch { } }
                byte[] b = d.Darrer;
                if (b != null) { entrada.Write(b, 0, b.Length); entrada.Flush(); }
                int falta = 100 - (int)(DateTime.Now - t0).TotalMilliseconds;
                if (falta > 0) Thread.Sleep(falta);
            }
        }
        catch (Exception e) { Console.WriteLine("  Camera (directe): " + e.Message); }
        AturaDirecte(d);
    }

    static void AturaDirecte(Directe d)
    {
        d.Viu = false;
        lock (lk) { Directe a; if (directes.TryGetValue(d.Id, out a) && a == d) directes.Remove(d.Id); }
        try { d.C.Pag.Esdeveniment = null; d.C.Pag.Envia("Page.stopScreencast", null, 3000); } catch { }
        try { d.P.StandardInput.Close(); } catch { }
        try { if (!d.P.WaitForExit(3000)) d.P.Kill(); } catch { }
        try { Directory.Delete(d.Dir, true); } catch { }
    }

    static void ServeixDirecte(string id, string f, HttpListenerResponse res)
    {
        Directe d = IniciaDirecte(id);
        d.Vist = DateTime.Now;
        if (f == "" || f == "index.m3u8")
        {
            // la primera vegada s'espera que hi hagi un parell de trossos
            string pl = Path.Combine(d.Dir, "index.m3u8");
            for (int i = 0; i < 80; i++)
            {
                if (File.Exists(pl)) { string t0 = ""; try { t0 = File.ReadAllText(pl); } catch { } if (System.Text.RegularExpressions.Regex.Matches(t0, "\\.ts").Count >= 2) break; }
                if (d.P.HasExited) throw new Exception("ffmpeg: " + (d.Error != "" ? d.Error : "s'ha aturat"));
                Thread.Sleep(150);
            }
            string t = File.ReadAllText(pl);
            StringBuilder sb = new StringBuilder();
            foreach (string l in t.Replace("\r", "").Split('\n'))
            {
                if (l.Length > 0 && !l.StartsWith("#")) sb.Append("stream?id=" + Uri.EscapeDataString(id) + "&f=" + Uri.EscapeDataString(l.Trim()) + "\n");
                else sb.Append(l + "\n");
            }
            byte[] b = Encoding.UTF8.GetBytes(sb.ToString());
            res.ContentType = "application/vnd.apple.mpegurl";
            res.AddHeader("Cache-Control", "no-cache, no-store");
            res.ContentLength64 = b.Length;
            res.OutputStream.Write(b, 0, b.Length);
            return;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(f, "^s\\d+\\.ts$")) { CasaServidor.Error(res, 400, "tros"); return; }
        string fit = Path.Combine(d.Dir, f);
        if (!File.Exists(fit)) { CasaServidor.Error(res, 404, "tros"); return; }
        byte[] seg = File.ReadAllBytes(fit);
        res.ContentType = "video/mp2t";
        res.ContentLength64 = seg.Length;
        res.OutputStream.Write(seg, 0, seg.Length);
    }

    static void BuscaVideo(Captura c)
    {
        c.Buscat = DateTime.Now;
        try
        {
            const string VJS = "(function(){var v=document.querySelectorAll('video,canvas'),b=null,a=0,i,r;" +
                "for(i=0;i<v.length;i++){r=v[i].getBoundingClientRect();if(r.width>160&&r.height>90&&r.width*r.height>a){a=r.width*r.height;b=r;}}" +
                "if(!b)return '';var x=Math.max(0,b.left),y=Math.max(0,b.top),w=Math.min(innerWidth,b.right)-x,h=Math.min(innerHeight,b.bottom)-y;" +
                "if(w<160||h<90)return '';return [x,y,w,h].map(Math.round).join(',');})()";
            // el video mes gran de tots els marcs
            double[] mx = null; double area = 0;
            foreach (Marc m in Marcs(c))
            {
                string rm;
                try { rm = Convert.ToString(AvaluaMarc(c, m, VJS, 3000)); } catch { continue; }
                if (string.IsNullOrEmpty(rm)) continue;
                string[] a = rm.Split(',');
                double[] v = new double[4];
                for (int k = 0; k < 4; k++) v[k] = double.Parse(a[k], System.Globalization.CultureInfo.InvariantCulture);
                if (v[2] * v[3] <= area) continue;
                double[] o = OrigenMarc(c, m);
                v[0] += o[0]; v[1] += o[1];
                area = v[2] * v[3]; mx = v;
            }
            if (mx == null) return;
            lock (c.Lk)
            {
                c.Cx = mx[0]; c.Cy = mx[1]; c.Cw = mx[2]; c.Ch = mx[3];
                c.Retall = true; c.VideoTrobat = true;
            }
        }
        catch { }
    }

    static void ClicReal(Captura c, string xy)
    {
        string[] a = xy.Split(',');
        double x = double.Parse(a[0], System.Globalization.CultureInfo.InvariantCulture), y = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
        c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mouseMoved", "x", x, "y", y), 5000);
        c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mousePressed", "x", x, "y", y, "button", "left", "buttons", 1, "clickCount", 1), 5000);
        c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mouseReleased", "x", x, "y", y, "button", "left", "buttons", 0, "clickCount", 1), 5000);
    }

    // Que ha fet el servidor amb les cameres (dades/cameres-diagnostic.txt, les darreres linies)
    static readonly Dictionary<string, string> darrerDiag = new Dictionary<string, string>();
    static void Registre(Captura c, string txt)
    {
        string ant;
        lock (darrerDiag) { if (darrerDiag.TryGetValue(c.Id, out ant) && ant == txt) return; darrerDiag[c.Id] = txt; }
        try
        {
            string f = Path.Combine(CasaServidor.DirDades, "cameres-diagnostic.txt");
            string l = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + c.Id + " " + txt + Environment.NewLine;
            if (File.Exists(f) && new FileInfo(f).Length > 60000) File.WriteAllText(f, "");
            File.AppendAllText(f, l);
            Console.WriteLine("  Cameres: " + c.Id + " " + txt);
        }
        catch { }
    }

    // L'element marcat (data-hearth-pas): se li posa el focus i es prem Enter amb una tecla de debo.
    // Si no accepta el focus directament, s'hi arriba amb Tab des del camp de la contrasenya.
    static bool PremMarcat(Captura c, Marc m)
    {
        string r = Convert.ToString(AvaluaMarc(c, m, "(function(){var b=document.querySelector('[data-hearth-pas]');if(!b)return '';" +
            "try{b.focus();}catch(e){}if(document.activeElement==b)return 'F';" +
            "var ps=document.querySelectorAll('input[type=password]'),i;for(i=0;i<ps.length;i++){var r=ps[i].getBoundingClientRect();if(r.width>4&&r.height>4){ps[i].focus();return 'T';}}return '';})()", 3000));
        if (r == "F") { NavTecla(c.Pag, "Enter"); Registre(c, "focus i Enter"); return true; }
        if (r != "T") return false;
        for (int i = 0; i < 10; i++)
        {
            NavTecla(c.Pag, "Tab");
            Thread.Sleep(80);
            object a = AvaluaMarc(c, m, "(function(){var e=document.activeElement;return !!(e&&e.hasAttribute&&e.hasAttribute('data-hearth-pas'));})()", 3000);
            if (a is bool && (bool)a) { NavTecla(c.Pag, "Enter"); Registre(c, "Tab (" + (i + 1) + ") i Enter"); return true; }
        }
        return false;
    }

    static bool EntraSol(Captura c)
    {
        string r = null; Marc mr = null;
        foreach (Marc m in Marcs(c))
        {
            string rm;
            try { rm = Convert.ToString(AvaluaMarc(c, m, LOGIN_JS, 4000)); } catch { continue; }
            if (!string.IsNullOrEmpty(rm) && rm.IndexOf('|') >= 0) { r = rm; mr = m; break; }
        }
        if (r == null) return false;
        double[] om = OrigenMarc(c, mr);
        string[] pb = r.Split('|');
        pb[0] = MouXY(pb[0], om);
        if (pb[1] != "") pb[1] = MouXY(pb[1], om);
        // com a molt un intent cada 30 s, per no bloquejar el compte
        if ((DateTime.Now - c.Entrat).TotalSeconds < 60) return true;
        c.Entrat = DateTime.Now;
        // l'Edge nomes deixa fer servir la contrasenya emplenada despres d'un gest de debo: primer un clic al camp
        if (pb[1] == "" || !PremMarcat(c, mr))
        {
            if (pb[1] != "") ClicReal(c, pb[1]);
            else { ClicReal(c, pb[0]); Thread.Sleep(300); NavTecla(c.Pag, "Enter"); }
        }
        Registre(c, "inici de sessio: camp " + pb[0] + ", boto " + (pb[1] != "" ? pb[1] : "(Enter)"));
        Thread.Sleep(4000);
        if (c.Sx > 0 || c.Sy > 0) Edge.Avalua(c.Pag, string.Format(System.Globalization.CultureInfo.InvariantCulture, "(function(){{window.scrollTo({0},{1});return 1;}})()", c.Sx, c.Sy), 3000);
        return true;
    }

    static void Clic(string id, double fx, double fy)
    {
        Captura c = Obre(id);
        double x = c.Cx + fx * c.Cw, y = c.Cy + fy * c.Ch;
        if (c.Mobil)
        {
            // webs de mobil: un toc de debo (moltes nomes escolten tocs)
            object[] pt = new object[] { CasaServidor.Dic("x", x, "y", y) };
            c.Pag.Envia("Input.dispatchTouchEvent", CasaServidor.Dic("type", "touchStart", "touchPoints", pt), 5000);
            c.Pag.Envia("Input.dispatchTouchEvent", CasaServidor.Dic("type", "touchEnd", "touchPoints", new object[0]), 5000);
        }
        else
        {
            c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mouseMoved", "x", x, "y", y), 5000);
            Thread.Sleep(40);
            c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mousePressed", "x", x, "y", y, "button", "left", "buttons", 1, "clickCount", 1), 5000);
            c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mouseReleased", "x", x, "y", y, "button", "left", "buttons", 0, "clickCount", 1), 5000);
        }
        c.Quan = DateTime.MinValue;
    }

    static void Roda(string id, int dy, int dx, double fx, double fy)
    {
        Captura c = Obre(id);
        // on es mou importa: una llista o un mapa dins la pagina es mou ella sola
        double x = c.Cx + (fx >= 0 ? fx : 0.5) * c.Cw, y = c.Cy + (fy >= 0 ? fy : 0.5) * c.Ch;
        c.Pag.Envia("Input.dispatchMouseEvent", CasaServidor.Dic("type", "mouseWheel", "x", x, "y", y, "deltaX", dx, "deltaY", dy), 5000);
        c.Quan = DateTime.MinValue;
    }

    public static void Api(string nom, Dictionary<string, string> q, HttpListenerContext ctx)
    {
        HttpListenerResponse res = ctx.Response;
        string id = CasaServidor.Q(q, "id");
        try
        {
            switch (nom)
            {
                case "imatge":
                    {
                        int min;
                        if (!int.TryParse(CasaServidor.Q(q, "min"), out min)) min = 800;
                        byte[] b = Imatge(id, CasaServidor.Q(q, "completa") == "1", Math.Max(id.StartsWith("nav-") ? 80 : 300, min));
                        res.ContentType = "image/jpeg";
                        // cada adreca es unica (porta l'hora): es pot guardar, i aixi la imatge ja carregada es mostra sense tornar-la a baixar (no fa pampallugues)
                        res.AddHeader("Cache-Control", "private, max-age=120");
                        res.ContentLength64 = b.Length;
                        res.OutputStream.Write(b, 0, b.Length);
                        return;
                    }
                case "diag":
                    {
                        string t;
                        lock (darrerDiag) darrerDiag.TryGetValue(id, out t);
                        CasaServidor.Json(res, CasaServidor.Dic("text", t ?? ""));
                        return;
                    }
                case "clic":
                    Clic(id, double.Parse(CasaServidor.Q(q, "x"), System.Globalization.CultureInfo.InvariantCulture), double.Parse(CasaServidor.Q(q, "y"), System.Globalization.CultureInfo.InvariantCulture));
                    CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                    return;
                case "roda":
                    {
                        int dx; int.TryParse(CasaServidor.Q(q, "dx"), out dx);
                        double fx, fy;
                        if (!double.TryParse(CasaServidor.Q(q, "x"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fx)) fx = -1;
                        if (!double.TryParse(CasaServidor.Q(q, "y"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fy)) fy = -1;
                        Roda(id, int.Parse(CasaServidor.Q(q, "d")), dx, fx, fy);
                    }
                    CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                    return;
                case "nav-obre":
                    {
                        int w, h; int.TryParse(CasaServidor.Q(q, "w"), out w); int.TryParse(CasaServidor.Q(q, "h"), out h);
                        if (!id.StartsWith("nav-")) throw new Exception("id");
                        w = Math.Max(240, Math.Min(2000, w)); h = Math.Max(240, Math.Min(2000, h));
                        double dsf;
                        if (!double.TryParse(CasaServidor.Q(q, "dsf"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out dsf)) dsf = 1;
                        dsf = Math.Max(1, Math.Min(2, dsf));
                        ObreNav(id, w, h, CasaServidor.Q(q, "mobil") == "1", dsf);
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-ves":
                    {
                        Captura c = Obre(id);
                        c.Zoom = 1;
                        c.Pag.Envia("Page.navigate", CasaServidor.Dic("url", NavUrl(CasaServidor.Q(q, "u"))), 15000);
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-enrere":
                case "nav-endavant":
                    {
                        Captura c = Obre(id);
                        Edge.Avalua(c.Pag, nom == "nav-enrere" ? "history.back(),1" : "history.forward(),1", 5000);
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-escriu":
                    {
                        // substitueix el que hi ha al camp actiu pel text (i, si cal, prem Enter)
                        Captura c = Obre(id);
                        Edge.Avalua(c.Pag, "(function(){var e=document.activeElement;if(!e)return 0;if(e.isContentEditable){document.execCommand('selectAll');}else if(e.select){e.select();}return 1;})()", 5000);
                        string t = CasaServidor.Q(q, "t");
                        if (t != "") c.Pag.Envia("Input.insertText", CasaServidor.Dic("text", t), 5000);
                        else NavTecla(c.Pag, "Backspace");
                        if (CasaServidor.Q(q, "enter") == "1") NavTecla(c.Pag, "Enter");
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-recarrega":
                    {
                        Captura c = Obre(id);
                        c.Pag.Envia("Page.reload", null, 10000);
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-pessic":
                    {
                        // ampliar o reduir la web (pessigar a la pantalla): zoom CSS de la pagina, mantenint el punt pessigat al seu lloc
                        Captura c = Obre(id);
                        double fx, fy, sc;
                        double.TryParse(CasaServidor.Q(q, "x"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fx);
                        double.TryParse(CasaServidor.Q(q, "y"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fy);
                        if (!double.TryParse(CasaServidor.Q(q, "s"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out sc)) sc = 1;
                        double nou = Math.Max(0.5, Math.Min(4, c.Zoom * sc));
                        double px = fx * c.W, py = fy * c.H, f = nou / c.Zoom;
                        c.Zoom = nou;
                        Edge.Avalua(c.Pag, string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "(function(){{var d=document.documentElement,x=window.scrollX,y=window.scrollY;d.style.zoom={0};window.scrollTo((x+{1})*{3}-{1},(y+{2})*{3}-{2});return 1;}})()", nou, px, py, f), 5000);
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-tecla":
                    {
                        Captura c = Obre(id);
                        NavTecla(c.Pag, CasaServidor.Q(q, "k"));
                        c.Quan = DateTime.MinValue;
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "nav-que":
                    {
                        // que hi ha en aquest punt de la pagina: si es un camp per escriure, l'aparell obre el teclat de seguida
                        Captura c = Obre(id);
                        double fx, fy;
                        double.TryParse(CasaServidor.Q(q, "x"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fx);
                        double.TryParse(CasaServidor.Q(q, "y"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fy);
                        string js = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "(function(){{var e=document.elementFromPoint({0},{1});if(!e)return {{edita:false}};var t=(e.tagName||'').toLowerCase(),ty=(e.type||'').toLowerCase();" +
                            "var ed=t=='textarea'||(t=='input'&&!/^(button|submit|checkbox|radio|range|color|file|image|reset|hidden)$/.test(ty))||e.isContentEditable===true;" +
                            "return {{edita:ed,valor:ed?(e.isContentEditable?(e.innerText||''):(e.value||'')).substring(0,2000):'',contrasenya:ty=='password'}};}})()",
                            fx * c.Cw, fy * c.Ch);
                        object v = Edge.Avalua(c.Pag, js, 3000);
                        CasaServidor.Text(res, new JavaScriptSerializer().Serialize(v), "application/json");
                        return;
                    }
                case "nav-info":
                    {
                        Captura c = Obre(id);
                        object v = Edge.Avalua(c.Pag, NAV_INFO, 5000);
                        Dictionary<string, object> vi = v as Dictionary<string, object>;
                        if (vi != null && vi.ContainsKey("url") && vi["url"] != null) lock (lk) navAdreca[id] = vi["url"].ToString();
                        CasaServidor.Text(res, new JavaScriptSerializer().Serialize(v), "application/json");
                        return;
                    }
                case "recarrega":
                    Obre(id).Pag.Envia("Page.reload", null, 10000);
                    CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                    return;
                case "mostra":
                case "amaga":
                    Edge.Finestra(Obre(id).Target, nom == "mostra");
                    CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                    return;
                case "stream":
                    ServeixDirecte(id, CasaServidor.Q(q, "f"), res);
                    return;
                case "stream-error":
                    {
                        string e; lock (lk) darrerErrorDirecte.TryGetValue(id, out e);
                        Directe d0; lock (lk) directes.TryGetValue(id, out d0);
                        CasaServidor.Json(res, CasaServidor.Dic("error", e ?? "", "viu", d0 != null && d0.Viu && d0.P != null && !d0.P.HasExited, "fotogrames", d0 != null && d0.Darrer != null));
                        return;
                    }
                case "stream-atura":
                    {
                        Directe d;
                        lock (lk) directes.TryGetValue(id, out d);
                        if (d != null) AturaDirecte(d);
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
                case "tanca":
                    {
                        Captura c;
                        lock (lk) { obertes.TryGetValue(id, out c); obertes.Remove(id); }
                        if (c != null) { try { c.Pag.Tanca(); } catch { } try { Edge.TancaPagina(c.Target); } catch { } }
                        CasaServidor.Text(res, "{\"ok\":true}", "application/json");
                        return;
                    }
            }
            CasaServidor.Error(res, 404, "API desconeguda");
        }
        catch (Exception e)
        {
            Console.WriteLine("  Webs: " + e.Message);
            try { CasaServidor.Error(res, 503, e.Message); } catch { }
        }
    }
}
