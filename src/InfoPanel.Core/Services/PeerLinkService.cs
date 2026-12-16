using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace InfoPanel.Services;

public record PeerHelloDto(string Id, string Name, string Host, int Port, int HttpsPort, string? Ca, bool Paired);
public record PeerLinkDto(string Id, string Name, string Host, int Port, int HttpsPort, string? Ca, string Token, bool CaShared, string? CaError);

/// <summary>
/// Vincula otras PCs desde esta, de servidor a servidor. Así la app no necesita confiar todavía en el certificado
/// de la PC nueva: esta la busca, se vincula con su PIN, le devuelve el token a la app y le pasa su CA para que
/// el celu confíe en las dos con un solo certificado.
/// Las llamadas a la otra PC van por HTTPS sin validar su certificado (todavía es de otra CA): protege el PIN
/// y la CA de quien solo escucha la red.
/// </summary>
public sealed class PeerLinkService
{
    private readonly CertificateService _certs;
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    })
    { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PeerLinkService(CertificateService certs) => _certs = certs;

    /// <summary>Identifica la PC en esa dirección (IP o IP:puerto, HTTP o HTTPS). Null si no es un InfoPanel.</summary>
    public async Task<PeerHelloDto?> ProbeAsync(string address)
    {
        if (ParseAddress(address) is not var (host, port)) return null;
        var urls = port is { } p ? new[] { $"http://{host}:{p}", $"https://{host}:{p}" } : new[] { $"http://{host}:5055", $"https://{host}:5056" };
        foreach (var url in urls)
        {
            try
            {
                var h = await _http.GetFromJsonAsync<JsonElement>(url + "/api/hello", Json);
                if (h.GetProperty("app").GetString() != "InfoPanel") continue;
                return new PeerHelloDto(
                    h.GetProperty("id").GetString()!,
                    h.GetProperty("name").GetString() ?? "PC",
                    host,
                    h.GetProperty("port").GetInt32(),
                    h.GetProperty("httpsPort").GetInt32(),
                    h.TryGetProperty("ca", out var ca) ? ca.GetString() : null,
                    h.TryGetProperty("paired", out var paired) && paired.GetBoolean());
            }
            catch { }
        }
        return null;
    }

    /// <summary>Se vincula con el PIN y, si se pide, le pasa la CA de esta PC. Devuelve el error legible o el resultado.</summary>
    public async Task<(PeerLinkDto? Link, string? Error)> LinkAsync(string address, string pin, bool shareCa)
    {
        if (await ProbeAsync(address) is not { } peer) return (null, "No se encontró InfoPanel en esa dirección");

        string? token = null;
        foreach (var url in new[] { Https(peer), $"http://{peer.Host}:{peer.Port}" })
        {
            try
            {
                var r = await _http.PostAsJsonAsync(url + "/api/pair", new { pin }, Json);
                if (r.StatusCode == HttpStatusCode.Unauthorized) return (null, "PIN incorrecto");
                if (!r.IsSuccessStatusCode) continue;
                token = (await r.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("token").GetString();
                break;
            }
            catch { }
        }
        if (token is null) return (null, "No se pudo vincular con esa PC");

        var shared = peer.Ca == _certs.CaId;
        string? caError = null;
        if (shareCa && !shared)
        {
            caError = await ShareCaAsync(peer.Host, peer.HttpsPort, token);
            shared = caError is null;
        }
        return (new PeerLinkDto(peer.Id, peer.Name, peer.Host, peer.Port, peer.HttpsPort, shared ? _certs.CaId : peer.Ca, token, shared, caError), null);
    }

    /// <summary>Le pasa la CA de esta PC a otra ya vinculada (con un token de esa PC). Devuelve un error legible o null.</summary>
    public async Task<string?> ShareCaAsync(string host, int httpsPort, string token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{host}:{httpsPort}/api/ca/adopt")
            {
                Content = JsonContent.Create(new { pfx = Convert.ToBase64String(_certs.ExportCa()) }, options: Json),
            };
            req.Headers.Authorization = new("Bearer", token);
            var r = await _http.SendAsync(req);
            if (r.IsSuccessStatusCode) return null;
            return r.StatusCode switch
            {
                HttpStatusCode.NotFound => "Esa PC tiene una versión anterior de InfoPanel: actualizala y probá de nuevo",
                HttpStatusCode.Unauthorized => "Esa PC desvinculó este dispositivo",
                _ => "Esa PC rechazó el certificado",
            };
        }
        catch
        {
            return "No se pudo conectar con esa PC";
        }
    }

    private static string Https(PeerHelloDto p) => $"https://{p.Host}:{p.HttpsPort}";

    // "192.168.1.20", "192.168.1.20:5055", "http://pc.local:5056/" → (host, puerto o null)
    private static (string Host, int? Port)? ParseAddress(string address)
    {
        var a = (address ?? "").Trim();
        a = System.Text.RegularExpressions.Regex.Replace(a, "^[a-zA-Z]+://", "");
        a = a.Split('/')[0];
        if (a.Length == 0) return null;
        var parts = a.Split(':');
        if (parts.Length > 2) return null; // IPv6 sin corchetes: no se usa en la red local
        if (Uri.CheckHostName(parts[0]) == UriHostNameType.Unknown) return null;
        if (parts.Length == 1) return (parts[0], null);
        return int.TryParse(parts[1], out var port) && port is > 0 and < 65536 ? (parts[0], port) : null;
    }
}
