// Fitxers de llibres sense cap programa a part: ZIP (EPUB i CBZ), metadades de l'EPUB, capitols nets per al lector
// d'Hearth, conversio EPUB -> KEPUB per als Kobo i dades basiques dels MOBI/AZW3. C# 5.
// No fa servir System.IO.Compression.dll (ZipArchive) expressament: l'actualitzador de les versions anteriors compila
// la nova sense aquesta referencia. DeflateStream si que hi es (System.dll).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

public class ZipEntrada
{
    public string Nom; public byte[] NomBytes; public int Metode, Flags; public uint Crc, Data; public long Comp, Mida, Pos;
}

public class ZipLlegeix : IDisposable
{
    const int MaxEntrada = 200 * 1024 * 1024;      // un fitxer trampos no pot omplir la memoria
    FileStream fs;
    public List<ZipEntrada> Entrades = new List<ZipEntrada>();
    Dictionary<string, ZipEntrada> per = new Dictionary<string, ZipEntrada>(StringComparer.OrdinalIgnoreCase);

    public ZipLlegeix(string f)
    {
        fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        try { Index(); } catch { fs.Dispose(); throw; }
    }
    public void Dispose() { fs.Dispose(); }

    static uint U4(byte[] b, int i) { return (uint)(b[i] | b[i + 1] << 8 | b[i + 2] << 16 | b[i + 3] << 24); }
    static int U2(byte[] b, int i) { return b[i] | b[i + 1] << 8; }
    byte[] Tros(long pos, int n)
    {
        byte[] b = new byte[n]; int fet = 0;
        fs.Seek(pos, SeekOrigin.Begin);
        while (fet < n) { int r = fs.Read(b, fet, n - fet); if (r <= 0) throw new InvalidDataException("ZIP tallat"); fet += r; }
        return b;
    }

    void Index()
    {
        int cua = (int)Math.Min(fs.Length, 65557);
        if (cua < 22) throw new InvalidDataException("No es un ZIP");
        byte[] b = Tros(fs.Length - cua, cua);
        int e = -1;
        for (int i = cua - 22; i >= 0; i--) if (U4(b, i) == 0x06054b50) { e = i; break; }
        if (e < 0) throw new InvalidDataException("No es un ZIP");
        long mida = U4(b, e + 12), pos = U4(b, e + 16);
        if (pos + mida > fs.Length || mida > 100000000) throw new InvalidDataException("Index del ZIP incorrecte");
        byte[] d = Tros(pos, (int)mida);
        for (int i = 0; i + 46 <= d.Length && U4(d, i) == 0x02014b50; )
        {
            ZipEntrada x = new ZipEntrada();
            x.Flags = U2(d, i + 8); x.Metode = U2(d, i + 10); x.Data = U4(d, i + 12); x.Crc = U4(d, i + 16);
            x.Comp = U4(d, i + 20); x.Mida = U4(d, i + 24); x.Pos = U4(d, i + 42);
            int n = U2(d, i + 28), m = U2(d, i + 30), c = U2(d, i + 32);
            if (i + 46 + n > d.Length) break;
            x.NomBytes = new byte[n]; Array.Copy(d, i + 46, x.NomBytes, 0, n);
            try { x.Nom = new UTF8Encoding(false, true).GetString(x.NomBytes); } catch { x.Nom = Encoding.GetEncoding(1252).GetString(x.NomBytes); }
            x.Nom = x.Nom.Replace('\\', '/');
            i += 46 + n + m + c;
            if (x.Nom.EndsWith("/")) continue;
            Entrades.Add(x);
            if (!per.ContainsKey(x.Nom)) per[x.Nom] = x;
        }
    }

    public ZipEntrada Busca(string nom) { ZipEntrada e; return nom != null && per.TryGetValue(nom, out e) ? e : null; }

    long IniciDades(ZipEntrada e)
    {
        byte[] h = Tros(e.Pos, 30);
        if (U4(h, 0) != 0x04034b50) throw new InvalidDataException("ZIP malmes");
        return e.Pos + 30 + U2(h, 26) + U2(h, 28);
    }
    public byte[] Cru(ZipEntrada e)
    {
        if (e.Comp > MaxEntrada) throw new InvalidDataException("Massa gran");
        return Tros(IniciDades(e), (int)e.Comp);
    }
    public byte[] Bytes(ZipEntrada e)
    {
        if ((e.Flags & 1) != 0) throw new InvalidDataException("ZIP xifrat");
        if (e.Mida > MaxEntrada) throw new InvalidDataException("Massa gran");
        byte[] c = Cru(e);
        if (e.Metode == 0) return c;
        if (e.Metode != 8) throw new InvalidDataException("Compressio desconeguda");
        using (DeflateStream ds = new DeflateStream(new MemoryStream(c), CompressionMode.Decompress))
        using (MemoryStream r = new MemoryStream())
        {
            byte[] t = new byte[65536]; int n;
            while ((n = ds.Read(t, 0, t.Length)) > 0) { r.Write(t, 0, n); if (r.Length > MaxEntrada) throw new InvalidDataException("Massa gran"); }
            return r.ToArray();
        }
    }
    public string Text(string nom) { ZipEntrada e = Busca(nom); return e == null ? null : Epub.Decodifica(Bytes(e)); }
}

public class ZipEscriu : IDisposable
{
    FileStream fs; List<ZipEntrada> fets = new List<ZipEntrada>();
    static uint[] taula;
    public ZipEscriu(string f) { fs = new FileStream(f, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536); }
    static uint Crc(byte[] b)
    {
        if (taula == null)
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[i] = c; }
            taula = t;
        }
        uint r = 0xFFFFFFFF;
        foreach (byte x in b) r = taula[(r ^ x) & 0xFF] ^ (r >> 8);
        return r ^ 0xFFFFFFFF;
    }
    void P2(int v) { fs.WriteByte((byte)v); fs.WriteByte((byte)(v >> 8)); }
    void P4(uint v) { P2((int)(v & 0xFFFF)); P2((int)(v >> 16)); }
    void Escriu(ZipEntrada e, byte[] dades)
    {
        e.Pos = fs.Position; e.Comp = dades.Length;
        P4(0x04034b50); P2(20); P2(e.Flags); P2(e.Metode); P4(e.Data); P4(e.Crc); P4((uint)e.Comp); P4((uint)e.Mida); P2(e.NomBytes.Length); P2(0);
        fs.Write(e.NomBytes, 0, e.NomBytes.Length); fs.Write(dades, 0, dades.Length);
        fets.Add(e);
    }
    public void Afegeix(string nom, byte[] b, bool comprimeix)
    {
        ZipEntrada e = new ZipEntrada();
        e.NomBytes = Encoding.UTF8.GetBytes(nom); e.Flags = e.NomBytes.Length == nom.Length ? 0 : 0x800; e.Data = 0x5A210000; e.Crc = Crc(b); e.Mida = b.Length;
        if (comprimeix)
        {
            using (MemoryStream m = new MemoryStream()) { using (DeflateStream d = new DeflateStream(m, CompressionMode.Compress, true)) d.Write(b, 0, b.Length); b = m.ToArray(); }
            e.Metode = 8;
        }
        Escriu(e, b);
    }
    // Sense descomprimir: les imatges i les fonts passen tal com son
    public void Copia(ZipLlegeix z, ZipEntrada o)
    {
        ZipEntrada e = new ZipEntrada();
        e.NomBytes = o.NomBytes; e.Flags = o.Flags & ~8; e.Metode = o.Metode; e.Data = o.Data; e.Crc = o.Crc; e.Mida = o.Mida;
        Escriu(e, z.Cru(o));
    }
    public void Tanca()
    {
        long ini = fs.Position;
        foreach (ZipEntrada e in fets)
        {
            P4(0x02014b50); P2(20); P2(20); P2(e.Flags); P2(e.Metode); P4(e.Data); P4(e.Crc); P4((uint)e.Comp); P4((uint)e.Mida); P2(e.NomBytes.Length);
            P2(0); P2(0); P2(0); P2(0); P4(0); P4((uint)e.Pos);
            fs.Write(e.NomBytes, 0, e.NomBytes.Length);
        }
        long fi = fs.Position;
        P4(0x06054b50); P2(0); P2(0); P2(fets.Count); P2(fets.Count); P4((uint)(fi - ini)); P4((uint)ini); P2(0);
        fs.Flush();
    }
    public void Dispose() { fs.Dispose(); }
}

public class MetaLlibre
{
    public string Titol = "", Serie = "", Idioma = "", Any = "", Resum = "", Isbn = "", Editorial = "", Uuid = "", Afegit = "", Portada = "";
    public double Num, Nota;
    public List<string> Autors = new List<string>(), Temes = new List<string>();
}

public class Tros { public char T; public string S, N; }      // T: t text, o obre, c tanca, s sola (<br/>), x altres

public class Epub : IDisposable
{
    public class Item { public string Id, Cami, Tipus, Props; }
    public ZipLlegeix Z;
    public string CamiOpf, Opf, Base;
    public List<Item> Manifest = new List<Item>(), Llom = new List<Item>();
    Dictionary<string, Item> perId = new Dictionary<string, Item>(), perCami = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

    public Epub(string f) { Z = new ZipLlegeix(f); try { Carrega(); } catch { Z.Dispose(); throw; } }
    public void Dispose() { Z.Dispose(); }

    // ---------- Text ----------
    public static string Decodifica(byte[] b)
    {
        if (b.Length > 1 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length > 1 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(b).TrimStart('\uFEFF'); } catch { }
        Match m = Regex.Match(Encoding.ASCII.GetString(b, 0, Math.Min(b.Length, 200)), "encoding\\s*=\\s*[\"']([\\w-]+)");
        if (m.Success && !m.Groups[1].Value.StartsWith("utf", StringComparison.OrdinalIgnoreCase)) try { return Encoding.GetEncoding(m.Groups[1].Value).GetString(b); } catch { }
        return Encoding.GetEncoding(1252).GetString(b);
    }
    public static string At(string tag, string nom)
    {
        Match m = Regex.Match(tag, "\\s" + nom + "\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : "";
    }
    public static string Pla(string h)
    {
        h = Regex.Replace(h ?? "", "<!\\[CDATA\\[(.*?)\\]\\]>", "$1", RegexOptions.Singleline);
        return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(h, "<[^>]+>", "")), "\\s+", " ").Trim();
    }
    // Un resum amb HTML (escapat o no) passa a text net amb paragrafs
    public static string TextResum(string h)
    {
        h = Regex.Replace(h ?? "", "<!\\[CDATA\\[(.*?)\\]\\]>", "$1", RegexOptions.Singleline);
        for (int i = 0; i < 2 && h.Contains("&lt;"); i++) h = WebUtility.HtmlDecode(h);
        h = Regex.Replace(h, "<(style|script)\\b.*?</\\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        h = Regex.Replace(h, "</(p|div|li|h\\d)>|<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        h = WebUtility.HtmlDecode(Regex.Replace(h, "<[^>]+>", ""));
        h = Regex.Replace(h.Replace("\r", "").Replace('\u00a0', ' '), "[ \\t]+", " ");
        h = Regex.Replace(h, " *\\n[ \\n]*", "\n").Trim();
        return h.Length > 6000 ? h.Substring(0, 6000) + "\u2026" : h;
    }
    public static string Uneix(string dir, string href)
    {
        int i = href.IndexOf('#'); if (i >= 0) href = href.Substring(0, i);
        try { href = Uri.UnescapeDataString(href); } catch { }
        if (href == "") return "";
        List<string> r = new List<string>();
        foreach (string p in ((href.StartsWith("/") ? "" : dir) + href).Replace('\\', '/').Split('/'))
        {
            if (p == "" || p == ".") continue;
            if (p == "..") { if (r.Count > 0) r.RemoveAt(r.Count - 1); } else r.Add(p);
        }
        return string.Join("/", r.ToArray());
    }
    static string DirDe(string c) { int i = c.LastIndexOf('/'); return i < 0 ? "" : c.Substring(0, i + 1); }

    // Talla un document en etiquetes i text (sense analitzador XML: hi ha molts EPUB que no son XML correcte)
    public static IEnumerable<Tros> Trossos(string s)
    {
        int i = 0, n = s.Length, t0 = 0;
        while (i < n)
        {
            if (s[i] != '<') { i++; continue; }
            int fi = -1; char tipus = 'x'; string nom = "";
            if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0) { fi = s.IndexOf("-->", i + 4, StringComparison.Ordinal); if (fi >= 0) fi += 3; }
            else if (string.CompareOrdinal(s, i, "<![CDATA[", 0, 9) == 0) { fi = s.IndexOf("]]>", i + 9, StringComparison.Ordinal); if (fi >= 0) fi += 3; }
            else if (i + 1 < n && s[i + 1] == '?') { fi = s.IndexOf('>', i); if (fi >= 0) fi++; }
            else if (i + 1 < n && s[i + 1] == '!')
            {
                int c = s.IndexOf('>', i), q = s.IndexOf('[', i);
                if (q >= 0 && q < c) c = s.IndexOf("]>", q, StringComparison.Ordinal) + 1;
                fi = c > 0 ? c + 1 : -1;
            }
            else if (i + 1 < n && (char.IsLetter(s[i + 1]) || s[i + 1] == '/' && i + 2 < n && char.IsLetter(s[i + 2])))
            {
                char com = '\0'; int j = i + 1;
                for (; j < n; j++) { char ch = s[j]; if (com != '\0') { if (ch == com) com = '\0'; } else if (ch == '"' || ch == '\'') com = ch; else if (ch == '>') break; }
                if (j < n)
                {
                    fi = j + 1;
                    int a = s[i + 1] == '/' ? i + 2 : i + 1, b = a;
                    while (b < n && (char.IsLetterOrDigit(s[b]) || s[b] == ':' || s[b] == '-' || s[b] == '_')) b++;
                    nom = s.Substring(a, b - a).ToLowerInvariant();
                    tipus = s[i + 1] == '/' ? 'c' : s[j - 1] == '/' ? 's' : 'o';
                }
            }
            if (fi < 0) { i++; continue; }
            if (i > t0) yield return new Tros { T = 't', S = s.Substring(t0, i - t0), N = "" };
            yield return new Tros { T = tipus, S = s.Substring(i, fi - i), N = nom };
            i = t0 = fi;
        }
        if (n > t0) yield return new Tros { T = 't', S = s.Substring(t0), N = "" };
    }

    // ---------- Estructura ----------
    void Carrega()
    {
        string c = Z.Text("META-INF/container.xml");
        if (c != null) { Match m = Regex.Match(c, "<(?:\\w+:)?rootfile\\s[^>]*>"); if (m.Success) CamiOpf = Uneix("", At(m.Value, "full-path")); }
        if (CamiOpf == null || Z.Busca(CamiOpf) == null)
            foreach (ZipEntrada e in Z.Entrades) if (e.Nom.EndsWith(".opf", StringComparison.OrdinalIgnoreCase)) { CamiOpf = e.Nom; break; }
        if (string.IsNullOrEmpty(CamiOpf) || Z.Busca(CamiOpf) == null) throw new InvalidDataException("EPUB sense OPF");
        Opf = Z.Text(CamiOpf); Base = DirDe(CamiOpf);
        foreach (Match m in Regex.Matches(Opf, "<(?:\\w+:)?item\\s[^>]*>"))
        {
            Item x = new Item { Id = At(m.Value, "id"), Cami = Uneix(Base, At(m.Value, "href")), Tipus = At(m.Value, "media-type").ToLowerInvariant(), Props = " " + At(m.Value, "properties") + " " };
            Manifest.Add(x); perId[x.Id] = x; perCami[x.Cami] = x;
        }
        foreach (Match m in Regex.Matches(Opf, "<(?:\\w+:)?itemref\\s[^>]*>"))
        {
            Item x;
            if (perId.TryGetValue(At(m.Value, "idref"), out x) && Z.Busca(x.Cami) != null && EsHtml(x)) Llom.Add(x);
        }
    }
    static bool EsHtml(Item x) { return x.Tipus.Contains("html") || Regex.IsMatch(x.Cami, "\\.x?html?$", RegexOptions.IgnoreCase); }

    // DRM: contingut xifrat que no siguin nomes les fonts ofuscades (aixo es normal en EPUB lliures)
    public bool TeDrm()
    {
        if (Z.Busca("META-INF/rights.xml") != null || Z.Busca("META-INF/license.lcpl") != null || Z.Busca("META-INF/sinf.xml") != null) return true;
        string x = Z.Text("META-INF/encryption.xml");
        if (x == null) return false;
        foreach (Match m in Regex.Matches(x, "<(?:\\w+:)?EncryptedData\\b.*?</(?:\\w+:)?EncryptedData>", RegexOptions.Singleline))
        {
            string alg = At(Regex.Match(m.Value, "<(?:\\w+:)?EncryptionMethod\\s[^>]*>").Value, "Algorithm");
            if (!alg.Contains("idpf.org/2008/embedding") && !alg.Contains("ns.adobe.com/pdf/enc")) return true;
        }
        return false;
    }

    // Serveix per a l'OPF de dins de l'EPUB i per al metadata.opf que el Calibre deixa a cada carpeta
    public static MetaLlibre Meta(string opf)
    {
        MetaLlibre r = new MetaLlibre();
        List<string> altres = new List<string>();
        foreach (Match m in Regex.Matches(opf, "<dc:(\\w+)(\\s[^>]*)?>(.*?)</dc:\\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            string k = m.Groups[1].Value.ToLowerInvariant(), at = m.Groups[2].Value, v = Pla(m.Groups[3].Value);
            if (v == "") continue;
            if (k == "title") { if (r.Titol == "") r.Titol = v; }
            else if (k == "creator")
            {
                string rol = At(at, "(?:\\w+:)?role");
                if (rol != "" && rol != "aut") altres.Add(v);
                else foreach (string a in v.Split(new string[] { " & ", ";" }, StringSplitOptions.RemoveEmptyEntries)) { string n = NomAutor(a); if (n != "" && !r.Autors.Contains(n)) r.Autors.Add(n); }
            }
            else if (k == "language") { if (r.Idioma == "") r.Idioma = CodiIdioma(v); }
            else if (k == "description") { if (r.Resum == "") r.Resum = TextResum(m.Groups[3].Value); }
            else if (k == "publisher") { if (r.Editorial == "") r.Editorial = v; }
            else if (k == "subject") { if (!r.Temes.Contains(v)) r.Temes.Add(v); }
            else if (k == "date")
            {
                Match a = Regex.Match(v, "\\b(1[4-9]\\d\\d|20\\d\\d)\\b");
                if (a.Success && r.Any == "" && !at.Contains("modification")) r.Any = a.Value;
            }
            else if (k == "identifier")
            {
                string esq = At(at, "(?:\\w+:)?scheme").ToLowerInvariant(), net = Regex.Replace(v, "[^0-9Xx]", "");
                if (esq == "uuid" && r.Uuid == "") r.Uuid = v;
                if ((esq == "isbn" || v.ToLowerInvariant().Contains("isbn") || Regex.IsMatch(v, "^97[89][\\d-]{10,14}$")) && (net.Length == 13 || net.Length == 10)) r.Isbn = net.ToUpperInvariant();
            }
        }
        if (r.Autors.Count == 0) r.Autors.AddRange(altres);
        foreach (Match m in Regex.Matches(opf, "<(?:\\w+:)?meta\\s[^>]*>"))
        {
            string n = At(m.Value, "name"), v = At(m.Value, "content").Trim();
            if (n == "" || v == "") continue;
            double d;
            if (n == "calibre:series") r.Serie = v;
            else if (n == "calibre:series_index") { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) r.Num = d; }
            else if (n == "calibre:rating") { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d > 0 && d <= 10) r.Nota = d / 2; }
            else if (n == "calibre:timestamp") r.Afegit = v;
            else if (n == "cover") r.Portada = v;
        }
        if (r.Serie == "")
        {
            Match s = Regex.Match(opf, "<(?:\\w+:)?meta\\s[^>]*property=[\"']belongs-to-collection[\"'][^>]*>([^<]+)<");
            if (s.Success)
            {
                r.Serie = Pla(s.Groups[1].Value);
                Match p = Regex.Match(opf, "property=[\"']group-position[\"'][^>]*>\\s*([\\d.]+)"); double d;
                if (p.Success && double.TryParse(p.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) r.Num = d;
            }
        }
        return r;
    }
    // "Austen, Jane" -> "Jane Austen"
    public static string NomAutor(string a)
    {
        a = Regex.Replace(a, "\\s+", " ").Trim();
        string[] p = a.Split(',');
        if (p.Length == 2 && p[0].Trim() != "" && p[1].Trim() != "" && !Regex.IsMatch(p[1].Trim(), "^(jr|sr|ii|iii|phd|md)\\.?$", RegexOptions.IgnoreCase)) a = p[1].Trim() + " " + p[0].Trim();
        return a;
    }
    public static string CodiIdioma(string v)
    {
        v = (v ?? "").Trim().ToLowerInvariant().Replace('_', '-').Split('-')[0];
        switch (v)
        {
            case "cat": return "ca"; case "eng": return "en"; case "spa": return "es"; case "por": return "pt"; case "fra": case "fre": return "fr";
            case "deu": case "ger": return "de"; case "ita": return "it"; case "glg": return "gl"; case "eus": case "baq": return "eu"; case "oci": return "oc";
            case "nld": case "dut": return "nl"; case "lat": return "la"; case "rus": return "ru"; case "jpn": return "ja"; case "zho": case "chi": return "zh";
            case "und": case "mul": case "zxx": case "un": return "";
        }
        return Regex.IsMatch(v, "^[a-z]{2,3}$") ? v : "";
    }

    public string CamiPortada(MetaLlibre m)
    {
        foreach (Item x in Manifest) if (x.Props.Contains(" cover-image ")) return x.Cami;
        Item c;
        if (m.Portada != "" && perId.TryGetValue(m.Portada, out c) && c.Tipus.StartsWith("image/")) return c.Cami;
        // la guia de l'EPUB 2 o el primer capitol, si nomes porten una imatge
        Match g = Regex.Match(Opf, "<(?:\\w+:)?reference\\s[^>]*type=[\"']cover[\"'][^>]*>");
        List<string> prova = new List<string>();
        if (g.Success) prova.Add(Uneix(Base, At(g.Value, "href")));
        if (Llom.Count > 0) prova.Add(Llom[0].Cami);
        foreach (string p in prova)
        {
            string h = Z.Text(p);
            if (h == null || h.Length > 20000) continue;
            Match i = Regex.Match(h, "<(?:\\w+:)?(img|image)\\s[^>]*>", RegexOptions.IgnoreCase);
            if (!i.Success) continue;
            string s = At(i.Value, "src"); if (s == "") s = At(i.Value, "(?:xlink:)?href");
            s = Uneix(DirDe(p), s);
            if (Z.Busca(s) != null) return s;
        }
        foreach (Item x in Manifest) if (x.Tipus.StartsWith("image/") && Regex.IsMatch(x.Cami + " " + x.Id, "cover|portada|cubierta|capa", RegexOptions.IgnoreCase)) return x.Cami;
        return null;
    }

    // ---------- Index de capitols ----------
    int NumCapitol(string cami) { for (int i = 0; i < Llom.Count; i++) if (string.Equals(Llom[i].Cami, cami, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
    void PosaToc(List<object> l, string titol, string dir, string href, int nivell)
    {
        titol = Pla(titol);
        int n = NumCapitol(Uneix(dir, href)), h = href.IndexOf('#');
        if (n >= 0 && titol != "") l.Add(new object[] { titol, n, h >= 0 ? href.Substring(h + 1) : "", Math.Max(0, Math.Min(3, nivell)) });
    }
    public List<object> Toc()
    {
        List<object> l = new List<object>();
        foreach (Item x in Manifest)
        {
            if (!x.Props.Contains(" nav ")) continue;
            string h = Z.Text(x.Cami); if (h == null) continue;
            Match nav = Regex.Match(h, "<nav\\b[^>]*type=[\"']toc[\"'][^>]*>.*?</nav>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            int niv = -1;
            foreach (Match m in Regex.Matches(nav.Value, "<(/?)ol\\b[^>]*>|<a(\\s[^>]*)>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                if (m.Groups[2].Success) PosaToc(l, m.Groups[3].Value, DirDe(x.Cami), At(m.Groups[2].Value, "href"), niv);
                else niv += m.Groups[1].Value == "/" ? -1 : 1;
            }
            if (l.Count > 0) return l;
        }
        foreach (Item x in Manifest)
        {
            if (!x.Tipus.Contains("dtbncx") && !x.Cami.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase)) continue;
            string h = Z.Text(x.Cami); if (h == null) continue;
            int niv = -1; string t = "";
            foreach (Match m in Regex.Matches(h, "<(?:\\w+:)?navPoint\\b|</(?:\\w+:)?navPoint>|<(?:\\w+:)?text>(.*?)</(?:\\w+:)?text>|<(?:\\w+:)?content\\s[^>]*>", RegexOptions.Singleline))
            {
                if (m.Groups[1].Success) t = m.Groups[1].Value;
                else if (m.Value.StartsWith("</")) niv--;
                else if (m.Value.EndsWith("navPoint")) niv++;
                else if (niv >= 0) PosaToc(l, t, DirDe(x.Cami), At(m.Value, "src"), niv);
            }
            if (l.Count > 0) return l;
        }
        return l;
    }

    // ---------- Capitol net per al lector: nomes etiquetes de text, sense scripts ni estils del llibre ----------
    static readonly HashSet<string> Bones = new HashSet<string>(("p div span h1 h2 h3 h4 h5 h6 em i b strong u s small sub sup br hr blockquote ul ol li dl dt dd table thead tbody tfoot tr td th caption pre code " +
        "figure figcaption section article aside cite q abbr ruby rt rp header footer a center").Split(' '));
    static readonly HashSet<string> SenseContingut = new HashSet<string>(new string[] { "script", "style", "head", "title", "iframe", "object", "audio", "video", "math", "form", "noscript", "template" });
    static readonly HashSet<string> Buides = new HashSet<string>(new string[] { "br", "hr", "img", "col", "wbr" });

    // De tot el CSS del llibre nomes en queda el que dona sentit al text (cursives, negretes, centrats, sagnats)
    static string EstilNet(string css)
    {
        StringBuilder r = new StringBuilder();
        foreach (string d in (css ?? "").Split(';'))
        {
            int i = d.IndexOf(':'); if (i < 0) continue;
            string k = d.Substring(0, i).Trim().ToLowerInvariant(), v = d.Substring(i + 1).Replace("!important", "").Trim().ToLowerInvariant();
            bool ok = k == "font-style" && (v == "italic" || v == "oblique" || v == "normal") || k == "font-weight" && Regex.IsMatch(v, "^(bold|bolder|normal|[1-9]00)$") ||
                k == "text-align" && (v == "center" || v == "right") || k == "font-variant" && v == "small-caps" || k == "display" && v == "none" ||
                (k == "text-indent" || k == "margin-left") && Regex.IsMatch(v, "^-?[0-4]?(\\.\\d+)?em$|^0$") || k == "font-size" && Regex.IsMatch(v, "^(0?\\.[6-9]\\d*|1(\\.\\d+)?|2)em$|^([6-9]\\d|1\\d\\d)%$");
            if (ok) r.Append(k).Append(':').Append(v).Append(';');
        }
        return r.ToString();
    }
    static void LlegeixCss(string css, Dictionary<string, string> r)
    {
        css = Regex.Replace(css ?? "", "/\\*.*?\\*/", "", RegexOptions.Singleline);
        foreach (Match m in Regex.Matches(css, "([^{}]+)\\{([^{}]*)\\}"))
        {
            string e = null;
            foreach (string s in m.Groups[1].Value.Split(','))
            {
                string k = s.Trim();
                if (!Regex.IsMatch(k, "^\\w*\\.[\\w-]+$")) continue;
                if (e == null) e = EstilNet(m.Groups[2].Value);
                if (e == "") break;
                string vell; r.TryGetValue(k, out vell); r[k] = vell + e;
            }
        }
    }

    public string Capitol(int n, string urlRecurs)
    {
        string cami = Llom[n].Cami, dir = DirDe(cami), h = Z.Text(cami);
        Dictionary<string, string> css = new Dictionary<string, string>();
        foreach (Match m in Regex.Matches(h, "<link\\s[^>]*>", RegexOptions.IgnoreCase))
            if (At(m.Value, "href").IndexOf(".css", StringComparison.OrdinalIgnoreCase) >= 0) try { LlegeixCss(Z.Text(Uneix(dir, At(m.Value, "href"))), css); } catch { }
        foreach (Match m in Regex.Matches(h, "<style\\b[^>]*>(.*?)</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase)) LlegeixCss(m.Groups[1].Value, css);
        StringBuilder r = new StringBuilder();
        string salta = null; int fons = 0;
        bool body = !Regex.IsMatch(h, "<body\\b", RegexOptions.IgnoreCase);
        foreach (Tros t in Trossos(h))
        {
            if (salta != null) { if (t.N == salta) { if (t.T == 'o') fons++; else if (t.T == 'c' && --fons == 0) salta = null; } continue; }
            if (t.N == "body") { body = t.T == 'o'; continue; }
            if (!body) continue;
            if (t.T == 't') { r.Append(t.S.Replace("<", "&lt;")); continue; }
            if (t.T == 'x') { if (t.S.StartsWith("<![CDATA[")) r.Append(WebUtility.HtmlEncode(t.S.Substring(9, t.S.Length - 12))); continue; }
            string nom = t.N.Contains(":") ? t.N.Substring(t.N.IndexOf(':') + 1) : t.N;
            if (SenseContingut.Contains(nom)) { if (t.T == 'o') { salta = t.N; fons = 1; } continue; }
            if (nom == "img" || nom == "image")
            {
                if (t.T == 'c') continue;
                string s = At(t.S, "src"); if (s == "") s = At(t.S, "(?:xlink:)?href");
                s = Uneix(dir, s);
                if (Z.Busca(s) != null && TipusImatge(s) != null) r.Append("<img alt=\"").Append(WebUtility.HtmlEncode(At(t.S, "alt"))).Append("\" src=\"").Append(WebUtility.HtmlEncode(urlRecurs + Uri.EscapeDataString(s))).Append("\">");
                continue;
            }
            if (!Bones.Contains(nom)) continue;
            if (t.T == 'c') { if (!Buides.Contains(nom)) r.Append("</").Append(nom).Append('>'); continue; }
            r.Append('<').Append(nom);
            string id = At(t.S, "id"); if (id == "" && nom == "a") id = At(t.S, "name");
            if (id != "") r.Append(" id=\"l-").Append(WebUtility.HtmlEncode(id)).Append('"');
            string est = "";
            foreach (string cl in At(t.S, "class").Split(' ')) { string v; if (cl == "") continue; if (css.TryGetValue("." + cl, out v)) est += v; if (css.TryGetValue(nom + "." + cl, out v)) est += v; }
            est += EstilNet(At(t.S, "style"));
            if (est != "") r.Append(" style=\"").Append(est).Append('"');
            if (nom == "td" || nom == "th") foreach (string k in new string[] { "colspan", "rowspan" }) { string v = At(t.S, k); if (Regex.IsMatch(v, "^\\d{1,3}$")) r.Append(' ').Append(k).Append("=\"").Append(v).Append('"'); }
            if (nom == "a")
            {
                string hr = At(t.S, "href");
                if (hr != "" && !Regex.IsMatch(hr, "^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase))
                {
                    int k = hr.IndexOf('#'), c = k == 0 ? n : NumCapitol(Uneix(dir, hr));
                    if (c >= 0) r.Append(" data-c=\"").Append(c).Append("\" data-a=\"").Append(WebUtility.HtmlEncode(k >= 0 ? hr.Substring(k + 1) : "")).Append('"');
                }
            }
            r.Append('>');
            if (t.T == 's' && !Buides.Contains(nom)) r.Append("</").Append(nom).Append('>');
        }
        return r.ToString();
    }
    // Sense SVG: podria portar scripts
    public static string TipusImatge(string nom)
    {
        switch (Path.GetExtension(nom).ToLowerInvariant()) { case ".jpg": case ".jpeg": return "image/jpeg"; case ".png": return "image/png"; case ".gif": return "image/gif"; case ".webp": return "image/webp"; case ".bmp": return "image/bmp"; }
        return null;
    }

    // ---------- EPUB -> KEPUB (el format propi del Kobo: passa pagina mes rapid i dona estadistiques) ----------
    static readonly HashSet<string> NouParagraf = new HashSet<string>(new string[] { "p", "ol", "ul", "table", "h1", "h2", "h3", "h4", "h5", "h6" });
    static readonly HashSet<string> SenseSpans = new HashSet<string>(new string[] { "script", "style", "pre", "audio", "video", "svg", "math" });
    static readonly Regex Frase = new Regex("[^.!?]*(?:[.!?](?!['\"\u201d\u2019\u201c\u2026\u00bb]?\\s)[^.!?]*)*[.!?]['\"\u201d\u2019\u201c\u2026\u00bb]?\\s+", RegexOptions.Compiled);

    public static string Kepub(string h)
    {
        if (h.Contains("koboSpan")) return h;
        StringBuilder r = new StringBuilder(h.Length * 2);
        bool body = false, nou = true; int par = 0, seg = 0; string salta = null; int fons = 0;
        foreach (Tros t in Trossos(h))
        {
            if (salta != null) { r.Append(t.S); if (t.N == salta) { if (t.T == 'o') fons++; else if (t.T == 'c' && --fons == 0) salta = null; } continue; }
            if (t.N == "head" && t.T == 'c') { r.Append("<style type=\"text/css\" class=\"kobostylehacks\">div#book-inner { margin-top: 0; margin-bottom: 0; }</style>").Append(t.S); continue; }
            if (t.N == "body" && t.T == 'o') { body = true; r.Append(t.S).Append("<div id=\"book-columns\"><div id=\"book-inner\">"); continue; }
            if (t.N == "body" && t.T == 'c' && body) { body = false; r.Append("</div></div>").Append(t.S); continue; }
            if (!body || t.T == 'x' || t.T == 'c') { r.Append(t.S); continue; }
            if (t.T == 't')
            {
                if (t.S.Trim() == "") { r.Append(t.S); continue; }
                int i = 0;
                while (i < t.S.Length)
                {
                    Match m = Frase.Match(t.S, i);
                    string f = m.Success && m.Index == i ? m.Value : t.S.Substring(i);
                    i += f.Length;
                    if (f.Trim() == "") { r.Append(f); continue; }
                    if (nou || par == 0) { par++; seg = 0; nou = false; }
                    seg++;
                    r.Append("<span class=\"koboSpan\" id=\"kobo.").Append(par).Append('.').Append(seg).Append("\">").Append(f).Append("</span>");
                }
                continue;
            }
            if (t.N == "img")
            {
                par++; seg = 1; nou = true;
                r.Append("<span class=\"koboSpan\" id=\"kobo.").Append(par).Append(".1\">").Append(t.S);
                if (t.T == 'o') r.Remove(r.Length - 1, 1).Append("/>");
                r.Append("</span>");
                continue;
            }
            if (SenseSpans.Contains(t.N) && t.T == 'o') { salta = t.N; fons = 1; }
            if (NouParagraf.Contains(t.N)) nou = true;
            r.Append(t.S);
        }
        return r.ToString();
    }

    public static void FesKepub(string de, string a)
    {
        string tmp = a + ".tmp";
        try
        {
            using (Epub e = new Epub(de))
            using (ZipEscriu w = new ZipEscriu(tmp))
            {
                w.Afegeix("mimetype", Encoding.ASCII.GetBytes("application/epub+zip"), false);
                foreach (ZipEntrada x in e.Z.Entrades)
                {
                    if (x.Nom == "mimetype") continue;
                    Item it; e.perCami.TryGetValue(x.Nom, out it);
                    if (x.Nom == e.CamiOpf) w.Afegeix(x.Nom, Encoding.UTF8.GetBytes(Utf8(e.OpfKobo())), true);
                    else if (it != null && EsHtml(it) && !it.Props.Contains(" nav ")) w.Afegeix(x.Nom, Encoding.UTF8.GetBytes(Utf8(Kepub(Decodifica(e.Z.Bytes(x))))), true);
                    else w.Copia(e.Z, x);
                }
                w.Tanca();
            }
            if (File.Exists(a)) File.Delete(a);
            File.Move(tmp, a);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }
    static string Utf8(string s) { return Regex.Replace(s, "^(\\s*<\\?xml[^>]*encoding\\s*=\\s*[\"'])[^\"']+", "$1utf-8"); }
    // El Kobo troba la portada per la propietat cover-image; molts EPUB 2 nomes porten <meta name="cover">
    string OpfKobo()
    {
        MetaLlibre m = Meta(Opf);
        foreach (Item x in Manifest) if (x.Props.Contains(" cover-image ")) return Opf;
        Item c;
        if (m.Portada == "" || !perId.TryGetValue(m.Portada, out c)) return Opf;
        return Regex.Replace(Opf, "<((?:\\w+:)?item)(\\s[^>]*)>", delegate (Match x)
        {
            if (At(x.Value, "id") != c.Id || At(x.Value, "properties") != "") return x.Value;
            return "<" + x.Groups[1].Value + " properties=\"cover-image\"" + x.Groups[2].Value + ">";
        });
    }
}

// MOBI / AZW3: titol, autor, idioma, resum i portada (capcalera EXTH). El text no es llegeix aqui.
public static class Mobi
{
    static long B4(byte[] b, int i) { return i + 4 <= b.Length ? ((long)b[i] << 24 | (long)b[i + 1] << 16 | (long)b[i + 2] << 8 | b[i + 3]) : 0; }
    static int B2(byte[] b, int i) { return i + 2 <= b.Length ? b[i] << 8 | b[i + 1] : 0; }
    static byte[] Registre(FileStream fs, long[] pos, int n)
    {
        long fi = n + 1 < pos.Length ? pos[n + 1] : fs.Length, l = fi - pos[n];
        if (l <= 0 || l > 30000000) return new byte[0];
        byte[] b = new byte[l]; fs.Seek(pos[n], SeekOrigin.Begin); int f = 0, r;
        while (f < b.Length && (r = fs.Read(b, f, b.Length - f)) > 0) f += r;
        return b;
    }
    public static MetaLlibre Meta(string fitxer, out byte[] portada, out bool drm)
    {
        portada = null; drm = false;
        using (FileStream fs = new FileStream(fitxer, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] c = new byte[78];
            if (fs.Read(c, 0, 78) < 78 || Encoding.ASCII.GetString(c, 60, 8) != "BOOKMOBI") return null;
            int nr = B2(c, 76); if (nr < 1) return null;
            byte[] t = new byte[nr * 8]; if (fs.Read(t, 0, t.Length) < t.Length) return null;
            long[] pos = new long[nr];
            for (int i = 0; i < nr; i++) pos[i] = B4(t, i * 8);
            byte[] r = Registre(fs, pos, 0);
            drm = B2(r, 12) != 0;
            Encoding enc = B4(r, 28) == 65001 ? Encoding.UTF8 : Encoding.GetEncoding(1252);
            MetaLlibre m = new MetaLlibre();
            int to = (int)B4(r, 84), tl = (int)B4(r, 88);
            if (to > 0 && tl > 0 && to + tl <= r.Length) m.Titol = Epub.Pla(enc.GetString(r, to, tl));
            long img = B4(r, 108), cob = -1;
            int x = 16 + (int)B4(r, 20);
            if ((B4(r, 128) & 0x40) != 0 && x + 12 <= r.Length && Encoding.ASCII.GetString(r, x, 4) == "EXTH")
            {
                int n = (int)B4(r, x + 8), p = x + 12;
                for (int i = 0; i < n && p + 8 <= r.Length; i++)
                {
                    int k = (int)B4(r, p), l = (int)B4(r, p + 4);
                    if (l < 8 || p + l > r.Length) break;
                    string v = k == 201 ? "" : enc.GetString(r, p + 8, l - 8).Trim('\0', ' ');
                    if (k == 100) m.Autors.Add(Epub.NomAutor(v)); else if (k == 503) m.Titol = Epub.Pla(v); else if (k == 101) m.Editorial = Epub.Pla(v);
                    else if (k == 103) m.Resum = Epub.TextResum(v); else if (k == 104) m.Isbn = Regex.Replace(v, "[^0-9Xx]", ""); else if (k == 105) m.Temes.Add(Epub.Pla(v));
                    else if (k == 106) m.Any = Regex.Match(v, "\\b(1[4-9]\\d\\d|20\\d\\d)\\b").Value; else if (k == 524) m.Idioma = Epub.CodiIdioma(v); else if (k == 201) cob = B4(r, p + 8);
                    p += l;
                }
            }
            if (cob >= 0 && cob < 100000 && img + cob < nr) { byte[] b = Registre(fs, pos, (int)(img + cob)); if (b.Length > 100 && (b[0] == 0xFF && b[1] == 0xD8 || b[0] == 0x89 && b[1] == 0x50 || b[0] == 0x47)) portada = b; }
            return m;
        }
    }
}
