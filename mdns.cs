// Anuncia el servidor a la xarxa de casa amb un nom fix (hearth.local) per mDNS/Bonjour,
// perque l'iPad el trobi encara que canvii la IP del PC. C# 5.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

public static class Mdns
{
    static UdpClient udp;
    static Timer rejunta;
    public static string Nom = "hearth";
    static readonly IPAddress Grup = IPAddress.Parse("224.0.0.251");

    static List<IPAddress> Adreces() { return Adreces(false); }
    // totes=true inclou adaptadors virtuals (p. ex. el punt d'acces Wi-Fi del PC, 192.168.137.1)
    static List<IPAddress> Adreces(bool totes)
    {
        List<IPAddress> l = new List<IPAddress>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (!totes && (d.Contains("virtual") || d.Contains("vmware") || d.Contains("hyper-v") || d.Contains("vpn") || d.Contains("tailscale") || d.Contains("bluetooth"))) continue;
                foreach (UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254")) l.Add(a.Address);
            }
        }
        catch { }
        return l;
    }

    public static void Inicia(string nom)
    {
        if (!string.IsNullOrEmpty(nom)) Nom = nom.ToLowerInvariant();
        Thread t = new Thread(Escolta);
        t.IsBackground = true;
        t.Start();
    }

    static void Escolta()
    {
        for (int intent = 0; intent < 1000; intent++)
        {
            try
            {
                udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
                foreach (IPAddress a in Adreces(true)) { try { udp.JoinMulticastGroup(Grup, a); } catch { } }
                try { udp.JoinMulticastGroup(Grup); } catch { }
                Anuncia();
                // Si despres s'activa el punt d'acces o canvia la xarxa, s'hi torna a apuntar
                if (rejunta != null) rejunta.Dispose();
                rejunta = new Timer(delegate
                {
                    foreach (IPAddress a in Adreces(true)) { try { udp.JoinMulticastGroup(Grup, a); } catch { } }
                    if (Empremta() != anunciades) Anuncia();
                }, null, 60000, 60000);
                while (true)
                {
                    IPEndPoint de = new IPEndPoint(IPAddress.Any, 0);
                    byte[] b = udp.Receive(ref de);
                    try { Respon(b, de); } catch { }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("  mDNS (" + Nom + ".local): " + e.Message);
                try { udp.Close(); } catch { }
                Thread.Sleep(30000);
            }
        }
    }

    // Llegeix un nom DNS (amb punters de compressio)
    static string LlegeixNom(byte[] b, ref int o)
    {
        StringBuilder sb = new StringBuilder();
        int salts = 0, pos = o;
        bool saltat = false;
        while (pos < b.Length && salts < 20)
        {
            int n = b[pos];
            if (n == 0) { pos++; break; }
            if ((n & 0xC0) == 0xC0)
            {
                int p = (n & 0x3F) << 8 | b[pos + 1];
                if (!saltat) o = pos + 2;
                saltat = true; pos = p; salts++;
                continue;
            }
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(b, pos + 1, n));
            pos += n + 1;
        }
        if (!saltat) o = pos;
        return sb.ToString();
    }

    static void Respon(byte[] b, IPEndPoint de)
    {
        if (b.Length < 12) return;
        int flags = b[2] << 8 | b[3];
        if ((flags & 0x8000) != 0) return;            // es una resposta, no una pregunta
        int qd = b[4] << 8 | b[5], o = 12;
        string jo = Nom + ".local";
        for (int i = 0; i < qd && o < b.Length; i++)
        {
            string n = LlegeixNom(b, ref o);
            if (o + 4 > b.Length) return;
            int tipus = b[o] << 8 | b[o + 1], classe = (b[o + 2] << 8 | b[o + 3]) & 0x7FFF;
            bool unicast = (b[o + 2] & 0x80) != 0;
            o += 4;
            if (classe != 1) continue;
            bool delServei = (string.Equals(n, Servei, StringComparison.OrdinalIgnoreCase) && (tipus == 12 || tipus == 255))
                || (string.Equals(n, Instancia, StringComparison.OrdinalIgnoreCase) && (tipus == 33 || tipus == 16 || tipus == 255))
                || (string.Equals(n, Amfitrio, StringComparison.OrdinalIgnoreCase) && (tipus == 1 || tipus == 255));
            if (!delServei && (!string.Equals(n, jo, StringComparison.OrdinalIgnoreCase) || (tipus != 1 && tipus != 255))) continue;
            byte[] r = delServei ? PaquetServei(Tria(de.Address)) : Resposta(b[0], b[1], de.Address);
            if (r == null) return;
            if (unicast || de.Port != 5353) udp.Send(r, r.Length, de);
            else EnviaGrup(r, Tria(de.Address));
            return;
        }
    }

    // La IP del PC a la mateixa xarxa que l'aparell que pregunta (inclou el punt d'acces del PC)
    static IPAddress Tria(IPAddress qui)
    {
        List<IPAddress> l = Adreces();
        IPAddress tria = l.Count > 0 ? l[0] : null;
        if (qui != null)
        {
            byte[] q = qui.GetAddressBytes();
            foreach (IPAddress a in Adreces(true)) { byte[] x = a.GetAddressBytes(); if (x[0] == q[0] && x[1] == q[1] && x[2] == q[2]) { tria = a; break; } }
        }
        return tria;
    }

    // Al grup, per la xarxa que toca: si no es diu quina, el Windows en tria una (amb el punt d'acces engegat,
    // la resposta podia sortir per alli i no arribar mai a la Wi-Fi de casa)
    static readonly object pany = new object();
    static void EnviaGrup(byte[] r, IPAddress per)
    {
        lock (pany)
        {
            try { if (per != null) udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, per.GetAddressBytes()); } catch { }
            udp.Send(r, r.Length, new IPEndPoint(Grup, 5353));
        }
    }

    static string anunciades = "";
    static string Empremta() { string t = ""; foreach (IPAddress a in Adreces(true)) t += a + " "; return t; }

    static byte[] Resposta(byte id0, byte id1, IPAddress qui) { return Paquet(Tria(qui)); }

    // Resposta amb un registre A
    static byte[] Paquet(IPAddress tria)
    {
        if (tria == null) return null;
        List<byte> r = new List<byte>();
        r.AddRange(new byte[] { 0, 0, 0x84, 0x00, 0, 0, 0, 1, 0, 0, 0, 0 });
        foreach (string part in (Nom + ".local").Split('.')) { byte[] p = Encoding.UTF8.GetBytes(part); r.Add((byte)p.Length); r.AddRange(p); }
        r.Add(0);
        r.AddRange(new byte[] { 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4 });   // A, IN (cache flush), TTL 120 s, 4 bytes
        r.AddRange(tria.GetAddressBytes());
        return r.ToArray();
    }

    // ---------- Servei _hearth._tcp (DNS-SD) ----------
    // Els Android no saben obrir «hearth.local», pero si que busquen serveis. A mes, si n'hi ha mes d'un (casa, feina,
    // portatil), cadascun es distingeix pel seu identificador. L'amfitrio es unic: «hearth.local» el poden tenir tots.
    const string Servei = "_hearth._tcp.local";
    static string Amfitrio { get { return "hearth-" + Aparells.Id + ".local"; } }
    static string Instancia { get { return "hearth-" + Aparells.Id + "." + Servei; } }

    static void PosaNom(List<byte> r, string n)
    {
        foreach (string part in n.Split('.')) { byte[] p = Encoding.UTF8.GetBytes(part); r.Add((byte)p.Length); r.AddRange(p); }
        r.Add(0);
    }
    static void Registre(List<byte> r, string n, int tipus, bool unic, List<byte> dades)
    {
        PosaNom(r, n);
        r.AddRange(new byte[] { 0, (byte)tipus, (byte)(unic ? 0x80 : 0), 1, 0, 0, 0, 120, (byte)(dades.Count >> 8), (byte)dades.Count });
        r.AddRange(dades);
    }
    static void PosaText(List<byte> r, string t) { byte[] b = Encoding.UTF8.GetBytes(t); int n = Math.Min(255, b.Length); r.Add((byte)n); for (int i = 0; i < n; i++) r.Add(b[i]); }

    static byte[] PaquetServei(IPAddress ip)
    {
        if (ip == null) return null;
        List<byte> r = new List<byte>(), d = new List<byte>();
        r.AddRange(new byte[] { 0, 0, 0x84, 0x00, 0, 0, 0, 4, 0, 0, 0, 0 });
        PosaNom(d, Instancia); Registre(r, Servei, 12, false, d);                                   // PTR
        d = new List<byte>(); int p = CasaServidor.PortHttp;
        d.AddRange(new byte[] { 0, 0, 0, 0, (byte)(p >> 8), (byte)p }); PosaNom(d, Amfitrio); Registre(r, Instancia, 33, true, d);   // SRV
        d = new List<byte>(); PosaText(d, "id=" + Aparells.Id); PosaText(d, "nom=" + Aparells.Nom); PosaText(d, "v=1"); Registre(r, Instancia, 16, true, d);   // TXT
        d = new List<byte>(ip.GetAddressBytes()); Registre(r, Amfitrio, 1, true, d);                // A
        return r.ToArray();
    }

    public static string IpPrincipal(IPAddress qui) { IPAddress a = Tria(qui); return a == null ? null : a.ToString(); }
    public static void Reanuncia() { if (udp != null) ThreadPool.QueueUserWorkItem(delegate { try { Anuncia(); } catch { } }); }

    // S'anuncia a cada xarxa del PC amb la IP que hi te
    static void Anuncia()
    {
        anunciades = Empremta();
        for (int i = 0; i < 2; i++)
        {
            foreach (IPAddress a in Adreces(true)) { try { EnviaGrup(Paquet(a), a); EnviaGrup(PaquetServei(a), a); } catch { } }
            Thread.Sleep(1000);
        }
    }
}
