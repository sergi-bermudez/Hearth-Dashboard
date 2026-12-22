// El so de l'Edge amagat al mesclador de volum de Windows (Core Audio): volum i silenci dels altaveus i de l'Edge,
// i si hi arriba senyal. Serveix per saber per que no se sent l'Spotify al PC, i per arreglar-ho. C# 5.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public static class SoWindows
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class EnumCom { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { int EnumAudioEndpoints(int f, int m, out IntPtr c); [PreserveSig] int GetDefaultAudioEndpoint(int f, int r, out IMMDevice d); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2 { int GetAudioSessionControl(IntPtr a, int b, out IntPtr c); int GetSimpleAudioVolume(IntPtr a, int b, out IntPtr c); [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e); }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, out IAudioSessionControl2 s); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int s);
        [PreserveSig] int GetDisplayName(out IntPtr s); [PreserveSig] int SetDisplayName(IntPtr s, IntPtr c);
        [PreserveSig] int GetIconPath(out IntPtr s); [PreserveSig] int SetIconPath(IntPtr s, IntPtr c);
        [PreserveSig] int GetGroupingParam(out Guid g); [PreserveSig] int SetGroupingParam(ref Guid g, IntPtr c);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr n); [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int GetSessionIdentifier(out IntPtr s); [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr s);
        [PreserveSig] int GetProcessId(out uint pid);
    }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume { [PreserveSig] int SetMasterVolume(float v, IntPtr c); [PreserveSig] int GetMasterVolume(out float v); [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, IntPtr c); [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m); }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation { [PreserveSig] int GetPeakValue(out float p); }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        int A(); int B(); int C(); int D(); int E(); int F();
        [PreserveSig] int GetMasterVolumeLevelScalar(out float v);
        int G(); int H(); int I(); int J(); int K();
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
    }

    // Els processos de l'Edge amagat (els diu ell mateix), no els de l'Edge de l'usuari
    static HashSet<uint> Pids()
    {
        HashSet<uint> l = new HashSet<uint>();
        Cdp b = Edge.Navegador();
        try
        {
            Dictionary<string, object> r = b.Envia("SystemInfo.getProcessInfo", null, 5000);
            object x;
            if (r != null && !r.ContainsKey("processInfo") && r.TryGetValue("result", out x)) r = x as Dictionary<string, object>;
            if (r != null && r.TryGetValue("processInfo", out x))
                foreach (object o in (System.Collections.IEnumerable)x) { Dictionary<string, object> p = o as Dictionary<string, object>; if (p != null && p.ContainsKey("id")) l.Add(Convert.ToUInt32(p["id"])); }
        }
        finally { b.Tanca(); }
        return l;
    }

    // arregla: si l'Edge amagat esta silenciat o gairebe a zero al mesclador, el torna a posar. Mai toca el volum general
    public static Dictionary<string, object> Mira(bool arregla)
    {
        Dictionary<string, object> r = null; Exception err = null;
        Thread t = new Thread(delegate () { try { r = Fes(arregla); } catch (Exception e) { err = e; } });
        t.SetApartmentState(ApartmentState.MTA); t.IsBackground = true; t.Start();
        if (!t.Join(12000)) throw new Exception("El so de Windows no respon");
        if (err != null) throw err;
        return r;
    }

    static Dictionary<string, object> Fes(bool arregla)
    {
        Dictionary<string, object> r = new Dictionary<string, object>();
        IMMDeviceEnumerator en = (IMMDeviceEnumerator)new EnumCom();
        IMMDevice dev;
        if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null) { r["altaveus"] = false; return r; }
        r["altaveus"] = true;
        object o; Guid g = typeof(IAudioEndpointVolume).GUID;
        if (dev.Activate(ref g, 23, IntPtr.Zero, out o) == 0)
        {
            IAudioEndpointVolume ev = (IAudioEndpointVolume)o; float v; bool m;
            if (ev.GetMasterVolumeLevelScalar(out v) == 0) r["volumPC"] = (int)Math.Round(v * 100);
            if (ev.GetMute(out m) == 0) r["mutPC"] = m;
        }
        HashSet<uint> pids = Pids();
        List<object> ss = new List<object>();
        g = typeof(IAudioSessionManager2).GUID;
        if (dev.Activate(ref g, 23, IntPtr.Zero, out o) == 0)
        {
            IAudioSessionEnumerator e; int n;
            if (((IAudioSessionManager2)o).GetSessionEnumerator(out e) == 0 && e.GetCount(out n) == 0)
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 c; uint pid; int estat;
                    if (e.GetSession(i, out c) != 0 || c == null) continue;
                    c.GetProcessId(out pid); if (!pids.Contains(pid)) continue;
                    c.GetState(out estat);
                    ISimpleAudioVolume sv = (ISimpleAudioVolume)c; float v = 1, pic = 0; bool m = false;
                    sv.GetMasterVolume(out v); sv.GetMute(out m);
                    if (arregla) { if (m) sv.SetMute(false, IntPtr.Zero); if (v < 0.2f) sv.SetMasterVolume(1f, IntPtr.Zero); }
                    IAudioMeterInformation mt = c as IAudioMeterInformation;
                    for (int k = 0; mt != null && k < 15; k++) { float p; if (mt.GetPeakValue(out p) == 0 && p > pic) pic = p; Thread.Sleep(60); }
                    ss.Add(CasaServidor.Dic("activa", estat == 1, "volum", (int)Math.Round(v * 100), "mut", m, "senyal", pic > 0.0001f ? Math.Max(1, (int)Math.Round(pic * 100)) : 0));
                }
        }
        r["edge"] = ss;
        return r;
    }
}
