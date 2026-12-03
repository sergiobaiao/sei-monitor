using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SeiMonitor.Core;

public sealed record SeiUnidadeItem(string Id, string Sigla, string Descricao)
{
    public string Display
    {
        get
        {
            var label = string.IsNullOrWhiteSpace(Sigla) ? Id : Sigla;
            if (!string.IsNullOrWhiteSpace(Id) && label != Id)
                label += $" ({Id})";
            return string.IsNullOrWhiteSpace(Descricao) ? label : $"{label} — {Descricao}";
        }
    }
}

public sealed record SeiOrgaoItem(string Id, string Sigla)
{
    public string Display => $"{Sigla} ({Id})";

    public static IReadOnlyList<SeiOrgaoItem> DefaultOrgaos { get; } = new SeiOrgaoItem[]
    {
        new("0", "GOV-PI"), new("49", "ADAPI-PI"), new("40", "ADH-PI"), new("17", "AGESPISA-PI"),
        new("59", "AGRESPI-PI"), new("76", "ALEPI-PI"), new("20", "BADESPI-PI"), new("14", "CBMEPI-PI"),
        new("41", "CCOM-PI"), new("65", "CDTER-PI"), new("79", "CEDDH-PI"), new("37", "CENDFOL-PI"),
        new("53", "CFLP-PI"), new("5", "CGE-PI"), new("27", "COJUV-PI"), new("60", "CVCI-PI"),
        new("48", "DER-PI"), new("16", "DETRAN-PI"), new("47", "DPE-PI"), new("29", "EMATER-PI"),
        new("11", "EMGERPI-PI"), new("2", "ETIPI-PI"), new("45", "FAPEPI-PI"), new("55", "FEPISERH-PI"),
        new("61", "FUAPI-PI"), new("9", "FUESPI-PI"), new("57", "FUNART-PI"), new("44", "FUNDESPI-PI"),
        new("34", "GAMIL-PI"), new("68", "GASPISA-PI"), new("58", "IASPI-PI"), new("33", "IDEPI-PI"),
        new("26", "IMEPI-PI"), new("7", "INTERPI-PI"), new("56", "INVESTEPIAUI-PI"), new("32", "ISBPI-PI"),
        new("23", "JUCEPI-PI"), new("75", "MUNICIPIO-PI"), new("30", "PC-PI"), new("3", "PGE-PI"),
        new("71", "PIAUILINK-PI"), new("21", "PIAUIPREV-PI"), new("73", "PIT-PI"), new("13", "PM-PI"),
        new("67", "PORTO-PI"), new("74", "REABILITAR-PI"), new("64", "SADA-PI"), new("42", "SAF-PI"),
        new("25", "SASC-PI"), new("28", "SDE-PI"), new("1", "SEAD-PI"), new("43", "SEAGRO-PI"),
        new("69", "SECEPI-PI"), new("52", "SECID-PI"), new("78", "SECOM-PI"), new("19", "SECULT-PI"),
        new("54", "SEDEC-PI"), new("8", "SEDUC-PI"), new("4", "SEFAZ-PI"), new("38", "SEFIR-PI"),
        new("31", "SEGOV-PI"), new("39", "SEID-PI"), new("35", "SEINFRA-PI"), new("18", "SEJUS-PI"),
        new("15", "SEMARH-PI"), new("24", "SEMPI-PI"), new("10", "SEPLAN-PI"), new("66", "SERES-PI"),
        new("36", "SESAPI-PI"), new("79", "SESB-PI"), new("50", "SETRANS-PI"), new("77", "SETRE-PI"),
        new("46", "SETUR-PI"), new("72", "SIA-PI"), new("51", "SIDERPI-PI"), new("12", "SSP-PI"),
        new("62", "SUPRES-PI"), new("6", "VICEGOV-PI"), new("63", "ZPE")
    };
}

public interface ISeiClient : IDisposable
{
    Task<SeiAuthResult> AuthenticateAsync(bool forceRenew = false, CancellationToken ct = default);
    Task<ProcessListResult> SearchProcessesAsync(string unidade, int start = 0, int limit = 50, CancellationToken ct = default);
    Task<LightProcessSummary> GetLightSummaryAsync(string idProcedimento, string unidade, CancellationToken ct = default);
    Task<ProcessDetail> GetProcessDetailsAsync(string idProcedimento, string unidade, CancellationToken ct = default);
    Task<LightProcessSummary> GetLightSummaryAsync(string idProcedimento, string unidade, string? protocolo, CancellationToken ct)
        => GetLightSummaryAsync(idProcedimento, unidade, ct);
    Task<ProcessDetail> GetProcessDetailsAsync(string idProcedimento, string unidade, string? protocolo, CancellationToken ct)
        => GetProcessDetailsAsync(idProcedimento, unidade, ct);
    Task<string?> ResolveUnitIdAsync(string? sigla, CancellationToken ct = default) => Task.FromResult<string?>(null);
    Task<List<SeiProcessItem>> ListInboxAsync(string unidade, CancellationToken ct = default) => Task.FromResult(new List<SeiProcessItem>());
    Task<HashSet<string>> ListAssignedToMeAsync(string unidade, CancellationToken ct = default) => Task.FromResult(new HashSet<string>());
    Task<List<SeiUsuarioItem>> ListUnitUsersAsync(string unidade, CancellationToken ct = default) => Task.FromResult(new List<SeiUsuarioItem>());
    Task AssignProcessAsync(string numeroProcesso, string idUsuario, string unidade, CancellationToken ct = default) => throw new NotSupportedException();
    Task<List<SeiAcompanhamentoItem>> ListAcompanhamentosAsync(string unidade, CancellationToken ct = default) => Task.FromResult(new List<SeiAcompanhamentoItem>());
    Task<List<SeiUnidadeItem>> GetUserUnitsAsync(bool forceRefresh = false, CancellationToken ct = default) => Task.FromResult(new List<SeiUnidadeItem>());
    Task<List<SeiOrgaoItem>> FetchOrgaosFromPortalAsync(CancellationToken ct = default) => Task.FromResult(new List<SeiOrgaoItem>(SeiOrgaoItem.DefaultOrgaos));
}

/// <summary>
/// Cliente resiliente de integração HTTP com o SEI, com prioridade configurável entre WSSEI v2 e SEAD.
/// Implementa autenticação lazy com SemaphoreSlim, renovação automática no 401 ou 403,
/// injeção dos cabeçalhos obrigatórios e descarte incondicional de erros para sanitização contra o bug do Solr.
/// </summary>
public sealed class SeiClient : ISeiClient
{
    private readonly Config _config;
    private readonly Database _db;
    private readonly HttpClient _httpClient;
    private readonly bool _disposeHttpClient;
    private readonly (string user, string pass)? _explicitCredentials;
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private volatile SeiAuthResult? _session;
    private string? _sessionPrimaryApi;
    private SeiAuthResult? _wsseiSession;
    private SeiAuthResult? _seadSession;

    public SeiClient(
        Config config,
        Database db,
        HttpMessageHandler? customHandler = null,
        (string user, string pass)? explicitCredentials = null)
    {
        _config = config;
        _db = db;
        _explicitCredentials = explicitCredentials;
        _disposeHttpClient = true;
        _httpClient = customHandler != null
            ? new HttpClient(new HttpTraceHandler(customHandler))
            : new HttpClient(new HttpTraceHandler(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) }));

        _httpClient.Timeout = TimeSpan.FromSeconds(_config.SeiTimeoutSeconds);
    }

    public SeiClient(
        Config config,
        Database db,
        HttpClient httpClient,
        (string user, string pass)? explicitCredentials = null)
    {
        _config = config;
        _db = db;
        _explicitCredentials = explicitCredentials;
        _disposeHttpClient = false;
        _httpClient = httpClient;
    }

    public string? CachedToken => _session?.Token;
    public string ActiveApiSource => _session?.SourceApi ?? _config.PrimaryApi;

    // =========================================================================
    // 1. Autenticação lazy e cache por API
    // =========================================================================

    public async Task<SeiAuthResult> AuthenticateAsync(bool forceRenew = false, CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var primaryApi = _config.PrimaryApi;
            if (!forceRenew && _sessionPrimaryApi == primaryApi && _session is { } cached)
            {
                return cached;
            }

            if (forceRenew || _sessionPrimaryApi != primaryApi)
            {
                _session = null;
                _wsseiSession = null;
                _seadSession = null;
            }

            _sessionPrimaryApi = primaryApi;
            return await AuthenticateInternalAsync(primaryApi, ct).ConfigureAwait(false);
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<SeiAuthResult> AuthenticateInternalAsync(string primaryApi, CancellationToken ct)
    {
        var fallback = OtherApi(primaryApi);
        try
        {
            return _session = await LoginToApiAsync(primaryApi, ct).ConfigureAwait(false);
        }
        catch (Exception primaryError) when (!ct.IsCancellationRequested && CanFallbackOnLogin(primaryError))
        {
            _db.Log("WARN", $"Autenticação em {primaryApi} falhou. Tentando {fallback}.");
            try
            {
                return _session = await LoginToApiAsync(fallback, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _db.Log("ERROR", $"Falha também na autenticação em {fallback}.");
            }

            throw;
        }
    }

    private async Task<SeiAuthResult> LoginToApiAsync(string api, CancellationToken ct)
    {
        var existing = api == "SEAD" ? _seadSession : _wsseiSession;
        if (existing != null) return existing;

        // Login recusado não se repete com a mesma senha: várias tentativas seguidas bloqueiam a conta no SEI.
        var (user, pass) = GetCredentials();
        int fingerprint = HashCode.Combine(api, user, pass, _config.SeiWsseiOrgao, _config.SeiSeadOrgao);
        if (_rejectedLogins.TryGetValue(api, out var rejected) && rejected.Fingerprint == fingerprint &&
            DateTime.UtcNow - rejected.At < RejectedLoginBackoff)
            throw new SeiException(SeiErrorCode.AcessoNegado);

        try
        {
            var token = api == "SEAD"
                ? await AuthenticateSeadAsync(ct).ConfigureAwait(false)
                : await AuthenticateWsseiAsync(ct).ConfigureAwait(false);
            _rejectedLogins.Remove(api);
            var session = new SeiAuthResult(token, api, DateTime.UtcNow);
            if (api == "SEAD") _seadSession = session; else _wsseiSession = session;
            return session;
        }
        catch (SeiException ex) when (ex.ErrorCode == SeiErrorCode.AcessoNegado)
        {
            _rejectedLogins[api] = (fingerprint, DateTime.UtcNow);
            _db.Log("WARN", $"Login em {api} recusado. Novas tentativas com a mesma senha suspensas por {RejectedLoginBackoff.TotalMinutes:0} min para não bloquear a conta.");
            throw;
        }
    }

    private static readonly TimeSpan RejectedLoginBackoff = TimeSpan.FromMinutes(30);
    private SeiAuthResult? _confirmedWsseiSession;
    private readonly Dictionary<string, (int Fingerprint, DateTime At)> _rejectedLogins = new();

    private async Task<string> AuthenticateWsseiAsync(CancellationToken ct)
    {
        var (user, pass) = GetCredentials();
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
        {
            throw new SeiException(SeiErrorCode.NaoConfigurado);
        }

        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/autenticar";

        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("usuario", user),
            new KeyValuePair<string, string>("senha", pass),
            new KeyValuePair<string, string>("orgao", _config.SeiWsseiOrgao)
        });

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsync(url, content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SeiException && IsTransientOrDown(ex))
        {
            throw new SeiException(SeiErrorCode.Indisponivel, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                _db.Log("WARN", $"Login no WSSEI retornou HTTP {(int)response.StatusCode}.");

            if (response.StatusCode == HttpStatusCode.Unauthorized ||
                response.StatusCode == HttpStatusCode.Forbidden ||
                response.StatusCode == (HttpStatusCode)422)
            {
                throw new SeiException(SeiErrorCode.AcessoNegado);
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new SeiException(SeiErrorCode.Indisponivel);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SeiException(SeiErrorCode.Indisponivel);
            }

            var jsonBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var token = ExtractWsseiToken(jsonBytes, out var units);
            _cachedWsseiUnits = units;
            return token;
        }
    }

    private static string ExtractWsseiToken(byte[] jsonBytes, out List<SeiUnidadeItem> units)
    {
        units = new List<SeiUnidadeItem>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBytes);
        }
        catch (JsonException)
        {
            throw new SeiException(SeiErrorCode.RespostaInvalida);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SeiException(SeiErrorCode.RespostaInvalida);

            ValidateWsseiResponse(root, isSearch: false);

            if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
            {
                if (dataProp.TryGetProperty("token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String)
                {
                    var token = tokenProp.GetString();
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        if (dataProp.TryGetProperty("unidades", out var unitsProp) && unitsProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var unit in unitsProp.EnumerateArray())
                            {
                                if (unit.ValueKind == JsonValueKind.Object && unit.TryGetProperty("id", out var id) &&
                                    id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                                {
                                    var value = id.ToString();
                                    if (!string.IsNullOrWhiteSpace(value))
                                    {
                                        var sigla = unit.TryGetProperty("sigla", out var prop) && prop.ValueKind == JsonValueKind.String
                                            ? prop.GetString() ?? value : value;
                                        units.Add(new SeiUnidadeItem(value, sigla, ""));
                                    }
                                }
                            }
                        }
                        return token;
                    }
                }
            }

            throw new SeiException(SeiErrorCode.RespostaInvalida);
        }
    }

    private async Task<string> AuthenticateSeadAsync(CancellationToken ct)
    {
        var (user, pass) = GetCredentials();
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
        {
            throw new SeiException(SeiErrorCode.NaoConfigurado);
        }

        var baseUrl = _config.SeiSeadBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/v1/orgaos/usuarios/login";

        var loginObj = new
        {
            Usuario = !string.IsNullOrWhiteSpace(_config.SeiSeadUsuario) ? _config.SeiSeadUsuario : user,
            Senha = pass,
            Orgao = _config.SeiSeadOrgao
        };

        var json = JsonSerializer.Serialize(loginObj);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsync(url, content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SeiException && IsTransientOrDown(ex))
        {
            throw new SeiException(SeiErrorCode.Indisponivel, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                _db.Log("WARN", $"Login na SEAD retornou HTTP {(int)response.StatusCode}.");

            if (response.StatusCode == HttpStatusCode.Unauthorized ||
                response.StatusCode == HttpStatusCode.Forbidden ||
                response.StatusCode == (HttpStatusCode)422)
            {
                throw new SeiException(SeiErrorCode.AcessoNegado);
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new SeiException(SeiErrorCode.Indisponivel);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SeiException(SeiErrorCode.Indisponivel);
            }

            var jsonBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var token = ExtractSeadToken(jsonBytes, _config.SeiUnidadeSigla, out _resolvedSeadUnitId, out var units);
            _cachedSeadUnits = units;
            return token;
        }
    }

    private string? _resolvedSeadUnitId;
    private List<SeiUnidadeItem> _cachedWsseiUnits = new();
    private List<SeiUnidadeItem> _cachedSeadUnits = new();

    public async Task<string?> ResolveUnitIdAsync(string? sigla, CancellationToken ct = default)
    {
        try
        {
            var units = await GetUserUnitsAsync(ct: ct).ConfigureAwait(false);
            return units.Find(unit => string.Equals(unit.Sigla, sigla, StringComparison.OrdinalIgnoreCase))?.Id
                ?? (ActiveApiSource == "SEAD" || units.Count == 0 ? _resolvedSeadUnitId : null)
                ?? (units.Count > 0 ? units[0].Id : null);
        }
        catch when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<List<SeiUnidadeItem>> GetUserUnitsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var auth = await AuthenticateAsync(forceRefresh, ct).ConfigureAwait(false);
        var units = auth.SourceApi == "SEAD" ? _cachedSeadUnits : _cachedWsseiUnits;
        if (units.Count > 0 || auth.SourceApi != _config.PrimaryApi)
            return new List<SeiUnidadeItem>(units);

        var fallback = OtherApi(auth.SourceApi);
        await GetApiSessionAsync(fallback, rejectedSession: null, ct).ConfigureAwait(false);
        return new List<SeiUnidadeItem>(fallback == "SEAD" ? _cachedSeadUnits : _cachedWsseiUnits);
    }

    public async Task<List<SeiOrgaoItem>> FetchOrgaosFromPortalAsync(CancellationToken ct = default)
    {
        try
        {
            var baseUri = new Uri(_config.SeiWsseiBaseUrl);
            var portalUrl = $"{baseUri.Scheme}://{baseUri.Authority}";
            using var resp = await _httpClient.GetAsync(portalUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new List<SeiOrgaoItem>(SeiOrgaoItem.DefaultOrgaos);

            var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var matches = System.Text.RegularExpressions.Regex.Matches(
                html,
                @"<option[^>]*value=[""']?(\d+)[""']?[^>]*>([^<]+)</option>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var parsed = new List<SeiOrgaoItem>();
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                var id = m.Groups[1].Value.Trim();
                var sigla = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(sigla))
                    parsed.Add(new SeiOrgaoItem(id, sigla));
            }

            return parsed.Count > 0 ? parsed : new List<SeiOrgaoItem>(SeiOrgaoItem.DefaultOrgaos);
        }
        catch
        {
            return new List<SeiOrgaoItem>(SeiOrgaoItem.DefaultOrgaos);
        }
    }

    private static string ExtractSeadToken(
        byte[] jsonBytes,
        string? targetSigla,
        out string? resolvedUnitId,
        out List<SeiUnidadeItem> units)
    {
        resolvedUnitId = null;
        units = new List<SeiUnidadeItem>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBytes);
        }
        catch (JsonException)
        {
            throw new SeiException(SeiErrorCode.RespostaInvalida);
        }

        using (doc)
        {
            var root = doc.RootElement;

            // Tenta extrair lista de unidades do usuário e IdUnidade correspondente à sigla
            if (root.TryGetProperty("Unidades", out var unidadesProp) && unidadesProp.ValueKind == JsonValueKind.Array)
            {
                string? firstId = null;
                foreach (var u in unidadesProp.EnumerateArray())
                {
                    string? id = u.TryGetProperty("IdUnidade", out var idP) ? idP.ToString()
                        : u.TryGetProperty("idUnidade", out var idP2) ? idP2.ToString()
                        : u.TryGetProperty("Id", out var idP3) ? idP3.ToString() : null;
                    string? s = u.TryGetProperty("Sigla", out var sP) ? sP.GetString()
                        : (u.TryGetProperty("sigla", out var sP2) ? sP2.GetString() : null);
                    string? desc = u.TryGetProperty("Descricao", out var dP) ? dP.GetString()
                        : (u.TryGetProperty("descricao", out var dP2) ? dP2.GetString() : "");

                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        units.Add(new SeiUnidadeItem(id, s?.Trim() ?? id, desc?.Trim() ?? ""));
                        firstId ??= id;
                        if (resolvedUnitId == null && !string.IsNullOrWhiteSpace(targetSigla) &&
                            string.Equals(s?.Trim(), targetSigla.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            resolvedUnitId = id;
                        }
                    }
                }
                resolvedUnitId ??= firstId;
            }

            if (string.IsNullOrWhiteSpace(resolvedUnitId) &&
                root.TryGetProperty("Login", out var loginProp) && loginProp.ValueKind == JsonValueKind.Object &&
                loginProp.TryGetProperty("IdUnidadeAtual", out var idAtualProp))
            {
                resolvedUnitId = idAtualProp.ToString();
            }

            if (root.TryGetProperty("Token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String)
            {
                var token = tokenProp.GetString();
                if (!string.IsNullOrWhiteSpace(token)) return token;
            }

            if (root.TryGetProperty("token", out var tokenProp2) && tokenProp2.ValueKind == JsonValueKind.String)
            {
                var token = tokenProp2.GetString();
                if (!string.IsNullOrWhiteSpace(token)) return token;
            }

            throw new SeiException(SeiErrorCode.RespostaInvalida);
        }
    }

    // =========================================================================
    // 2. Interceptor de Cabeçalhos e Renovação Automática no 401 ou 403
    // =========================================================================

    private async Task<HttpResponseMessage> SendWsseiWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        string unidade,
        CancellationToken ct)
    {
        var auth = await GetApiSessionAsync("WSSEI", rejectedSession: null, ct).ConfigureAwait(false);

        using var request = requestFactory();
        request.Headers.TryAddWithoutValidation("token", auth.Token);
        request.Headers.TryAddWithoutValidation("unidade", unidade);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SeiException && IsTransientOrDown(ex))
        {
            throw new SeiException(SeiErrorCode.Indisponivel, ex);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // O WSSEI pode responder 401 ou 403 quando o token expira.
            response.Dispose();

            // Token já renovado e ainda negado: é negação de acesso ao recurso. Renovar de novo faria um login por requisição.
            if (ReferenceEquals(auth, _confirmedWsseiSession))
                throw new SeiException(SeiErrorCode.AcessoNegado);

            var renewed = await GetApiSessionAsync("WSSEI", auth, ct).ConfigureAwait(false);
            if (renewed.SourceApi != "WSSEI")
                throw new SeiException(SeiErrorCode.Indisponivel);

            using var retryReq = requestFactory();
            retryReq.Headers.TryAddWithoutValidation("token", renewed.Token);
            retryReq.Headers.TryAddWithoutValidation("unidade", unidade);

            try
            {
                response = await _httpClient.SendAsync(retryReq, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SeiException && IsTransientOrDown(ex))
            {
                throw new SeiException(SeiErrorCode.Indisponivel, ex);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized ||
                response.StatusCode == HttpStatusCode.Forbidden ||
                response.StatusCode == (HttpStatusCode)422)
            {
                response.Dispose();
                _confirmedWsseiSession = renewed;
                throw new SeiException(SeiErrorCode.AcessoNegado);
            }
        }

        return response;
    }

    // =========================================================================
    // 3. Sanitização Preventiva contra o Bug do Solr (mod-wssei)
    // =========================================================================

    public static void ValidateWsseiResponse(JsonElement root, bool isSearch = false)
    {
        if (root.TryGetProperty("sucesso", out var sucessoProp))
        {
            bool sucesso = sucessoProp.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(sucessoProp.GetString(), out var b) && b,
                _ => true
            };

            if (!sucesso)
            {
                // DESCARTE INCONDICIONAL:
                // Jamais lê, armazena ou inspeciona os campos "mensagem" e "exception"
                if (isSearch)
                {
                    throw new SeiException(SeiErrorCode.FalhaPesquisa);
                }
                throw new SeiException(SeiErrorCode.AcessoNegado);
            }
        }
    }

    // =========================================================================
    // 4. Métodos Operacionais de Negócio com Fallback para SEAD
    // =========================================================================

    public async Task<ProcessListResult> SearchProcessesAsync(
        string unidade,
        int start = 0,
        int limit = 50,
        CancellationToken ct = default)
    {
        return await ExecuteWithFallbackAsync(
            async token => await SearchProcessesWsseiAsync(unidade, start, limit, token).ConfigureAwait(false),
            async token => await SearchProcessesSeadAsync(unidade, start, limit, token).ConfigureAwait(false),
            ct
        ).ConfigureAwait(false);
    }

    private async Task<ProcessListResult> SearchProcessesWsseiAsync(string unidade, int start, int limit, CancellationToken ct)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/processo/pesquisar?palavrasChave=&start={start}&limit={limit}";

        using var response = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), unidade, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return new ProcessListResult(0, new List<SeiProcessItem>());

        if ((int)response.StatusCode >= 500)
            throw new SeiException(SeiErrorCode.Indisponivel);

        if (!response.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new SeiException(SeiErrorCode.RespostaInvalida);
        }

        using (doc)
        {
            var root = doc.RootElement;
            ValidateWsseiResponse(root, isSearch: true);

            int total = 0;
            if (root.TryGetProperty("total", out var totalProp) && ReadInt32(totalProp) is int tVal)
            {
                total = tVal;
            }

            var items = new List<SeiProcessItem>();
            if (root.TryGetProperty("data", out var dataProp))
            {
                if (dataProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in dataProp.EnumerateArray())
                    {
                        var parsed = ParseWsseiProcessItem(elem);
                        if (parsed != null) items.Add(parsed);
                    }
                }
            }

            return new ProcessListResult(total > 0 ? total : items.Count, items);
        }
    }

    private static SeiProcessItem? ParseWsseiProcessItem(JsonElement elem)
    {
        string id = "";
        id = ReadText(elem, "idProcedimento") ?? ReadText(elem, "id") ?? "";

        string protocolo = "";
        if (elem.TryGetProperty("protocoloFormatadoProcedimento", out var pProt)) protocolo = pProt.GetString() ?? "";
        else if (elem.TryGetProperty("protocoloFormatado", out var pProt2)) protocolo = pProt2.GetString() ?? "";
        else if (elem.TryGetProperty("atributos", out var aProp) && aProp.TryGetProperty("numero", out var anProp)) protocolo = anProp.GetString() ?? "";

        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(protocolo))
            return null;

        string? desc = null;
        if (elem.TryGetProperty("descricao", out var dProp)) desc = dProp.GetString();
        else if (elem.TryGetProperty("especificacao", out var eProp)) desc = eProp.GetString();
        else if (elem.TryGetProperty("atributos", out var aProp) && aProp.TryGetProperty("descricao", out var adProp)) desc = adProp.GetString();

        string? tipo = null;
        if (elem.TryGetProperty("tipoProcesso", out var tProp)) tipo = tProp.GetString();
        else if (elem.TryGetProperty("atributos", out var aProp) && aProp.TryGetProperty("tipoProcesso", out var atProp)) tipo = atProp.GetString();

        string? sigla = null;
        if (elem.TryGetProperty("unidade", out var uProp))
        {
            if (uProp.ValueKind == JsonValueKind.Object && uProp.TryGetProperty("sigla", out var sProp)) sigla = sProp.GetString();
            else if (uProp.ValueKind == JsonValueKind.String) sigla = uProp.GetString();
        }
        else if (elem.TryGetProperty("atributos", out var aProp) && aProp.TryGetProperty("unidade", out var auProp) && auProp.TryGetProperty("sigla", out var asProp))
        {
            sigla = asProp.GetString();
        }

        int? nivel = null;
        if (elem.TryGetProperty("status", out var stProp) && stProp.TryGetProperty("nivelAcessoGlobal", out var nProp))
        {
            nivel = ReadInt32(nProp);
        }

        var unidadesAbertas = ReadOpenUnits(elem);

        return new SeiProcessItem(id, protocolo, desc, tipo, sigla, nivel, unidadesAbertas);
    }

    private async Task<ProcessListResult> SearchProcessesSeadAsync(string unidade, int start, int limit, CancellationToken ct)
    {
        var baseUrl = _config.SeiSeadBaseUrl.TrimEnd('/');
        int quantidade = Math.Clamp(limit, 1, 20);
        int pagina = (start / quantidade) + 1;
        var url = $"{baseUrl}/v1/unidades/{unidade}/procedimentos?pagina={pagina}&quantidade={quantidade}&sinal_ultimo_andamento=S";

        HttpResponseMessage response = await SendSeadWithRetryAsync(url, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            response = await SendSeadWithRetryAsync($"{baseUrl}/v1/unidades/{unidade}/procedimentos/consulta", ct).ConfigureAwait(false);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)422)
                throw new SeiException(SeiErrorCode.AcessoNegado);

            if (!response.IsSuccessStatusCode)
                throw new SeiException(SeiErrorCode.Indisponivel);

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;

            var items = new List<SeiProcessItem>();
            JsonElement arr = default;
            if (root.ValueKind == JsonValueKind.Array) arr = root;
            else if (root.TryGetProperty("Procedimentos", out var pArr) && pArr.ValueKind == JsonValueKind.Array) arr = pArr;
            else if (root.TryGetProperty("Itens", out var iArr) && iArr.ValueKind == JsonValueKind.Array) arr = iArr;
            else if (root.TryGetProperty("procedimentos", out var pArr2) && pArr2.ValueKind == JsonValueKind.Array) arr = pArr2;

            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in arr.EnumerateArray())
                {
                    string id = elem.TryGetProperty("IdProcedimento", out var p1) ? p1.ToString() : "";
                    string prot = elem.TryGetProperty("ProcedimentoFormatado", out var p2) ? p2.GetString() ?? "" : "";
                    string? tipo = elem.TryGetProperty("TipoProcedimento", out var tp) && tp.ValueKind == JsonValueKind.Object && tp.TryGetProperty("Nome", out var tn) ? tn.GetString() : null;
                    string? spec = elem.TryGetProperty("Especificacao", out var sp) ? sp.GetString() : null;

                    if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(prot))
                    {
                        items.Add(new SeiProcessItem(string.IsNullOrWhiteSpace(id) ? prot : id, prot, spec, tipo, _config.SeiUnidadeSigla, null, new List<string>()));
                    }
                }
            }

            int total = items.Count;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("Info", out var infoProp) && infoProp.ValueKind == JsonValueKind.Object &&
                infoProp.TryGetProperty("TotalItens", out var tiProp) && ReadInt32(tiProp) is int tiVal)
            {
                total = tiVal;
            }

            return new ProcessListResult(total, items);
        }
    }

    /// <summary>
    /// Acompanhamento Especial da unidade (<c>acompanhamentoespecial/listar</c>, com grupo) somado ao do usuário
    /// (<c>processo/listar/meus/acompanhamentos</c>). Basta uma das duas responder. A SEAD não tem equivalente.
    /// </summary>
    public async Task<List<SeiAcompanhamentoItem>> ListAcompanhamentosAsync(string unidade, CancellationToken ct = default)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var porNumero = new Dictionary<string, SeiAcompanhamentoItem>(StringComparer.Ordinal);
        SeiException? falha = null;

        // 1. Do usuário: traz o processo completo (id, tipo, descrição), sem grupo.
        try
        {
            foreach (var item in await ListWsseiPagesAsync($"{baseUrl}/processo/listar/meus/acompanhamentos", unidade, ct).ConfigureAwait(false))
            {
                if (ParseListedProcess(item) is { } process && process.ProtocoloFormatado.Length > 0)
                    porNumero[process.ProtocoloFormatado] = new SeiAcompanhamentoItem(process, null, null);
            }
        }
        catch (SeiException ex) when (ex.ErrorCode != SeiErrorCode.NaoConfigurado)
        {
            falha = ex;
            _db.Log("WARN", $"Acompanhamento Especial do usuário indisponível: {ex.SafeErrorCode}");
        }

        // 2. Da unidade (o que a tela do SEI mostra): número, tipo e grupo; o id pode faltar.
        List<JsonElement> daUnidade;
        try
        {
            daUnidade = await ListWsseiPagesAsync($"{baseUrl}/acompanhamentoespecial/listar", unidade, ct).ConfigureAwait(false);
        }
        catch (SeiException ex) when (ex.ErrorCode != SeiErrorCode.NaoConfigurado)
        {
            _db.Log("WARN", $"Acompanhamento Especial da unidade indisponível: {ex.SafeErrorCode}");
            if (falha != null) throw;
            return porNumero.Values.ToList();
        }

        foreach (var item in daUnidade)
        {
            var numero = ReadText(item, "protocoloFormatado");
            if (string.IsNullOrWhiteSpace(numero)) continue;
            var grupoId = ReadText(item, "idGrupoAcompanhamento");
            var grupoNome = ReadText(item, "nomeGrupoAcompanhamento");
            var observacao = ReadText(item, "observacao");

            if (porNumero.TryGetValue(numero, out var existente))
            {
                porNumero[numero] = existente with { GrupoId = grupoId, GrupoNome = grupoNome, Observacao = observacao };
                continue;
            }

            // O WSSEI devolve idProtocolo vazio nesta listagem: aí o id vem da pesquisa pelo número.
            var id = ReadText(item, "idProtocolo");
            if (string.IsNullOrWhiteSpace(id)) id = await FindProcessIdByNumberAsync(numero, unidade, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(id)) continue;
            var process = new SeiProcessItem(id, numero, null, ReadText(item, "nomeTipoProcedimento"), null, null, new List<string>());
            porNumero[numero] = new SeiAcompanhamentoItem(process, grupoId, grupoNome, observacao);
        }
        return porNumero.Values.ToList();
    }

    private readonly Dictionary<string, string> _idPorNumero = new(StringComparer.Ordinal);

    /// <summary>
    /// Id interno a partir do número: cache local, depois a pesquisa do SEI com o número exato.
    /// Null quando a conta não enxerga o processo.
    /// </summary>
    private async Task<string?> FindProcessIdByNumberAsync(string numero, string unidade, CancellationToken ct)
    {
        if (_idPorNumero.TryGetValue(numero, out var known)) return known;
        var cached = _db.ListMonitoredProcesses().FirstOrDefault(p => p.ProtocoloFormatado == numero);
        if (cached != null) return _idPorNumero[numero] = cached.Id;

        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/processo/pesquisar?palavrasChave={Uri.EscapeDataString(numero)}&start=0&limit=50";
        try
        {
            using var response = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), unidade, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            ValidateWsseiResponse(doc.RootElement, isSearch: true);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            // A pesquisa devolve também documentos que citam o número: só vale o processo com o número exato.
            var match = data.EnumerateArray().Select(ParseWsseiProcessItem)
                .FirstOrDefault(p => p != null && p.ProtocoloFormatado == numero && !string.IsNullOrWhiteSpace(p.IdProcedimento));
            return match == null ? null : _idPorNumero[numero] = match.IdProcedimento;
        }
        catch (Exception ex) when (ex is SeiException or JsonException or InvalidOperationException)
        {
            _db.Log("WARN", $"Não foi possível localizar o processo {numero} do Acompanhamento Especial.");
            return null;
        }
    }

    /// <summary>
    /// Caixa da unidade (Controle de Processos do SEI): processos abertos na unidade, recebidos (R) e gerados (G).
    /// Só WSSEI: a pesquisa (<c>processo/pesquisar</c>) enxerga o órgão inteiro e não serve como caixa.
    /// </summary>
    public async Task<List<SeiProcessItem>> ListInboxAsync(string unidade, CancellationToken ct = default)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var result = new Dictionary<string, SeiProcessItem>(StringComparer.Ordinal);
        foreach (var tipo in new[] { "R", "G" })
        {
            foreach (var item in await ListWsseiPagesAsync($"{baseUrl}/processo/listar?tipo={tipo}", unidade, ct).ConfigureAwait(false))
            {
                if (ParseListedProcess(item) is { } process)
                    result.TryAdd(process.IdProcedimento, process);
            }
        }
        return result.Values.ToList();
    }

    /// <summary>Ids dos processos da caixa atribuídos ao usuário logado (<c>processo/listar?apenasMeus=S</c>).</summary>
    public async Task<HashSet<string>> ListAssignedToMeAsync(string unidade, CancellationToken ct = default)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var items = await ListWsseiPagesAsync($"{baseUrl}/processo/listar?apenasMeus=S", unidade, ct).ConfigureAwait(false);
        return items.Select(ParseListedProcess).OfType<SeiProcessItem>().Select(p => p.IdProcedimento).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Usuários da unidade (<c>usuario/listar?unidade=</c>), por nome.</summary>
    public async Task<List<SeiUsuarioItem>> ListUnitUsersAsync(string unidade, CancellationToken ct = default)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');
        var items = await ListWsseiPagesAsync($"{baseUrl}/usuario/listar?unidade={Uri.EscapeDataString(unidade)}", unidade, ct).ConfigureAwait(false);
        return items
            .Select(i => new SeiUsuarioItem(ReadText(i, "id_usuario") ?? ReadText(i, "id") ?? "", ReadText(i, "sigla") ?? "", ReadText(i, "nome") ?? ""))
            .Where(u => u.Id.Length > 0)
            .DistinctBy(u => u.Id)
            .OrderBy(u => u.Exibicao, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Atribui o processo a um usuário da unidade (<c>POST processo/atribuir</c>).</summary>
    public async Task AssignProcessAsync(string numeroProcesso, string idUsuario, string unidade, CancellationToken ct = default)
    {
        var url = $"{_config.SeiWsseiBaseUrl.TrimEnd('/')}/processo/atribuir";
        using var response = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["numeroProcesso"] = numeroProcesso, ["usuario"] = idUsuario })
        }, unidade, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);
        if (!response.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        ValidateWsseiResponse(doc.RootElement); // nunca lê mensagem/exception
    }

    /// <summary>Item das listagens WSSEI de processos (<c>processo/listar*</c>): dados em <c>atributos</c>.</summary>
    private static SeiProcessItem? ParseListedProcess(JsonElement item)
    {
        var attrs = item.TryGetProperty("atributos", out var a) && a.ValueKind == JsonValueKind.Object ? a : item;
        var id = ReadText(attrs, "idProcedimento") ?? ReadText(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var numero = ReadText(attrs, "numero") ?? ReadText(attrs, "protocoloFormatado") ?? "";
        var sigla = attrs.TryGetProperty("unidade", out var u) && u.ValueKind == JsonValueKind.Object ? ReadText(u, "sigla") : null;
        // Caixa do SEI: preto = visualizado na unidade, vermelho = não visualizado (processoAcessadoUnidade).
        bool? visualizado = attrs.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object &&
                            (ReadText(st, "processoAcessadoUnidade") ?? ReadText(st, "processoAcessadoUsuario")) is { } acessado
            ? acessado == "S"
            : null;
        return new SeiProcessItem(id, numero, ReadText(attrs, "descricao"), ReadText(attrs, "tipoProcesso"), sigla, null, new List<string>(), visualizado);
    }

    /// <summary>Lê todas as páginas de uma listagem WSSEI (<c>start</c> = número da página, 100 por página).</summary>
    private async Task<List<JsonElement>> ListWsseiPagesAsync(string url, string unidade, CancellationToken ct)
    {
        const int pageSize = 100;
        var items = new List<JsonElement>();
        for (int page = 0; page < 100; page++)
        {
            var pageUrl = $"{url}{(url.Contains('?') ? '&' : '?')}start={page}&limit={pageSize}";
            using var response = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, pageUrl), unidade, ct).ConfigureAwait(false);
            // Diagnóstico seguro: só caminho e status, nunca o corpo (pode trazer segredo do Solr).
            var endpoint = new Uri(url).AbsolutePath;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or (HttpStatusCode)422)
            {
                _db.Log("WARN", $"WSSEI {endpoint} respondeu HTTP {(int)response.StatusCode}.");
                throw new SeiException(SeiErrorCode.AcessoNegado);
            }
            if (!response.IsSuccessStatusCode)
            {
                _db.Log("WARN", $"WSSEI {endpoint} respondeu HTTP {(int)response.StatusCode}.");
                throw new SeiException(SeiErrorCode.Indisponivel);
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            }
            catch (JsonException)
            {
                throw new SeiException(SeiErrorCode.RespostaInvalida);
            }

            using (doc)
            {
                try
                {
                    ValidateWsseiResponse(doc.RootElement, isSearch: false);
                }
                catch (SeiException)
                {
                    _db.Log("WARN", $"WSSEI {endpoint} respondeu HTTP 200 com sucesso=false.");
                    throw;
                }
                // Sem resultado, o WSSEI omite "data".
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    break;

                int count = 0;
                foreach (var item in data.EnumerateArray())
                {
                    items.Add(item.Clone());
                    count++;
                }

                int? total = doc.RootElement.TryGetProperty("total", out var t) ? ReadInt32(t) : null;
                if (count < pageSize || (total is int max && items.Count >= max))
                    break;
            }
        }
        return items;
    }

    private static string? ReadText(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString()
            : null;

    public Task<LightProcessSummary> GetLightSummaryAsync(
        string idProcedimento,
        string unidade,
        CancellationToken ct = default) => GetLightSummaryAsync(idProcedimento, unidade, null, ct);

    public Task<LightProcessSummary> GetLightSummaryAsync(
        string idProcedimento,
        string unidade,
        string? protocolo,
        CancellationToken ct)
    {
        return ExecuteWithFallbackAsync(
            async token => await GetLightSummaryWsseiAsync(idProcedimento, unidade, token).ConfigureAwait(false),
            async token => await GetLightSummarySeadAsync(idProcedimento, unidade, ResolveSeadProtocol(idProcedimento, protocolo), token).ConfigureAwait(false),
            ct
        );
    }

    private async Task<LightProcessSummary> GetLightSummaryWsseiAsync(string idProcedimento, string unidade, CancellationToken ct)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');

        // 1. Total de documentos com limit=1
        var docsUrl = $"{baseUrl}/documento/listar/{idProcedimento}?start=0&limit=1";
        int totalDocumentos = 0;
        using (var responseDocs = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, docsUrl), unidade, ct).ConfigureAwait(false))
        {
            if (responseDocs.StatusCode == HttpStatusCode.Unauthorized || responseDocs.StatusCode == HttpStatusCode.Forbidden || responseDocs.StatusCode == (HttpStatusCode)422)
                throw new SeiException(SeiErrorCode.AcessoNegado);

            if ((int)responseDocs.StatusCode >= 500 || !responseDocs.IsSuccessStatusCode)
                throw new SeiException(SeiErrorCode.Indisponivel);

            var bytes = await responseDocs.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            ValidateWsseiResponse(doc.RootElement, isSearch: false);
            if (doc.RootElement.TryGetProperty("total", out var totalProp) && ReadInt32(totalProp) is int tVal)
            {
                totalDocumentos = tVal;
            }
        }

        // 2. Último andamento com limit=1
        var ativUrl = $"{baseUrl}/atividade/listar?procedimento={idProcedimento}&start=0&limit=1";
        string? ultData = null;
        string? ultDesc = null;
        string? ultUser = null;

        using (var responseAtiv = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, ativUrl), unidade, ct).ConfigureAwait(false))
        {
            if (responseAtiv.StatusCode == HttpStatusCode.Unauthorized || responseAtiv.StatusCode == HttpStatusCode.Forbidden || responseAtiv.StatusCode == (HttpStatusCode)422)
                throw new SeiException(SeiErrorCode.AcessoNegado);

            if ((int)responseAtiv.StatusCode >= 500 || !responseAtiv.IsSuccessStatusCode)
                throw new SeiException(SeiErrorCode.Indisponivel);

            var bytes = await responseAtiv.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            ValidateWsseiResponse(doc.RootElement, isSearch: false);
            if (doc.RootElement.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataProp.EnumerateArray())
                {
                    var activity = ParseWsseiActivity(item);
                    ultData = $"{activity.Data} {activity.Hora}".Trim();
                    ultDesc = activity.Descricao;
                    ultUser = activity.Usuario;
                    break;
                }
            }
        }

        var cachedProc = _db.GetMonitoredProcess(idProcedimento);
        string protocoloFormatado = cachedProc?.ProtocoloFormatado ?? idProcedimento;

        return new LightProcessSummary(
            idProcedimento,
            totalDocumentos,
            ultData,
            ultDesc,
            ultUser,
            protocoloFormatado
        );
    }

    private async Task<LightProcessSummary> GetLightSummarySeadAsync(string idProcedimento, string unidade, string protocolo, CancellationToken ct)
    {
        var baseUrl = _config.SeiSeadBaseUrl.TrimEnd('/');
        var queryProtocol = Uri.EscapeDataString(protocolo);

        // Consulta de documentos na SEAD
        var docsUrl = $"{baseUrl}/v1/unidades/{unidade}/procedimentos/documentos?protocolo_procedimento={queryProtocol}&pagina=1&quantidade=10";

        int totalDocs = 0;
        using var respDocs = await SendSeadWithRetryAsync(docsUrl, ct).ConfigureAwait(false);
        if (respDocs.StatusCode == HttpStatusCode.Unauthorized || respDocs.StatusCode == HttpStatusCode.Forbidden || respDocs.StatusCode == (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);
        if (!respDocs.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);

        var bytesDocs = await respDocs.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(bytesDocs))
        {
            if (doc.RootElement.TryGetProperty("Info", out var infoProp) && infoProp.ValueKind == JsonValueKind.Object &&
                infoProp.TryGetProperty("TotalItens", out var totProp) && ReadInt32(totProp) is int tVal)
            {
                totalDocs = tVal;
            }
            else if (doc.RootElement.TryGetProperty("Documentos", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
            {
                totalDocs = dArr.GetArrayLength();
            }
        }

        // Consulta de andamentos na SEAD
        var ativUrl = $"{baseUrl}/v1/unidades/{unidade}/procedimentos/andamentos?protocolo_procedimento={queryProtocol}&pagina=1&quantidade=10";

        string? ultData = null;
        string? ultDesc = null;
        using var respAtiv = await SendSeadWithRetryAsync(ativUrl, ct).ConfigureAwait(false);
        if (respAtiv.StatusCode == HttpStatusCode.Unauthorized || respAtiv.StatusCode == HttpStatusCode.Forbidden || respAtiv.StatusCode == (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);
        if (!respAtiv.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);

        var bytesAtiv = await respAtiv.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(bytesAtiv))
        {
            if (doc.RootElement.TryGetProperty("Andamentos", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in aArr.EnumerateArray())
                {
                    ultData = item.TryGetProperty("DataHora", out var dhP) ? dhP.GetString() : null;
                    ultDesc = item.TryGetProperty("Descricao", out var descP) ? descP.GetString() : null;
                    break;
                }
            }
        }

        return new LightProcessSummary(idProcedimento, totalDocs, ultData, ultDesc, null, protocolo);
    }

    public Task<ProcessDetail> GetProcessDetailsAsync(
        string idProcedimento,
        string unidade,
        CancellationToken ct = default) => GetProcessDetailsAsync(idProcedimento, unidade, null, ct);

    public Task<ProcessDetail> GetProcessDetailsAsync(
        string idProcedimento,
        string unidade,
        string? protocolo,
        CancellationToken ct)
    {
        return ExecuteWithFallbackAsync(
            async token => await GetProcessDetailsWsseiAsync(idProcedimento, unidade, token).ConfigureAwait(false),
            async token => await GetProcessDetailsSeadAsync(idProcedimento, unidade, ResolveSeadProtocol(idProcedimento, protocolo), token).ConfigureAwait(false),
            ct
        );
    }

    private async Task<ProcessDetail> GetProcessDetailsWsseiAsync(string idProcedimento, string unidade, CancellationToken ct)
    {
        var baseUrl = _config.SeiWsseiBaseUrl.TrimEnd('/');

        // 1. Metadados do processo
        var procUrl = $"{baseUrl}/processo/{idProcedimento}";
        string protocolo = idProcedimento;
        string? desc = null;
        string? tipo = null;
        string? sigla = null;
        int nivelAcesso = 0;
        var unidadesAbertas = new List<string>();

        using (var respProc = await SendWsseiWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, procUrl), unidade, ct).ConfigureAwait(false))
        {
            if (respProc.StatusCode == HttpStatusCode.Unauthorized || respProc.StatusCode == HttpStatusCode.Forbidden || respProc.StatusCode == (HttpStatusCode)422)
                throw new SeiException(SeiErrorCode.AcessoNegado);

            if ((int)respProc.StatusCode >= 500 || !respProc.IsSuccessStatusCode)
                throw new SeiException(SeiErrorCode.Indisponivel);

            var bytes = await respProc.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(bytes);
                ValidateWsseiResponse(doc.RootElement, isSearch: false);
                var root = doc.RootElement;
                var target = root.TryGetProperty("data", out var dProp) && dProp.ValueKind == JsonValueKind.Object ? dProp : root;
                // WSSEI devolve os campos do processo em data.atributos.
                if (target.TryGetProperty("atributos", out var attrProp) && attrProp.ValueKind == JsonValueKind.Object) target = attrProp;

                if (target.TryGetProperty("protocoloFormatado", out var pP)) protocolo = pP.GetString() ?? protocolo;
                else if (target.TryGetProperty("protocoloFormatadoProcedimento", out var pP2)) protocolo = pP2.GetString() ?? protocolo;
                else if (target.TryGetProperty("numero", out var pP3)) protocolo = pP3.GetString() ?? protocolo;

                if (target.TryGetProperty("descricao", out var dP)) desc = dP.GetString();
                if (target.TryGetProperty("tipoProcesso", out var tP)) tipo = tP.GetString();

                if (target.TryGetProperty("unidade", out var uP) && uP.TryGetProperty("sigla", out var sP)) sigla = sP.GetString();
                if (target.TryGetProperty("status", out var stP) && stP.ValueKind == JsonValueKind.Object &&
                    stP.TryGetProperty("nivelAcessoGlobal", out var nP) && ReadInt32(nP) is int nVal)
                    nivelAcesso = nVal;

                unidadesAbertas = ReadOpenUnits(target);
        }

        // 2. Documentos e 3. andamentos: todas as páginas (processo pode ter mais de 100 de cada).
        var documentos = (await ListWsseiPagesAsync($"{baseUrl}/documento/listar/{idProcedimento}", unidade, ct).ConfigureAwait(false))
            .Select(ParseWsseiDocument).ToList();
        var atividades = (await ListWsseiPagesAsync($"{baseUrl}/atividade/listar?procedimento={idProcedimento}", unidade, ct).ConfigureAwait(false))
            .Select(ParseWsseiActivity).ToList();
        atividades = SeiActivityItem.NewestFirst(atividades); // o WSSEI não garante a ordem

        return new ProcessDetail(
            idProcedimento,
            protocolo,
            desc,
            tipo,
            sigla,
            nivelAcesso,
            unidadesAbertas,
            documentos,
            atividades
        );
    }

    /// <summary>
    /// Siglas de <c>dadosAbertura</c>: <c>lista[].sigla</c>; senão <c>unidades[]</c> (texto, sigla ou nome).
    /// </summary>
    private static List<string> ReadOpenUnits(JsonElement elem)
    {
        var result = new List<string>();
        if (!elem.TryGetProperty("dadosAbertura", out var da) || da.ValueKind != JsonValueKind.Object) return result;
        foreach (var key in new[] { "lista", "unidades" })
        {
            if (!da.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var u in arr.EnumerateArray())
            {
                var sigla = u.ValueKind == JsonValueKind.String ? u.GetString()
                    : u.ValueKind == JsonValueKind.Object ? ReadText(u, "sigla") ?? ReadText(u, "nome") : null;
                if (!string.IsNullOrWhiteSpace(sigla)) result.Add(sigla.Trim());
            }
            if (result.Count > 0) break;
        }
        return result;
    }

    private static SeiDocumentItem ParseWsseiDocument(JsonElement listed)
    {
        // documento/listar traz os campos em atributos; o id fica fora.
        var item = listed.TryGetProperty("atributos", out var attrs) && attrs.ValueKind == JsonValueKind.Object ? attrs : listed;
        string docId = ReadText(listed, "id") ?? "";
        if (string.IsNullOrEmpty(docId)) docId = ReadText(item, "idProtocolo") ?? "";

        string docProt = item.TryGetProperty("protocoloFormatado", out var dPr) ? dPr.GetString() ?? "" : "";
        string nomeComp = item.TryGetProperty("nomeComposto", out var ncP) ? ncP.GetString() ?? "" : "";
        string docTipo = item.TryGetProperty("tipo", out var dtP) ? dtP.GetString() ?? "" : "";
        string mime = item.TryGetProperty("mimeType", out var mP) ? mP.GetString() ?? "" : "";
        string tipoDoc = item.TryGetProperty("tipoDocumento", out var tdP) ? tdP.GetString() ?? "" : "";
        string? idUnidade = ReadText(item, "idUnidade");

        bool podeVisualizar = true;
        bool cancelado = false;
        bool sigiloso = false;

        if (item.TryGetProperty("status", out var sProp))
        {
            if (sProp.TryGetProperty("podeVisualizarDocumento", out var pvP))
                podeVisualizar = pvP.GetString()?.Equals("S", StringComparison.OrdinalIgnoreCase) == true;
            if (sProp.TryGetProperty("documentoCancelado", out var dcP))
                cancelado = dcP.GetString()?.Equals("S", StringComparison.OrdinalIgnoreCase) == true;
            if (sProp.TryGetProperty("documentoSigiloso", out var dsP))
                sigiloso = dsP.GetString()?.Equals("S", StringComparison.OrdinalIgnoreCase) == true;
        }

        string? dataInc = null;
        if (item.TryGetProperty("anexo", out var anProp) && anProp.TryGetProperty("dataInclusao", out var diP))
            dataInc = diP.GetString();

        return new SeiDocumentItem(
            docId, docProt, nomeComp, docTipo, mime, tipoDoc, idUnidade,
            podeVisualizar, cancelado, sigiloso, dataInc
        );
    }

    private static SeiActivityItem ParseWsseiActivity(JsonElement item)
    {
        var attributes = item.TryGetProperty("atributos", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested : item;
        var id = item.TryGetProperty("id", out var idValue) && idValue.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? idValue.ToString() : "";
        var unit = attributes.TryGetProperty("unidade", out var unitValue) && unitValue.ValueKind == JsonValueKind.Object
            ? ReadString(unitValue, "sigla") : ReadString(attributes, "unidade");

        return new SeiActivityItem(
            id,
            ReadString(attributes, "data") ?? "",
            ReadString(attributes, "hora") ?? "",
            ReadString(attributes, "informacao") ?? ReadString(attributes, "descricao") ?? "",
            unit,
            ReadString(attributes, "usuario"));

        static string? ReadString(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private async Task<ProcessDetail> GetProcessDetailsSeadAsync(string idProcedimento, string unidade, string protocolo, CancellationToken ct)
    {
        var baseUrl = _config.SeiSeadBaseUrl.TrimEnd('/');
        var queryProtocol = Uri.EscapeDataString(protocolo);

        // Consulta de documentos
        var docsUrl = $"{baseUrl}/v1/unidades/{unidade}/procedimentos/documentos?protocolo_procedimento={queryProtocol}&pagina=1&quantidade=10";
        var documentos = new List<SeiDocumentItem>();
        using var respDocs = await SendSeadWithRetryAsync(docsUrl, ct).ConfigureAwait(false);
        if (respDocs.StatusCode == HttpStatusCode.Unauthorized || respDocs.StatusCode == HttpStatusCode.Forbidden || respDocs.StatusCode == (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);
        if (!respDocs.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);

        var bytesDocs = await respDocs.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(bytesDocs))
        {
            if (doc.RootElement.TryGetProperty("Documentos", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dArr.EnumerateArray())
                {
                    string docId = item.TryGetProperty("IdDocumento", out var idProp) ? idProp.GetString() ?? "" : "";
                    string docProt = item.TryGetProperty("DocumentoFormatado", out var protProp) ? protProp.GetString() ?? "" : "";
                    string serieNome = item.TryGetProperty("Serie", out var sProp) && sProp.TryGetProperty("Nome", out var snProp) ? snProp.GetString() ?? "" : "";
                    string numero = item.TryGetProperty("Numero", out var numProp) ? numProp.GetString() ?? "" : "";

                    documentos.Add(new SeiDocumentItem(
                        docId, docProt, $"{serieNome} {numero}".Trim(), serieNome, "application/octet-stream", "SEAD", null,
                        true, false, false, null
                    ));
                }
            }
        }

        // Consulta de andamentos
        var ativUrl = $"{baseUrl}/v1/unidades/{unidade}/procedimentos/andamentos?protocolo_procedimento={queryProtocol}&pagina=1&quantidade=10";

        var atividades = new List<SeiActivityItem>();
        using var respAtiv = await SendSeadWithRetryAsync(ativUrl, ct).ConfigureAwait(false);
        if (respAtiv.StatusCode == HttpStatusCode.Unauthorized || respAtiv.StatusCode == HttpStatusCode.Forbidden || respAtiv.StatusCode == (HttpStatusCode)422)
            throw new SeiException(SeiErrorCode.AcessoNegado);
        if (!respAtiv.IsSuccessStatusCode)
            throw new SeiException(SeiErrorCode.Indisponivel);

        var bytesAtiv = await respAtiv.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(bytesAtiv))
        {
            if (doc.RootElement.TryGetProperty("Andamentos", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var item in aArr.EnumerateArray())
                {
                    idx++;
                    string dh = item.TryGetProperty("DataHora", out var dhProp) ? dhProp.GetString() ?? "" : "";
                    string desc = item.TryGetProperty("Descricao", out var descProp) ? descProp.GetString() ?? "" : "";
                    string? uSigla = item.TryGetProperty("Unidade", out var uProp) && uProp.TryGetProperty("Sigla", out var sProp) ? sProp.GetString() : null;

                    string datePart = dh;
                    string timePart = "";
                    var parts = dh.Split(' ', 2);
                    if (parts.Length == 2)
                    {
                        datePart = parts[0];
                        timePart = parts[1];
                    }

                    atividades.Add(new SeiActivityItem(idx.ToString(), datePart, timePart, desc, uSigla, null));
                }
            }
        }

        return new ProcessDetail(
            idProcedimento,
            protocolo,
            null,
            null,
            null,
            2, // Sigiloso por padrão na SEAD per APIS-SEI.md
            new List<string>(),
            documentos,
            atividades
        );
    }

    private string ResolveSeadProtocol(string idProcedimento, string? protocolo)
    {
        if (string.IsNullOrWhiteSpace(protocolo))
            protocolo = _db.GetMonitoredProcess(idProcedimento)?.ProtocoloFormatado;

        return string.IsNullOrWhiteSpace(protocolo) ? idProcedimento : protocolo;
    }

    private async Task<HttpResponseMessage> SendSeadWithRetryAsync(string url, CancellationToken ct)
    {
        var session = await GetApiSessionAsync("SEAD", rejectedSession: null, ct).ConfigureAwait(false);
        var response = await SendAsync(session).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            return response;

        response.Dispose();
        var renewed = await GetApiSessionAsync("SEAD", session, ct).ConfigureAwait(false);
        if (renewed.SourceApi != "SEAD")
            throw new SeiException(SeiErrorCode.Indisponivel);
        return await SendAsync(renewed).ConfigureAwait(false);

        async Task<HttpResponseMessage> SendAsync(SeiAuthResult auth)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("token", auth.Token);
            return await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
    }

    private async Task<SeiAuthResult> GetApiSessionAsync(string api, SeiAuthResult? rejectedSession, CancellationToken ct)
    {
        await _authLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = api == "SEAD" ? _seadSession : _wsseiSession;
            if (session != null && !ReferenceEquals(session, rejectedSession))
                return session;

            if (api == "SEAD")
                _seadSession = null;
            else
                _wsseiSession = null;

            if (rejectedSession != null && ReferenceEquals(_session, rejectedSession))
            {
                _session = null;
                return await AuthenticateInternalAsync(api, ct).ConfigureAwait(false);
            }

            return await LoginToApiAsync(api, ct).ConfigureAwait(false);
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<T> ExecuteWithFallbackAsync<T>(
        Func<CancellationToken, Task<T>> wsseiAction,
        Func<CancellationToken, Task<T>> seadAction,
        CancellationToken ct)
    {
        var auth = await AuthenticateAsync(forceRenew: false, ct).ConfigureAwait(false);
        var useSeadFirst = auth.SourceApi == "SEAD";
        var primaryAction = useSeadFirst ? seadAction : wsseiAction;
        var fallbackAction = useSeadFirst ? wsseiAction : seadAction;
        try
        {
            return await primaryAction(ct).ConfigureAwait(false);
        }
        catch (Exception primaryError) when (!ct.IsCancellationRequested && IsTransientOrDown(primaryError))
        {
            var fallback = OtherApi(auth.SourceApi);
            _db.Log("WARN", $"Operação em {auth.SourceApi} falhou temporariamente. Tentando {fallback}.");
            try
            {
                return await fallbackAction(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _db.Log("ERROR", $"Falha também na operação em {fallback}.");
            }

            throw;
        }
    }

    private static int? ReadInt32(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) => text,
        _ => null
    };

    private static string OtherApi(string api) => api == "SEAD" ? "WSSEI" : "SEAD";

    private static bool CanFallbackOnLogin(Exception ex) => IsTransientOrDown(ex) ||
        ex is SeiException { ErrorCode: SeiErrorCode.AcessoNegado or SeiErrorCode.RespostaInvalida };

    private static bool IsTransientOrDown(Exception ex) =>
        ex is HttpRequestException ||
        ex is TaskCanceledException ||
        ex is TimeoutException ||
        (ex is SeiException se && se.ErrorCode == SeiErrorCode.Indisponivel);

    private (string user, string pass) GetCredentials()
    {
        if (_explicitCredentials.HasValue && !string.IsNullOrWhiteSpace(_explicitCredentials.Value.user))
        {
            return _explicitCredentials.Value;
        }

        string user = _config.SeiWsseiUsuario;
        var (defaultUser, defaultPassword) = CredentialStore.LoadCredential();
        if (string.IsNullOrWhiteSpace(user))
            return (defaultUser ?? "", defaultPassword ?? "");

        // A tela de configurações salva a senha atual na entrada padrão.
        if (string.Equals(user, defaultUser, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(defaultPassword))
            return (user, defaultPassword);

        var (scopedUser, scopedPassword) = CredentialStore.LoadCredential(CredentialStore.BuildTarget(user));
        return (user, string.Equals(user, scopedUser, StringComparison.OrdinalIgnoreCase) ? scopedPassword ?? "" : "");
    }

    public void Dispose()
    {
        _authLock.Dispose();
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
