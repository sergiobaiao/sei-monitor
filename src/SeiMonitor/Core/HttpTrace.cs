using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SeiMonitor.Core;

/// <summary>
/// Rastro em memória (nunca em disco) das requisições ao SEI, para o modo AVANÇADO da aba Logs.
/// Desligado por padrão. Nunca mostra corpo de requisição (o login leva a senha), cabeçalho de token,
/// nem os campos <c>mensagem</c>/<c>exception</c> do WSSEI (o erro do Solr traz usuário e senha).
/// </summary>
public static class HttpTrace
{
    private const int MaxBodyChars = 4000;

    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "mensagem", "exception", "token", "senha", "password", "access_token", "refresh_token", "chave", "secret"
    };

    public static volatile bool Enabled;
    public static event Action<string>? EntryAdded;

    internal static void Add(string entry) => EntryAdded?.Invoke(entry);

    /// <summary>JSON reindentado com campos sensíveis trocados por ***; texto não-JSON é omitido.</summary>
    public static string Redact(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(sem corpo)";
        try
        {
            using var doc = JsonDocument.Parse(body);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                Write(doc.RootElement, writer);
            var text = Encoding.UTF8.GetString(stream.ToArray());
            return text.Length > MaxBodyChars ? text[..MaxBodyChars] + "\n… (truncado)" : text;
        }
        catch (JsonException)
        {
            return $"(corpo não-JSON omitido, {body.Length} caracteres)";
        }
    }

    private static void Write(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (SecretKeys.Contains(property.Name)) writer.WriteStringValue("***");
                    else Write(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(item, writer);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

/// <summary>Repassa as requisições e, com <see cref="HttpTrace.Enabled"/>, registra cada uma no rastro.</summary>
internal sealed class HttpTraceHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!HttpTrace.Enabled) return await base.SendAsync(request, ct).ConfigureAwait(false);

        var started = DateTime.Now;
        var watch = Stopwatch.StartNew();
        var unidade = request.Headers.TryGetValues("unidade", out var values) ? string.Join(",", values) : "-";
        var line = $"{started:HH:mm:ss.fff}  {request.Method} {request.RequestUri}  [unidade {unidade}]";
        try
        {
            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            HttpTrace.Add($"{line}\n→ HTTP {(int)response.StatusCode} em {watch.ElapsedMilliseconds} ms\n{HttpTrace.Redact(body)}");
            return response;
        }
        catch (Exception ex)
        {
            HttpTrace.Add($"{line}\n→ falhou após {watch.ElapsedMilliseconds} ms: {ex.GetType().Name}");
            throw;
        }
    }
}
