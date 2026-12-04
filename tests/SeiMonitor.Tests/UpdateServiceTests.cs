using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using SeiMonitor.Core;
using Xunit;

namespace SeiMonitor.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData(@"C:\Program Files\SEI Monitor\", true)]
    [InlineData(@"c:\program files\SEI Monitor", true)]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\SEI Monitor\", false)]
    [InlineData(@"C:\Program Files (x86)\SEI Monitor\", false)]
    [InlineData(@"C:\Program Files", false)]
    public void IsManagedInstall_OnlyUnderProgramFiles(string baseDir, bool expected) =>
        Assert.Equal(expected, UpdateService.IsManagedInstall(baseDir, @"C:\Program Files"));

    [Theory]
    [InlineData("1.1.1.0", true)]
    [InlineData("1.2.0.0", false)]
    [InlineData("1.3.0.0", false)]
    public async Task CheckAsync_OffersOnlyNewerStableVersion(string installed, bool expectedUpdate)
    {
        var handler = new MockHttpMessageHandler();
        var sha = new string('a', 64);
        handler.SetupResponse("/releases/latest", HttpStatusCode.OK, $$"""
            {"tag_name":"v1.2.0","assets":[{"name":"SEI-Monitor-Setup-win-x64.exe","digest":"sha256:{{sha}}","size":123}]}
            """);
        using var http = new HttpClient(handler);
        var updates = new UpdateService(http);

        var update = await updates.CheckAsync(Version.Parse(installed));

        Assert.Equal(expectedUpdate, update != null);
        if (update != null)
        {
            Assert.Equal(new Version(1, 2, 0), update.Version);
            Assert.Equal(sha, update.Sha256);
            Assert.Equal(123L, update.Size);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadInstallerAsync_RejectsMismatchedDigest(bool tampered)
    {
        byte[] payload = [1, 2, 3, 4];
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var handler = new MockHttpMessageHandler();
        handler.Setup(req => req.RequestUri?.AbsolutePath.EndsWith("/v1.2.0/SEI-Monitor-Setup-win-x64.exe") == true,
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(tampered ? [4, 3, 2, 1] : payload)
            });
        using var http = new HttpClient(handler);
        var service = new UpdateService(http);
        var update = new UpdatePackage(new Version(1, 2, 0), hash, payload.Length);
        if (tampered)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadInstallerAsync(update));
            return;
        }

        var path = await service.DownloadInstallerAsync(update);
        try
        {
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
    }
}
