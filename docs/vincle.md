# Vincle v1: com l'app del mòbil troba i parla amb Hearth i Àgora

El mateix protocol als dos servidors. **Cap clau ni secret viatja per la xarxa** (tot va per HTTP dins de casa): el secret es llegeix
del QR, la clau se'n deriva als dos costats i cada ordre va signada.

`H(k, a, b, …)` = HMAC-SHA256 amb la clau `k` sobre les parts unides amb `\n` (UTF-8), en hexadecimal minúscula.

| | Hearth | Àgora |
|---|---|---|
| Servei DNS-SD | `_hearth._tcp` | `_agora._tcp` |
| Prefix | `/api/` | `/api/agora/` |
| Lletra al QR | `h` | `a` |

## 1. Trobar-lo
1. L'última `ip:port` que va funcionar en aquella Wi-Fi.
2. El servei DNS-SD. El TXT porta `id`, `nom` i `v=1`. S'ha de fer servir la IP del registre A, mai el nom `.local`.
3. Explorar la xarxa local pel port, demanant `qui`.
4. L'adreça de Tailscale, si n'hi ha.

El TXT i `qui` sense prova **no demostren res**: abans d'enviar cap ordre, cal la prova.

## 2. `GET qui?a=<aparell>&r=<únic>`
Torna `{tipus, v, id, nom, versio, hora}` i, si l'aparell és vinculat, `prova = H(K, "qui", id, a, r)`.
El mòbil la comprova amb la seva clau. `hora` són mil·lisegons UTC i serveix per corregir el rellotge del mòbil.
Els valors únics (`r`, `n`, `X-Unic`) són de 16 a 64 caràcters `A-Z a-z 0-9 _ -`, sempre nous.

## 3. Vincular
El QR diu `HRV1;<h|a>;<ip:port>;<id>;<v>;<secret>`. Val 5 minuts, un sol ús i 5 errors.

`POST vincula` amb `{v, n, nom, m}`, on `m = H(secret, "vincula", v, n, nom)`.
Torna `{tipus, id, nom, aparell, m}`. La clau és `K = H(secret, "clau", id, aparell, n)`: els 32 bytes, no el text.
El mòbil comprova `id` amb el del QR i `m = H(K, "vinculat", id, aparell)`.

## 4. Ordres signades
Capçaleres: `X-Aparell`, `X-Hora` (ms), `X-Unic` i
`X-Signa = H(K, MÈTODE, /ruta?consulta, X-Hora, X-Unic, sha256hex(cos))`.
Marge de 120 s, i cada `X-Unic` només val un cop. Una signatura dolenta sempre dona 401.

`GET aparell` comprova el vincle; `DELETE aparell` el desfà des del mòbil.
