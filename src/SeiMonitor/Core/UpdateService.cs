using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SeiMonitor.Core;

internal sealed record UpdatePackage(Version Version, string Sha256, long Size);

internal sealed class UpdateService(HttpClient httpClient)
{
    private const string ReleaseApi = "https://api.github.com/repos/sergiobaiao/sei-monitor/releases/latest";
    private const string ReleaseDownloads = "https://github.com/sergiobaiao/sei-monitor/releases/download";
    private const string InstallerName = "SEI-Monitor-Setup-win-x64.exe";
    private const long MaxInstallerSize = 256 * 1024 * 1024;

    /// <summary>
    /// Instalação via MSI (Arquivos de Programas) é gerenciada pela TI: o auto-update por usuário
    /// criaria uma segunda cópia em %LOCALAPPDATA%, então fica desligado.
    /// </summary>
    public static bool IsManagedInstall(string baseDirectory, string programFiles) =>
        !string.IsNullOrEmpty(programFiles) &&
        Path.GetFullPath(baseDirectory).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFiles)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public async Task<UpdatePackage?> CheckAsync(Version installedVersion, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
        request.Headers.UserAgent.ParseAdd("SEI-Monitor");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var root = json.RootElement;
        string? tag = root.GetProperty("tag_name").GetString();
        if (tag == null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != $"v{version}")
            throw new InvalidDataException("A versão publicada no GitHub é inválida.");

        var current = new Version(installedVersion.Major, installedVersion.Minor, Math.Max(0, installedVersion.Build));
        if (version <= current)
            return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != InstallerName)
                continue;

            var digest = asset.GetProperty("digest").GetString();
            var size = asset.GetProperty("size").GetInt64();
            if (digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
                size > 0 && size <= MaxInstallerSize && Convert.FromHexString(digest[7..]).Length == 32)
                return new UpdatePackage(version, digest[7..], size);
        }

        throw new InvalidDataException("A release não contém um instalador verificável.");
    }

    public async Task<string> DownloadInstallerAsync(UpdatePackage update, CancellationToken ct = default)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"SEI-Monitor-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, InstallerName);
        var url = $"{ReleaseDownloads}/v{update.Version}/{InstallerName}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var cancellation = timeout.Token;

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Directory.CreateDirectory(directory);
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) != 0)
            {
                total += read;
                if (total > update.Size)
                    throw new InvalidDataException("O tamanho do instalador excede o publicado no GitHub.");

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            }

            if (total != update.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), update.Sha256,
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("O instalador diverge do arquivo publicado no GitHub.");

            return path;
        }
        catch
        {
            try
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Preserva o erro original do download.
            }
            throw;
        }
    }
}
