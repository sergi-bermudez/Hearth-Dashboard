// Edge propi del servidor, controlat pel protocol DevTools (Spotify, webs, Google Fotos). C# 5.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public class Cdp
{
    ClientWebSocket ws;
    int seguent;
    readonly object lk = new object(), lkEnvia = new object();
    readonly Dictionary<int, Pendent> pendents = new Dictionary<int, Pendent>();
    public Action<string, Dictionary<string, object>> Esdeveniment;

    class Pendent { public ManualResetEvent Fet = new ManualResetEvent(false); public Dictionary<string, object> Dades; }

    public bool Viu { get { return ws != null && ws.State == WebSocketState.Open; } }

    public void Connecta(string url)
    {
        ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        if (!ws.ConnectAsync(new Uri(url), CancellationToken.None).Wait(8000)) throw new Exception("No puc connectar amb l'Edge");
        Thread t = new Thread(Llegeix);
        t.IsBackground = true;
        t.Start();
    }

    public void Tanca()
    {
        try { if (ws != null) ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(2000); } catch { }
    }

    void Llegeix()
    {
        byte[] buf = new byte[65536];
        MemoryStream ms = new MemoryStream();
        JavaScriptSerializer js = new JavaScriptSerializer();
        js.MaxJsonLength = int.MaxValue;
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                if (r.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                string txt = Encoding.UTF8.GetString(ms.ToArray());
                ms.SetLength(0);
                Dictionary<string, object> d;
                try { d = js.DeserializeObject(txt) as Dictionary<string, object>; } catch { continue; }
                if (d == null) continue;
                if (d.ContainsKey("id"))
                {
                    int id = Convert.ToInt32(d["id"]);
                    Pendent p = null;
                    lock (lk) { if (pendents.TryGetValue(id, out p)) pendents.Remove(id); }
                    if (p != null) { p.Dades = d; p.Fet.Set(); }
                }
                else if (d.ContainsKey("method") && Esdeveniment != null)
                {
                    try { Esdeveniment((string)d["method"], d.ContainsKey("params") ? d["params"] as Dictionary<string, object> : null); } catch { }
                }
            }
        }
        catch { }
        lock (lk)
        {
            foreach (Pendent p in pendents.Values) p.Fet.Set();
            pendents.Clear();
        }
    }

    public Dictionary<string, object> Envia(string metode, Dictionary<string, object> prm, int ms)
    {
        if (!Viu) throw new Exception("Connexio amb l'Edge tancada");
        int id = Interlocked.Increment(ref seguent);
        Pendent p = new Pendent();
        lock (lk) pendents[id] = p;
        Dictionary<string, object> m = new Dictionary<string, object>();
        m["id"] = id; m["method"] = metode; m["params"] = prm ?? new Dictionary<string, object>();
        JavaScriptSerializer js = new JavaScriptSerializer();
        js.MaxJsonLength = int.MaxValue;
        byte[] b = Encoding.UTF8.GetBytes(js.Serialize(m));
        lock (lkEnvia) ws.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, CancellationToken.None).Wait(5000);
        if (!p.Fet.WaitOne(ms)) { lock (lk) pendents.Remove(id); throw new TimeoutException(metode + ": no respon"); }
        if (p.Dades == null) throw new Exception("Connexio amb l'Edge tancada");
        if (p.Dades.ContainsKey("error"))
        {
            Dictionary<string, object> e = p.Dades["error"] as Dictionary<string, object>;
            throw new Exception(e != null && e.ContainsKey("message") ? e["message"].ToString() : "Error de l'Edge");
        }
        return p.Dades.ContainsKey("result") ? p.Dades["result"] as Dictionary<string, object> : new Dictionary<string, object>();
    }
}


public static class Edge
{
    public const int PORT = 9333;
    static Process proc;
    static readonly object lk = new object();

    // ---------- Finestres invisibles ----------
    // Totes les finestres d'aquest Edge es queden fora de la pantalla i sense icona a la barra de tasques ni a Alt+Tab,
    // tambe les que s'obren soles (finestres emergents). Nomes es veuen les que Hearth mostra a proposit (per iniciar sessio).
    static readonly HashSet<long> visibles = new HashSet<long>();
    static Timer amagador;
    static int amagant;
    static int pidNavegador;
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint c);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;

    static void IniciaAmagador() { lock (lk) if (amagador == null) amagador = new Timer(delegate { Amaga(); }, null, 3000, 2500); }
    static void Amaga()
    {
        if (Interlocked.Exchange(ref amagant, 1) == 1) return;
        try
        {
            if (!Viu()) return;
            Dictionary<string, object> v = Json("http://127.0.0.1:" + PORT + "/json/version", "GET") as Dictionary<string, object>;
            Cdp b = new Cdp();
            b.Connecta((string)v["webSocketDebuggerUrl"]);
            try
            {
                // 1) cada finestra que no s'hagi de veure, fora de la pantalla
                object[] ts = b.Envia("Target.getTargets", null, 5000)["targetInfos"] as object[];
                HashSet<long> fetes = new HashSet<long>();
                if (ts != null) foreach (object o in ts)
                    {
                        Dictionary<string, object> t = o as Dictionary<string, object>;
                        if (t == null || (string)t["type"] != "page") continue;
                        try
                        {
                            Dictionary<string, object> w = b.Envia("Browser.getWindowForTarget", CasaServidor.Dic("targetId", t["targetId"]), 3000);
                            long wid = Convert.ToInt64(w["windowId"]);
                            if (fetes.Contains(wid)) continue;
                            fetes.Add(wid);
                            bool vis; lock (lk) vis = visibles.Contains(wid);
                            if (vis) continue;
                            Dictionary<string, object> bd = w["bounds"] as Dictionary<string, object>;
                            string st = bd != null && bd.ContainsKey("windowState") ? (string)bd["windowState"] : "normal";
                            int left = bd != null && bd.ContainsKey("left") ? Convert.ToInt32(bd["left"]) : 0;
                            if (st == "normal" && left <= -10000) continue;
                            if (st != "normal") b.Envia("Browser.setWindowBounds", CasaServidor.Dic("windowId", wid, "bounds", CasaServidor.Dic("windowState", "normal")), 3000);
                            b.Envia("Browser.setWindowBounds", CasaServidor.Dic("windowId", wid, "bounds", CasaServidor.Dic("left", -12000, "top", -12000, "width", 1150, "height", 820)), 3000);
                        }
                        catch { }
                    }
                // el proces principal d'aquest Edge (no el de l'Edge de l'usuari)
                if (pidNavegador == 0 || !ProcesViu(pidNavegador))
                {
                    pidNavegador = 0;
                    object[] ps = b.Envia("SystemInfo.getProcessInfo", null, 5000)["processInfo"] as object[];
                    if (ps != null) foreach (object o in ps) { Dictionary<string, object> pi = o as Dictionary<string, object>; if (pi != null && (string)pi["type"] == "browser") pidNavegador = Convert.ToInt32(pi["id"]); }
                }
            }
            finally { b.Tanca(); }
            // 2) les finestres de fora de la pantalla, sense icona a la barra de tasques ni a Alt+Tab
            int pid = pidNavegador;
            if (pid == 0) return;
            EnumWindows(delegate (IntPtr h, IntPtr p)
            {
                int wp;
                GetWindowThreadProcessId(h, out wp);
                if (wp != pid || !IsWindowVisible(h) || IsIconic(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                bool fora = r.R < -5000 || r.B < -5000;
                int ex = GetWindowLong(h, GWL_EXSTYLE);
                int nou = fora ? (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW : ex & ~WS_EX_TOOLWINDOW;
                if (nou != ex)
                {
                    // la barra de tasques nomes se n'adona si la finestra s'amaga i es torna a mostrar (fora de la pantalla no es veu)
                    ShowWindow(h, 0);
                    SetWindowLong(h, GWL_EXSTYLE, nou);
                    ShowWindow(h, fora ? 4 : 5);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        finally { amagant = 0; }
    }
    static bool ProcesViu(int pid) { try { Process p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }

    public static string Ruta()
    {
        string[] llocs = {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Edge\Application\msedge.exe") };
        foreach (string l in llocs) if (File.Exists(l)) return l;
        return null;
    }

    public static string Http(string url, string metode)
    {
        HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
        rq.Method = metode; rq.Timeout = 4000; rq.Proxy = null;
        using (WebResponse rs = rq.GetResponse())
        using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
    }

    public static object Json(string url, string metode)
    {
        JavaScriptSerializer js = new JavaScriptSerializer();
        js.MaxJsonLength = int.MaxValue;
        return js.DeserializeObject(Http(url, metode));
    }

    // canvia-ho quan canvien les opcions d'engegada, perque l'Edge que ja corre es reinici\u00ef
    const string ARGS_VERSIO = "4";

    // Les pagines del servidor van en finestres amagades: algunes webs (cameres, videos) s'aturen si creuen que no es veuen.
    // Se'ls fa creure que la finestra es visible i te el focus.
    public const string VISIBLE_SCRIPT = "(function(){try{Object.defineProperty(document,'visibilityState',{get:function(){return 'visible';},configurable:true});" +
        "Object.defineProperty(document,'hidden',{get:function(){return false;},configurable:true});" +
        "Object.defineProperty(document,'webkitVisibilityState',{get:function(){return 'visible';},configurable:true});" +
        "document.hasFocus=function(){return true;};" +
        "var st=function(e){e.stopImmediatePropagation();};document.addEventListener('visibilitychange',st,true);document.addEventListener('webkitvisibilitychange',st,true);" +
        "window.addEventListener('blur',st,true);window.addEventListener('pagehide',st,true);}catch(e){}})();";

    public static void FesVisible(Cdp p)
    {
        try { p.Envia("Page.addScriptToEvaluateOnNewDocument", CasaServidor.Dic("source", VISIBLE_SCRIPT), 5000); } catch { }
        try { p.Envia("Emulation.setFocusEmulationEnabled", CasaServidor.Dic("enabled", true), 5000); } catch { }
        try { p.Envia("Page.setWebLifecycleState", CasaServidor.Dic("state", "active"), 5000); } catch { }
    }

    public static bool Viu()
    {
        try { Http("http://127.0.0.1:" + PORT + "/json/version", "GET"); return true; } catch { return false; }
    }

    // Engega l'Edge del servidor (amagat) si no ho est\u00e0
    public static void Assegura()
    {
        IniciaAmagador();
        lock (lk)
        {
            string perfil0 = Path.Combine(CasaServidor.DirDades, "edge-perfil");
            string marca = Path.Combine(perfil0, "hearth-args.txt");
            if (Viu())
            {
                // un Edge engegat per una versio anterior (amb altres opcions): es reinicia un cop
                string ant = ""; try { ant = File.ReadAllText(marca); } catch { }
                if (ant == ARGS_VERSIO) return;
                try { Cdp b0 = new Cdp(); Dictionary<string, object> v0 = Json("http://127.0.0.1:" + PORT + "/json/version", "GET") as Dictionary<string, object>; b0.Connecta((string)v0["webSocketDebuggerUrl"]); try { b0.Envia("Browser.close", null, 3000); } catch { } b0.Tanca(); } catch { }
                for (int i = 0; i < 40 && Viu(); i++) Thread.Sleep(250);
                if (Viu()) return;
                Thread.Sleep(1500);
            }
            string exe = Ruta();
            if (exe == null) throw new Exception("No trobo el Microsoft Edge en aquest PC");
            string perfil = Path.Combine(CasaServidor.DirDades, "edge-perfil");
            Directory.CreateDirectory(perfil);
            string args = "--remote-debugging-port=" + PORT + " --remote-allow-origins=* --user-data-dir=\"" + perfil + "\" " +
                "--no-first-run --no-default-browser-check --hide-crash-restore-bubble --autoplay-policy=no-user-gesture-required " +
                "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
                "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling --disable-background-media-suspend " +
                "--window-size=1150,820 --window-position=-12000,-12000 about:blank";
            // l'Edge no ha de recuperar les pestanyes de la vegada anterior (cada modul obre les que necessita)
            try { string sd = Path.Combine(Path.Combine(perfil, "Default"), "Sessions"); if (Directory.Exists(sd)) Directory.Delete(sd, true); } catch { }
            foreach (string sf in new string[] { "Current Session", "Current Tabs", "Last Session", "Last Tabs" })
                try { string f = Path.Combine(Path.Combine(perfil, "Default"), sf); if (File.Exists(f)) File.Delete(f); } catch { }
            args = "--disable-session-crashed-bubble " + args;
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            proc = Process.Start(psi);
            for (int i = 0; i < 60 && !Viu(); i++) Thread.Sleep(250);
            if (!Viu()) throw new Exception("L'Edge no respon");
            try { File.WriteAllText(marca, ARGS_VERSIO); } catch { }
        }
    }

    public static void Reinicia()
    {
        lock (lk)
        {
            try { Cdp b = Navegador(); try { b.Envia("Browser.close", null, 3000); } catch { } b.Tanca(); } catch { }
            Thread.Sleep(1000);
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
            proc = null;
        }
        for (int i = 0; i < 20 && Viu(); i++) Thread.Sleep(250);
    }

    // Connexio al navegador (no a una pagina)
    public static Cdp Navegador()
    {
        Assegura();
        Dictionary<string, object> v = Json("http://127.0.0.1:" + PORT + "/json/version", "GET") as Dictionary<string, object>;
        Cdp b = new Cdp();
        b.Connecta((string)v["webSocketDebuggerUrl"]);
        return b;
    }

    public static string WsPagina(string targetId) { return "ws://127.0.0.1:" + PORT + "/devtools/page/" + targetId; }

    // Llista de pestanyes: [targetId, url]
    public static List<string[]> Pagines()
    {
        Assegura();
        List<string[]> l = new List<string[]>();
        object[] llista = Json("http://127.0.0.1:" + PORT + "/json/list", "GET") as object[];
        if (llista != null)
            foreach (object o in llista)
            {
                Dictionary<string, object> t = o as Dictionary<string, object>;
                if (t != null && (string)t["type"] == "page") l.Add(new string[] { (string)t["id"], t.ContainsKey("url") ? (string)t["url"] : "" });
            }
        return l;
    }

    // Obre una finestra nova (amagada) amb una adre\u00e7a i en torna l'identificador
    public static string NovaPagina(string url)
    {
        Cdp b = Navegador();
        try
        {
            string id = (string)b.Envia("Target.createTarget", CasaServidor.Dic("url", url, "newWindow", true), 8000)["targetId"];
            try { MouFinestra(b, id, false); } catch { }
            return id;
        }
        finally { b.Tanca(); }
    }

    public static void TancaPagina(string id)
    {
        Cdp b = Navegador();
        try { b.Envia("Target.closeTarget", CasaServidor.Dic("targetId", id), 5000); } catch { }
        finally { b.Tanca(); }
    }

    public static void Finestra(string targetId, bool visible)
    {
        Cdp b = Navegador();
        try { MouFinestra(b, targetId, visible); }
        finally { b.Tanca(); }
    }

    static void MouFinestra(Cdp b, string id, bool visible)
    {
        object wid = b.Envia("Browser.getWindowForTarget", CasaServidor.Dic("targetId", id), 5000)["windowId"];
        lock (lk) { if (visible) visibles.Add(Convert.ToInt64(wid)); else visibles.Remove(Convert.ToInt64(wid)); }
        b.Envia("Browser.setWindowBounds", CasaServidor.Dic("windowId", wid, "bounds", CasaServidor.Dic("windowState", "normal")), 5000);
        b.Envia("Browser.setWindowBounds", CasaServidor.Dic("windowId", wid, "bounds",
            visible ? CasaServidor.Dic("left", 80, "top", 60, "width", 1150, "height", 820) : CasaServidor.Dic("left", -12000, "top", -12000, "width", 1150, "height", 820)), 5000);
        if (visible)
        {
            // maximitzada i al davant de tot, perqu\u00e8 es vegi a la pantalla del PC
            try { b.Envia("Browser.setWindowBounds", CasaServidor.Dic("windowId", wid, "bounds", CasaServidor.Dic("windowState", "maximized")), 5000); } catch { }
            try { b.Envia("Target.activateTarget", CasaServidor.Dic("targetId", id), 5000); } catch { }
            try { Cdp p = new Cdp(); p.Connecta(WsPagina(id)); p.Envia("Page.bringToFront", null, 5000); p.Tanca(); } catch { }
        }
    }

    // Valor d'un Runtime.evaluate (llan\u00e7a l'excepci\u00f3 de la pagina si n'hi ha)
    public static object Valor(Dictionary<string, object> r)
    {
        if (r == null) return null;
        if (r.ContainsKey("exceptionDetails"))
        {
            Dictionary<string, object> ex = r["exceptionDetails"] as Dictionary<string, object>;
            string msg = "Error a la pagina";
            if (ex != null && ex.ContainsKey("exception"))
            {
                Dictionary<string, object> e2 = ex["exception"] as Dictionary<string, object>;
                if (e2 != null && e2.ContainsKey("description")) msg = e2["description"].ToString().Split('\n')[0];
            }
            throw new Exception(msg);
        }
        Dictionary<string, object> res = r.ContainsKey("result") ? r["result"] as Dictionary<string, object> : null;
        return res != null && res.ContainsKey("value") ? res["value"] : null;
    }

    public static object Avalua(Cdp c, string expr, int ms)
    {
        return Valor(c.Envia("Runtime.evaluate", CasaServidor.Dic("expression", expr, "awaitPromise", true, "returnByValue", true), ms));
    }
}
