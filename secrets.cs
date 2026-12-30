// Els fitxers amb contrasenyes i sessions (Tuya, EcoFlow, Mi Home, Google Fotos) es desen xifrats amb la proteccio de
// dades de Windows (DPAPI): nomes els pot obrir el mateix usuari de Windows, en aquest PC. Copiats enlloc mes no serveixen.
// Es crida per reflexio perque System.Security no es a les referencies amb que es compila Hearth. C# 5.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

public static class Secrets
{
    const string Marca = "HEARTH-XIFRAT-1:";
    static readonly object lk = new object();
    static readonly byte[] Sal = Encoding.ASCII.GetBytes("Hearth.dades");
    static readonly string[] Fitxers = { "tuya.json", "ecoflow.json", "mi-home.json", "gfotos-galetes.txt" };
    static Timer rellotge;
    static readonly HashSet<string> avisats = new HashSet<string>();

    static byte[] Dpapi(string metode, byte[] b)
    {
        Assembly a = Assembly.Load("System.Security, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
        Type t = a.GetType("System.Security.Cryptography.ProtectedData", true), abast = a.GetType("System.Security.Cryptography.DataProtectionScope", true);
        return (byte[])t.GetMethod(metode, new Type[] { typeof(byte[]), typeof(byte[]), abast }).Invoke(null, new object[] { b, Sal, Enum.ToObject(abast, 0) });   // 0 = l'usuari actual
    }
    static string Xifra(string text)
    {
        string x = Marca + Convert.ToBase64String(Dpapi("Protect", Encoding.UTF8.GetBytes(text)));
        if (Desxifra(x) != text) throw new Exception("la prova de lectura no coincideix");
        return x;
    }
    static string Desxifra(string x) { return Encoding.UTF8.GetString(Dpapi("Unprotect", Convert.FromBase64String(x.Substring(Marca.Length).Trim()))); }

    // El contingut en clar, tant si el fitxer ja esta xifrat com si es d'una versio d'abans. null si no hi es o no es pot obrir
    public static string Llegeix(string f)
    {
        lock (lk)
        {
            if (!File.Exists(f)) return null;
            string t = File.ReadAllText(f, Encoding.UTF8);
            if (!t.StartsWith(Marca, StringComparison.Ordinal)) return t;
            try { return Desxifra(t); }
            catch (Exception e)
            {
                // un altre usuari de Windows, un altre PC...: cal tornar-ho a posar a Configuracio
                if (avisats.Add(f)) Console.WriteLine("  No es pot desxifrar " + Path.GetFileName(f) + ": " + (e.InnerException ?? e).Message);
                return null;
            }
        }
    }
    public static void Escriu(string f, string text)
    {
        lock (lk)
        {
            string x;
            try { x = Xifra(text); }
            catch (Exception e) { x = text; Console.WriteLine("  No es pot xifrar " + Path.GetFileName(f) + ": " + (e.InnerException ?? e).Message); }
            string tmp = f + ".tmp";
            File.WriteAllText(tmp, x, new UTF8Encoding(false));
            File.Copy(tmp, f, true);
            File.Delete(tmp);
        }
    }
    // Xifra els fitxers que venen d'una versio d'abans. S'espera uns minuts: si aquesta versio no arrenques be, l'actualitzador
    // torna a posar l'anterior, i aquella nomes els sap llegir en clar
    public static void Inicia(int segons)
    {
        rellotge = new Timer(delegate
        {
            foreach (string n in Fitxers)
                try
                {
                    string f = Path.Combine(CasaServidor.DirDades, n);
                    lock (lk)
                    {
                        if (!File.Exists(f)) continue;
                        string t = File.ReadAllText(f, Encoding.UTF8);
                        if (t.StartsWith(Marca, StringComparison.Ordinal)) continue;
                        Escriu(f, t);
                        if (File.ReadAllText(f, Encoding.UTF8).StartsWith(Marca, StringComparison.Ordinal)) Console.WriteLine("  Xifrat: " + n);
                    }
                }
                catch (Exception e) { Console.WriteLine("  No es pot xifrar " + n + ": " + e.Message); }
        }, null, segons * 1000, Timeout.Infinite);
    }
}
