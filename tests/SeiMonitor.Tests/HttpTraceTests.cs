using System.Net;
using System.Net.Http;
using SeiMonitor.Core;
using Xunit;

namespace SeiMonitor.Tests;

public class HttpTraceTests
{
    [Fact]
    public void Redact_HidesSecretsAtAnyDepth_KeepsData()
    {
        var text = HttpTrace.Redact("""
            {"sucesso":false,"mensagem":"http://solr:senhaSolr@host","exception":"stack","data":{"token":"abc","atributos":{"numero":"00003.011808/2026-30","senha":"x"}}}
            """);

        Assert.DoesNotContain("senhaSolr", text);
        Assert.DoesNotContain("stack", text);
        Assert.DoesNotContain("abc", text);
        Assert.DoesNotContain("\"x\"", text);
        Assert.Contains("00003.011808/2026-30", text);
    }

    [Fact]
    public void Redact_OmitsNonJsonBodies()
    {
        Assert.StartsWith("(corpo não-JSON omitido", HttpTrace.Redact("<html>Solr user:pass</html>"));
    }

    [Fact]
    public async Task Handler_TracesWhenEnabled_AndNeverShowsRequestBody()
    {
        var entries = new List<string>();
        void OnEntry(string e) { if (e.Contains("sei.example")) lock (entries) entries.Add(e); } // outros testes rodam em paralelo
        HttpTrace.EntryAdded += OnEntry;
        HttpTrace.Enabled = true;
        try
        {
            var inner = new MockHttpMessageHandler();
            inner.SetupResponse("/autenticar", HttpStatusCode.OK, """{"sucesso":true,"data":{"token":"segredo"}}""");
            using var http = new HttpClient(new HttpTraceHandler(inner));

            using var response = await http.PostAsync("https://sei.example/api/v2/autenticar",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["senha"] = "minhaSenha" }));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains("segredo", body); // o chamador continua recebendo a resposta inteira
            var entry = Assert.Single(entries);
            Assert.Contains("POST https://sei.example/api/v2/autenticar", entry);
            Assert.Contains("HTTP 200", entry);
            Assert.DoesNotContain("segredo", entry);
            Assert.DoesNotContain("minhaSenha", entry);
        }
        finally
        {
            HttpTrace.Enabled = false;
            HttpTrace.EntryAdded -= OnEntry;
        }
    }
}
