using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SeiMonitor.Core;
using Xunit;

namespace SeiMonitor.Tests;

public sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly List<(Func<HttpRequestMessage, bool> Predicate, Func<HttpRequestMessage, HttpResponseMessage> Responder)> _routes = new();
    private readonly object _lock = new();

    public List<HttpRequestMessage> RequestsReceived { get; } = new();
    public int TotalRequests
    {
        get { lock (_lock) { return RequestsReceived.Count; } }
    }

    public void Setup(Func<HttpRequestMessage, bool> predicate, Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        lock (_lock)
        {
            _routes.Add((predicate, responder));
        }
    }

    public void SetupResponse(string urlSubstring, HttpStatusCode status, string jsonBody)
    {
        Setup(
            req => req.RequestUri?.ToString().Contains(urlSubstring, StringComparison.OrdinalIgnoreCase) == true,
            req => new HttpResponseMessage(status)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            }
        );
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            RequestsReceived.Add(request);

            // Match in reverse order (most recent rule wins)
            for (int i = _routes.Count - 1; i >= 0; i--)
            {
                if (_routes[i].Predicate(request))
                {
                    return Task.FromResult(_routes[i].Responder(request));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"sucesso\": false, \"mensagem\": \"Mock route not configured\"}")
            });
        }
    }
}

public class SeiClientTests
{
    private readonly Database _db;
    private readonly Config _config;

    public SeiClientTests()
    {
        _db = new Database(":memory:");
        _config = new Config(_db);
        _config.SeiWsseiBaseUrl = "https://sei.pi.gov.br/api/v2";
        _config.SeiSeadBaseUrl = "https://api.sei.pi.gov.br";
        _config.SeiWsseiUsuario = "usuario.servico";
        _config.SeiWsseiOrgao = "0";
    }

    [Fact]
    public void T01_LazyAuth_NoHttpCallUntilFirstAction()
    {
        var handler = new MockHttpMessageHandler();
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        Assert.Equal(0, handler.TotalRequests);
        Assert.Null(client.CachedToken);
    }

    [Fact]
    public async Task Authentication_DoesNotUsePasswordFromDifferentAccount()
    {
        _config.SeiWsseiUsuario = $"sei-test-{Guid.NewGuid():N}";
        var target = CredentialStore.BuildTarget(_config.SeiWsseiUsuario);
        Assert.True(CredentialStore.SaveCredential(target, "outra-conta", "senha-teste"));
        try
        {
            var handler = new MockHttpMessageHandler();
            using var client = new SeiClient(_config, _db, handler);

            var error = await Assert.ThrowsAsync<SeiException>(() => client.AuthenticateAsync());

            Assert.Equal(SeiErrorCode.NaoConfigurado, error.ErrorCode);
            Assert.Equal(0, handler.TotalRequests);
        }
        finally
        {
            CredentialStore.DeleteCredential(target);
        }
    }

    [Fact]
    public async Task T02_LazyAuth_FirstCallPerformsLogin()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"jwt_token_123\"}}");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var auth = await client.AuthenticateAsync();

        Assert.NotNull(auth);
        Assert.Equal("jwt_token_123", auth.Token);
        Assert.Equal("WSSEI", auth.SourceApi);
        Assert.Equal("jwt_token_123", client.CachedToken);
        Assert.Equal(1, handler.TotalRequests);

        // Chamada subsequente sem forceRenew não gera nova requisição HTTP
        var auth2 = await client.AuthenticateAsync();
        Assert.Equal("jwt_token_123", auth2.Token);
        Assert.Equal(1, handler.TotalRequests);
    }

    [Fact]
    public async Task T03_ConcurrentAuth_SemaphoreGuardsSingleLogin()
    {
        var handler = new MockHttpMessageHandler();
        int loginCount = 0;

        handler.Setup(
            req => req.RequestUri?.ToString().Contains("/autenticar") == true,
            req =>
            {
                Interlocked.Increment(ref loginCount);
                Thread.Sleep(50); // Simula latência de rede
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"sucesso\": true, \"data\": {\"token\": \"jwt_shared_token\"}}", Encoding.UTF8, "application/json")
                };
            }
        );

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() => client.AuthenticateAsync())).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal("jwt_shared_token", r.Token));
        Assert.Equal(1, loginCount);
    }

    [Fact]
    public async Task T04_MandatoryHeaders_InjectedOnEveryRequest()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"token_alpha\"}}");
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.OK, "{\"sucesso\": true, \"total\": 0, \"data\": []}");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        await client.SearchProcessesAsync("110000001");

        var searchReq = handler.RequestsReceived.FirstOrDefault(r => r.RequestUri?.ToString().Contains("/processo/pesquisar") == true);
        Assert.NotNull(searchReq);

        Assert.True(searchReq.Headers.Contains("token"));
        Assert.Equal("token_alpha", searchReq.Headers.GetValues("token").First());

        Assert.True(searchReq.Headers.Contains("unidade"));
        Assert.Equal("110000001", searchReq.Headers.GetValues("unidade").First());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task T05_RejectedToken_AutomaticRenewalAndRetrySucceeds(HttpStatusCode rejectedStatus)
    {
        var handler = new MockHttpMessageHandler();
        int authCalls = 0;
        int searchCalls = 0;

        handler.Setup(
            req => req.RequestUri?.ToString().Contains("/autenticar") == true,
            req =>
            {
                int count = Interlocked.Increment(ref authCalls);
                string token = count == 1 ? "expired_token" : "fresh_token";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"sucesso\": true, \"data\": {{\"token\": \"{token}\"}}}}", Encoding.UTF8, "application/json")
                };
            }
        );

        handler.Setup(
            req => req.RequestUri?.ToString().Contains("/processo/pesquisar") == true,
            req =>
            {
                int count = Interlocked.Increment(ref searchCalls);
                if (count == 1)
                {
                    return new HttpResponseMessage(rejectedStatus);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"sucesso\": true, \"total\": 1, \"data\": [{\"idProcedimento\": \"10\", \"protocoloFormatado\": \"0001/2026\"}]}", Encoding.UTF8, "application/json")
                };
            }
        );

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var result = await client.SearchProcessesAsync("110000001");

        Assert.NotNull(result);
        Assert.Equal(1, result.Total);
        Assert.Single(result.Items);
        Assert.Equal("fresh_token", client.CachedToken);

        // 1 login inicial + 1 busca rejeitada + 1 renovação + 1 nova busca.
        Assert.Equal(2, authCalls);
        Assert.Equal(2, searchCalls);
    }

    [Fact]
    public async Task T06_ConsecutiveHttp401_ThrowsSeiAcessoNegado()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        // Busca sempre responde 401
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.Unauthorized, "{\"sucesso\": false}");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var ex = await Assert.ThrowsAsync<SeiException>(() => client.SearchProcessesAsync("110000001"));

        Assert.Equal("SEI_ACESSO_NEGADO", ex.SafeErrorCode);
        Assert.Equal(SeiErrorCode.AcessoNegado, ex.ErrorCode);
    }

    [Fact]
    public async Task T07_SolrLeakInPayload_SanitizesAndNeverLeaksCredentials()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");

        string solrLeakPayload = """
        {
            "sucesso": false,
            "mensagem": "Falha no Solr: SolrServerException: Server at http://usuario_solr:senha_secreta_solr@10.0.0.1:8983/solr/processos returned status 500",
            "exception": "org.apache.solr.common.SolrException: Cannot connect to http://usuario_solr:senha_secreta_solr@10.0.0.1:8983"
        }
        """;
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.OK, solrLeakPayload);

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var ex = await Assert.ThrowsAsync<SeiException>(() => client.SearchProcessesAsync("110000001"));

        Assert.Equal("SEI_FALHA_PESQUISA", ex.SafeErrorCode);
        Assert.DoesNotContain("usuario_solr", ex.Message);
        Assert.DoesNotContain("senha_secreta_solr", ex.Message);
        Assert.DoesNotContain("8983", ex.Message);
        Assert.DoesNotContain("10.0.0.1", ex.Message);
    }

    [Fact]
    public async Task T08_WsseiTimeout_TriggersFallbackToSead()
    {
        var handler = new MockHttpMessageHandler();

        // WSSEI /processo/pesquisar falha por 500
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"wssei_tok\"}}");
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.InternalServerError, "Server Error");

        // SEAD autenticação e consulta têm sucesso
        handler.SetupResponse("/v1/orgaos/usuarios/login", HttpStatusCode.OK, "{\"Token\": \"sead_tok_456\"}");
        string seadConsultaResponse = """
        [
            {
                "IdProcedimento": "555",
                "ProcedimentoFormatado": "00055.000555/2026-99",
                "TipoProcedimento": { "Nome": "Processo Administrativo" },
                "Especificacao": "Processo recuperado via SEAD"
            }
        ]
        """;
        handler.Setup(
            req => req.RequestUri?.AbsolutePath.EndsWith("/procedimentos/consulta") == true,
            req =>
            {
                Assert.Equal("sead_tok_456", Assert.Single(req.Headers.GetValues("token")));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(seadConsultaResponse, Encoding.UTF8, "application/json")
                };
            });

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var result = await client.SearchProcessesAsync("110000001");

        Assert.NotNull(result);
        Assert.Single(result.Items);
        Assert.Equal("555", result.Items[0].IdProcedimento);
        Assert.Equal("00055.000555/2026-99", result.Items[0].ProtocoloFormatado);
    }

    [Fact]
    public async Task WsseiRenewalFailure_ContinuesOnSeadAndRenewsItsToken()
    {
        var handler = new MockHttpMessageHandler();
        int wsseiLogins = 0;
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/autenticar") == true, _ =>
            ++wsseiLogins == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"token":"wssei_token"}}""")
                }
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/processo/pesquisar") == true, req =>
        {
            Assert.Equal("wssei_token", Assert.Single(req.Headers.GetValues("token")));
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        int seadLogins = 0;
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/usuarios/login") == true, _ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"Token":"sead_token_{{++seadLogins}}"}""")
            });
        var seadTokens = new List<string>();
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/procedimentos/consulta") == true, req =>
        {
            seadTokens.Add(Assert.Single(req.Headers.GetValues("token")));
            return seadTokens.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        });

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        var result = await client.SearchProcessesAsync("110000001");

        Assert.Empty(result.Items);
        Assert.Equal(2, wsseiLogins);
        Assert.Equal(new[] { "sead_token_1", "sead_token_2" }, seadTokens);
        var auth = await client.AuthenticateAsync();
        Assert.Equal("SEAD", auth.SourceApi);
        Assert.Equal("sead_token_2", auth.Token);
    }

    [Fact]
    public async Task ChangingPrimaryApi_ReplacesCachedSessionAndUsesSeadFirst()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, """{"data":{"token":"wssei_token"}}""");
        handler.SetupResponse("/usuarios/login", HttpStatusCode.OK, """{"Token":"sead_token"}""");
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/procedimentos") == true, req =>
        {
            Assert.Equal("sead_token", Assert.Single(req.Headers.GetValues("token")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        });
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        Assert.Equal("WSSEI", (await client.AuthenticateAsync()).SourceApi);

        _config.PrimaryApi = "SEAD";
        await client.SearchProcessesAsync("110000001");

        Assert.Equal("SEAD", client.ActiveApiSource);
        Assert.Equal(3, handler.TotalRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeadAsPrimary_UsesWsseiFallbackOnLoginOrOperationFailure(bool failLogin)
    {
        _config.PrimaryApi = "SEAD";
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/usuarios/login", failLogin ? HttpStatusCode.Forbidden : HttpStatusCode.OK,
            """{"Token":"sead_token"}""");
        handler.SetupResponse("/procedimentos", HttpStatusCode.ServiceUnavailable, "");
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, """{"data":{"token":"wssei_token"}}""");
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/processo/pesquisar") == true, req =>
        {
            Assert.Equal("wssei_token", Assert.Single(req.Headers.GetValues("token")));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"sucesso":true,"total":0,"data":[]}""")
            };
        });

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        await client.SearchProcessesAsync("110000001");

        Assert.EndsWith("/usuarios/login", handler.RequestsReceived[0].RequestUri!.AbsolutePath);
        Assert.Equal(failLogin ? 3 : 4, handler.TotalRequests);
    }

    [Fact]
    public async Task WsseiLogin_LoadsUnitsInConfiguredOrder()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK,
            """{"data":{"token":"wssei_token","unidades":[{"id":"110000001","sigla":"GINFO"}]}}""");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        var unit = Assert.Single(await client.GetUserUnitsAsync());
        Assert.Equal("110000001", unit.Id);
        Assert.Equal(1, handler.TotalRequests);
    }

    [Fact]
    public async Task SeadLogin_LoadsUnitsFromIdField()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/usuarios/login", HttpStatusCode.OK,
            """{"Token":"sead_token","Unidades":[{"Id":"110000001","Sigla":"GINFO","Descricao":"Gerência"}]}""");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        var unit = Assert.Single(await client.GetUserUnitsAsync());

        Assert.Equal("110000001", unit.Id);
        Assert.Equal("GINFO", unit.Sigla);
        Assert.Equal("GINFO (110000001) — Gerência", unit.Display);
    }

    [Fact]
    public async Task SeadReadsUseFormattedProtocolAndPreserveInternalId()
    {
        const string id = "123";
        const string protocolo = "00000.000123/2026-45";
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.Forbidden, "");
        handler.SetupResponse("/usuarios/login", HttpStatusCode.OK, """{"Token":"sead_token"}""");
        handler.SetupResponse("documentos?protocolo_procedimento=00000.000123%2F2026-45", HttpStatusCode.OK,
            """{"Documentos":[]}""");
        handler.SetupResponse("andamentos?protocolo_procedimento=00000.000123%2F2026-45", HttpStatusCode.OK,
            """{"Andamentos":[]}""");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        var summary = await client.GetLightSummaryAsync(id, "110000001", protocolo, CancellationToken.None);

        _db.UpsertMonitoredProcess(new MonitoredProcess { Id = id, ProtocoloFormatado = protocolo });
        var detail = await client.GetProcessDetailsAsync(id, "110000001");

        Assert.Equal(id, summary.IdProcedimento);
        Assert.Equal(protocolo, summary.ProtocoloFormatado);
        Assert.Equal(id, detail.IdProcedimento);
        Assert.Equal(protocolo, detail.ProtocoloFormatado);
    }

    [Theory]
    [InlineData("WSSEI")]
    [InlineData("SEAD")]
    public async Task SearchProcesses_AcceptsTotalAsText(string primary)
    {
        _config.PrimaryApi = primary;
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, """{"data":{"token":"wssei_token"}}""");
        handler.SetupResponse("/usuarios/login", HttpStatusCode.OK, """{"Token":"sead_token"}""");
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.OK, """
            {"sucesso":true,"total":"17","data":[{"idProcedimento":"123","protocoloFormatado":"00001.000123/2026-00"}]}
            """);
        handler.SetupResponse("/procedimentos", HttpStatusCode.OK, """
            {"Info":{"TotalItens":"17"},"Procedimentos":[{"IdProcedimento":"123","ProcedimentoFormatado":"00001.000123/2026-00"}]}
            """);

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));
        var result = await client.SearchProcessesAsync("110000001");
        Assert.Equal(17, result.Total);
        Assert.Equal("123", Assert.Single(result.Items).IdProcedimento);
    }

    [Fact]
    public async Task T09_BothWsseiAndSeadFail_BubblesWsseiPrimaryError()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.InternalServerError, "WSSEI down");
        handler.SetupResponse("/v1/orgaos/usuarios/login", HttpStatusCode.InternalServerError, "SEAD down");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var ex = await Assert.ThrowsAsync<SeiException>(() => client.AuthenticateAsync(forceRenew: true));
        Assert.Equal("SEI_INDISPONIVEL", ex.SafeErrorCode);
    }

    [Fact]
    public async Task T10_GetLightSummaryAsync_UsesLimit1()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");

        handler.SetupResponse("/documento/listar/123", HttpStatusCode.OK, """{"sucesso":true,"total":"15","data":[]}""");
        handler.SetupResponse("/atividade/listar", HttpStatusCode.OK, """
        {
            "sucesso": true,
            "total": 5,
            "data": [
                {
                    "id": "1",
                    "atributos": {
                        "data": "29/10/2026",
                        "hora": "14:30:00",
                        "informacao": "Processo recebido na unidade",
                        "usuario": "servidor.colega"
                    }
                }
            ]
        }
        """);

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var summary = await client.GetLightSummaryAsync("123", "110000001");

        Assert.NotNull(summary);
        Assert.Equal("123", summary.IdProcedimento);
        Assert.Equal(15, summary.TotalDocumentos);
        Assert.Equal("29/10/2026 14:30:00", summary.UltimaAtividadeData);
        Assert.Equal("Processo recebido na unidade", summary.UltimaAtividadeDesc);
        Assert.Equal("servidor.colega", summary.UltimoUsuarioNome);

        // Verifica que as requisições contêm limit=1
        var docReq = handler.RequestsReceived.First(r => r.RequestUri?.ToString().Contains("/documento/listar/123") == true);
        var ativReq = handler.RequestsReceived.First(r => r.RequestUri?.ToString().Contains("/atividade/listar") == true);

        Assert.Contains("limit=1", docReq.RequestUri?.Query);
        Assert.Contains("limit=1", ativReq.RequestUri?.Query);
    }

    [Fact]
    public async Task T11_GetProcessDetailsAsync_ReturnsCompleteDetail()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");

        handler.SetupResponse("/processo/999", HttpStatusCode.OK, """
        {
            "sucesso": true,
            "data": {
                "protocoloFormatado": "00099.000999/2026-00",
                "descricao": "Processo Detalhado",
                "tipoProcesso": "Aquisição",
                "unidade": { "sigla": "GINFO" },
                "status": { "nivelAcessoGlobal": "0" },
                "dadosAbertura": { "unidades": ["GINFO", "DTI"] }
            }
        }
        """);

        handler.SetupResponse("/documento/listar/999", HttpStatusCode.OK, """
        {
            "sucesso": true,
            "total": 1,
            "data": [
                {
                    "id": "doc1",
                    "protocoloFormatado": "Doc 101",
                    "nomeComposto": "Despacho 101",
                    "tipo": "Despacho",
                    "mimeType": "text/html",
                    "tipoDocumento": "G",
                    "idUnidade": "110000001",
                    "status": { "podeVisualizarDocumento": "S", "documentoCancelado": "N", "documentoSigiloso": "N" }
                }
            ]
        }
        """);

        handler.SetupResponse("/atividade/listar", HttpStatusCode.OK, """
        {
            "sucesso": true,
            "total": 1,
            "data": [
                {
                    "id": 101,
                    "atributos": {
                        "data": "30/10/2026",
                        "hora": "08:00:00",
                        "informacao": "Despacho <b>recebido</b>",
                        "unidade": "GINFO",
                        "usuario": "servidor.colega"
                    }
                },
                {
                    "id": "at1",
                    "data": "29/10/2026",
                    "hora": "10:00:00",
                    "descricao": "Despacho emitido",
                    "unidade": { "sigla": "GINFO" },
                    "usuario": "victor.lima"
                }
            ]
        }
        """);

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var detail = await client.GetProcessDetailsAsync("999", "110000001");

        Assert.NotNull(detail);
        Assert.Equal("999", detail.IdProcedimento);
        Assert.Equal("00099.000999/2026-00", detail.ProtocoloFormatado);
        Assert.Equal("Processo Detalhado", detail.Descricao);
        Assert.Equal("Aquisição", detail.TipoProcesso);
        Assert.Equal("GINFO", detail.UnidadeSigla);
        Assert.Equal(0, detail.NivelAcessoGlobal);
        Assert.Equal(2, detail.UnidadesAbertas.Count);
        Assert.Single(detail.Documentos);
        Assert.Collection(detail.Atividades,
            activity => Assert.Equal(new SeiActivityItem("101", "30/10/2026", "08:00:00", "Despacho <b>recebido</b>", "GINFO", "servidor.colega"), activity),
            activity => Assert.Equal(new SeiActivityItem("at1", "29/10/2026", "10:00:00", "Despacho emitido", "GINFO", "victor.lima"), activity));
    }

    [Fact]
    public async Task T11b_GetProcessDetailsAsync_ReadsDocumentAtributos_AndOpenUnitList()
    {
        // Formato real do WSSEI: campos do documento em atributos; unidades abertas em dadosAbertura.lista[].sigla.
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/555", HttpStatusCode.OK, """
            {"sucesso":true,"data":{"atributos":{"protocoloFormatado":"00003.013052/2026-63",
             "dadosAbertura":{"info":"Processo aberto somente na unidade SEAD-PI/GAB/NTGD/GES.",
               "unidades":[{"id":"1","nome":"Núcleo"}],"lista":[{"sigla":"SEAD-PI/GAB/NTGD/GES"}]}}}}
            """);
        handler.SetupResponse("/documento/listar/555", HttpStatusCode.OK, """
            {"sucesso":true,"total":"1","data":[{"id":"27245039","atributos":{"idProtocolo":"27245039",
             "protocoloFormatado":"0027245039","nomeComposto":"Memorando 10 (0027245039)","tipo":"Memorando",
             "tipoDocumento":"I","mimeType":"html","idUnidade":"110000001",
             "status":{"podeVisualizarDocumento":"S","documentoCancelado":"N","documentoSigiloso":"N"}}}]}
            """);
        handler.SetupResponse("/atividade/listar", HttpStatusCode.OK, """{"sucesso":true,"total":0,"data":[]}""");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var detail = await client.GetProcessDetailsAsync("555", "110000001");

        Assert.Equal(new[] { "SEAD-PI/GAB/NTGD/GES" }, detail.UnidadesAbertas);
        var doc = Assert.Single(detail.Documentos);
        Assert.Equal("27245039", doc.Id);
        Assert.Equal("0027245039", doc.ProtocoloFormatado);
        Assert.Equal("Memorando 10 (0027245039)", doc.NomeComposto);
        Assert.Equal("Memorando", doc.Tipo);
        Assert.Equal("110000001", doc.IdUnidade);
        Assert.True(doc.PodeVisualizar);
    }

    [Fact]
    public void NewestFirst_OrdersByRealDate_NotText()
    {
        var sorted = SeiActivityItem.NewestFirst(new[]
        {
            new SeiActivityItem("1", "05/10/2026", "12:41:17", "a", null, null),
            new SeiActivityItem("2", "03/12/2026", "08:50:53", "b", null, null),
            new SeiActivityItem("3", "02/10/2026", "10:16:27", "c", null, null),
        });

        Assert.Equal(new[] { "2", "1", "3" }, sorted.Select(a => a.Id));
    }

    [Fact]
    public async Task T12_SearchProcesses_OmittedData_ReturnsEmptyList()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        // WSSEI sem resultados responde sucesso: true e total: 0, omitindo 'data'
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.OK, "{\"sucesso\": true, \"total\": 0}");

        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var result = await client.SearchProcessesAsync("110000001");

        Assert.NotNull(result);
        Assert.Equal(0, result.Total);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task GetProcessDetailsAsync_ReadsWsseiAtributos()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/30246000", HttpStatusCode.OK, """
            {"sucesso":true,"data":{"id":"30246000","atributos":{"idProcedimento":"30246000","numero":"00002.004567/2026-11",
             "tipoProcesso":"Pessoal: Férias","descricao":"Solicitação de férias","unidade":{"idUnidade":"1","sigla":"GINFO"},
             "status":{"nivelAcessoGlobal":"1"}}}}
            """);
        handler.SetupResponse("/documento/listar/30246000", HttpStatusCode.OK, """{"sucesso":true,"total":0}""");
        handler.SetupResponse("/atividade/listar", HttpStatusCode.OK, """{"sucesso":true,"total":0}""");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var detail = await client.GetProcessDetailsAsync("30246000", "110000001");

        Assert.Equal("00002.004567/2026-11", detail.ProtocoloFormatado);
        Assert.Equal("Pessoal: Férias", detail.TipoProcesso);
        Assert.Equal("Solicitação de férias", detail.Descricao);
        Assert.Equal("GINFO", detail.UnidadeSigla);
    }

    [Fact]
    public async Task ListAcompanhamentosAsync_ReadsUserListingAndGroups()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/listar/meus/acompanhamentos", HttpStatusCode.OK, """
            {"sucesso":true,"total":2,"data":[
              {"id":"100","atributos":{"idProcedimento":"100","numero":"00002.000100/2026-00","tipoProcesso":"Licitação","descricao":"Contrato","unidade":{"sigla":"GINFO"}}},
              {"id":200,"atributos":{"idProcedimento":200,"numero":"00002.000200/2026-00"}}]}
            """);
        handler.SetupResponse("/acompanhamentoespecial/listar", HttpStatusCode.OK, """
            {"sucesso":true,"total":1,"data":[{"idAcompanhamento":5,"idGrupoAcompanhamento":7,"nomeGrupoAcompanhamento":"Contratos","protocoloFormatado":"00002.000100/2026-00"}]}
            """);
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var items = await client.ListAcompanhamentosAsync("110000001");

        Assert.Equal(2, items.Count);
        Assert.Equal(("100", "00002.000100/2026-00", "Licitação", "Contrato"), (items[0].Process.IdProcedimento, items[0].Process.ProtocoloFormatado, items[0].Process.TipoProcesso, items[0].Process.Descricao));
        Assert.Equal(("7", "Contratos"), (items[0].GrupoId, items[0].GrupoNome));
        Assert.Equal("200", items[1].Process.IdProcedimento);
        Assert.Null(items[1].GrupoId);
        Assert.Contains(handler.RequestsReceived, r => r.RequestUri!.Query.Contains("start=0") && r.RequestUri.Query.Contains("limit=100"));
    }

    [Fact]
    public async Task GetProcessDetailsAsync_ReadsAllDocumentPages()
    {
        static string Page(int from, int count) =>
            "{\"sucesso\":true,\"total\":150,\"data\":[" + string.Join(",", Enumerable.Range(from, count).Select(i => $"{{\"id\":{i},\"nomeComposto\":\"Doc {i}\"}}")) + "]}";
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/77", HttpStatusCode.OK, """{"sucesso":true,"data":{"atributos":{"numero":"00002.000077/2026-00"}}}""");
        handler.Setup(r => r.RequestUri!.AbsolutePath.EndsWith("/documento/listar/77"), r => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(r.RequestUri!.Query.Contains("start=0") ? Page(1, 100) : Page(101, 50))
        });
        handler.SetupResponse("/atividade/listar", HttpStatusCode.OK, """{"sucesso":true,"total":0}""");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var detail = await client.GetProcessDetailsAsync("77", "110000001");

        Assert.Equal(150, detail.Documentos.Count);
        Assert.Equal("150", detail.Documentos[^1].Id);
    }

    [Fact]
    public async Task ListInboxAsync_ReadsUnitReceivedAndGenerated_NotSearch()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.Setup(r => r.RequestUri!.Query.Contains("tipo=R"), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"sucesso":true,"total":2,"data":[{"id":1,"atributos":{"idProcedimento":1,"numero":"00349.000458/2026-75"}},{"id":2,"atributos":{"idProcedimento":2,"numero":"00003.011808/2026-30"}}]}""")
        });
        handler.Setup(r => r.RequestUri!.Query.Contains("tipo=G"), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"sucesso":true,"total":2,"data":[{"id":2,"atributos":{"idProcedimento":2,"numero":"00003.011808/2026-30"}},{"id":3,"atributos":{"idProcedimento":3,"numero":"00003.014178/2026-55"}}]}""")
        });
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var items = await client.ListInboxAsync("110000001");

        Assert.Equal(new[] { "1", "2", "3" }, items.Select(i => i.IdProcedimento));
        Assert.Equal("00349.000458/2026-75", items[0].ProtocoloFormatado);
        Assert.DoesNotContain(handler.RequestsReceived, r => r.RequestUri!.AbsolutePath.Contains("pesquisar"));
        Assert.Contains(handler.RequestsReceived, r => r.RequestUri!.AbsolutePath.EndsWith("/processo/listar") && r.RequestUri.Query.Contains("tipo=R&start=0&limit=100"));
    }

    [Fact]
    public async Task ListUnitUsers_And_AssignProcess_UseWsseiEndpoints()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/usuario/listar", HttpStatusCode.OK, """{"sucesso":true,"total":"2","data":[{"id_usuario":"2","sigla":"zeca","nome":"Zeca"},{"id_usuario":"1","sigla":"ana","nome":"Ana"}]}""");
        handler.SetupResponse("/processo/atribuir", HttpStatusCode.OK, """{"sucesso":true}""");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var users = await client.ListUnitUsersAsync("110000001");
        await client.AssignProcessAsync("00003.000086/2024-26", users[0].Id, "110000001");

        Assert.Equal(new[] { "Ana (ana)", "Zeca (zeca)" }, users.Select(u => u.Exibicao));
        Assert.Contains(handler.RequestsReceived, r => r.RequestUri!.Query.Contains("unidade=110000001"));
        var post = Assert.Single(handler.RequestsReceived, r => r.RequestUri!.AbsolutePath.EndsWith("/processo/atribuir"));
        Assert.Equal(HttpMethod.Post, post.Method);
    }

    [Fact]
    public async Task AssignProcess_SucessoFalse_Throws()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/atribuir", HttpStatusCode.OK, """{"sucesso":false,"mensagem":"segredo"}""");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        await Assert.ThrowsAsync<SeiException>(() => client.AssignProcessAsync("X", "1", "110000001"));
    }

    [Fact]
    public async Task ListInboxAsync_ReadsSeiVisualizedFlag()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.Setup(r => r.RequestUri!.Query.Contains("tipo=R"), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"sucesso":true,"total":3,"data":[ {"id":1,"atributos":{"idProcedimento":1,"numero":"A","status":{"processoAcessadoUnidade":"S","processoAcessadoUsuario":"N"}}}, {"id":2,"atributos":{"idProcedimento":2,"numero":"B","status":{"processoAcessadoUnidade":"N","processoAcessadoUsuario":"N"}}}, {"id":3,"atributos":{"idProcedimento":3,"numero":"C"}}]}""")
        });
        handler.Setup(r => r.RequestUri!.Query.Contains("tipo=G"), _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"sucesso":true,"total":0,"data":[]}""")
        });
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var items = await client.ListInboxAsync("110000001");

        Assert.Equal(new bool?[] { true, false, null }, items.Select(i => i.Visualizado));
    }

    [Fact]
    public async Task ListAcompanhamentosAsync_UsesUnitListing_WhenUserListingFails_ResolvingIdByNumber()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/listar/meus/acompanhamentos", HttpStatusCode.OK, """{"sucesso":false}""");
        handler.SetupResponse("/acompanhamentoespecial/listar", HttpStatusCode.OK, """
            {"sucesso":true,"total":1,"data":[{"idAcompanhamento":5,"idGrupoAcompanhamento":7,"nomeGrupoAcompanhamento":"Contratos",
             "idProtocolo":"","protocoloFormatado":"00002.000100/2026-00","nomeTipoProcedimento":"Licitação"}]}
            """);
        handler.SetupResponse("/processo/pesquisar", HttpStatusCode.OK, """
            {"sucesso":true,"total":2,"data":[
              {"idProcedimento":999,"protocoloFormatadoProcedimento":"00002.000999/2026-00"},
              {"idProcedimento":100,"protocoloFormatadoProcedimento":"00002.000100/2026-00"}]}
            """);
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        var item = Assert.Single(await client.ListAcompanhamentosAsync("110000001"));

        Assert.Equal(("100", "00002.000100/2026-00", "Licitação"), (item.Process.IdProcedimento, item.Process.ProtocoloFormatado, item.Process.TipoProcesso));
        Assert.Equal(("7", "Contratos"), (item.GrupoId, item.GrupoNome));
    }

    [Fact]
    public async Task ResourceDenied_RenewsTokenOnlyOnce()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": true, \"data\": {\"token\": \"tok\"}}");
        handler.SetupResponse("/processo/listar/meus/acompanhamentos", HttpStatusCode.Forbidden, "{}");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha123"));

        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAsync<SeiException>(() => client.ListAcompanhamentosAsync("110000001"));

        // Login inicial + uma renovação; sem novo login a cada requisição negada.
        Assert.Equal(2, handler.RequestsReceived.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/autenticar")));
    }

    [Fact]
    public async Task RejectedLogin_IsNotRetriedWithSamePassword()
    {
        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("/autenticar", HttpStatusCode.OK, "{\"sucesso\": false}");
        using var client = new SeiClient(_config, _db, handler, ("usuario.servico", "senha-errada"));

        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => client.AuthenticateAsync());

        Assert.Equal(1, handler.RequestsReceived.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/autenticar")));
    }
}
