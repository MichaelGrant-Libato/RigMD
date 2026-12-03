using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using RigMD.Api.Services;
using RigMD.Desktop;

namespace RigMD.Tests.Desktop;

public sealed class DesktopApiConnectionTests
{
    [Fact]
    public async Task WindowsPipeDeliversTheCertificateHashFromTheExpectedProcess()
    {
        var name = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var certificate = DesktopApiTransport.CreateCertificate(X509KeyStorageFlags.UserKeySet);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var received = DesktopApiConnection.ReadChildCertificateAsync(pipe, Environment.ProcessId, budget.Token);
        await DesktopApiTransport.PublishCertificateAsync(name, certificate, budget.Token);
        Assert.Equal(certificate.GetCertHash(HashAlgorithmName.SHA256), await received);
    }

    [Fact]
    public void BrowserCertificateMustMatchTheChildAndItsSecureEndpoint()
    {
        using var expected = DesktopApiTransport.CreateCertificate(X509KeyStorageFlags.UserKeySet);
        using var other = DesktopApiTransport.CreateCertificate(X509KeyStorageFlags.UserKeySet);
        var connection = new DesktopApiConnection(expected.GetCertHash(HashAlgorithmName.SHA256));
        var certificate = expected.ExportCertificatePem();

        Assert.True(connection.AllowsBrowserCertificate(DesktopApiTransport.Origin, certificate));
        Assert.True(connection.AllowsBrowserCertificate("wss://127.0.0.1:5274/hubs/telemetry", certificate));
        Assert.False(connection.AllowsBrowserCertificate(DesktopApiTransport.Origin, other.ExportCertificatePem()));
        Assert.False(connection.AllowsBrowserCertificate(DesktopApiTransport.Origin, "invalid"));
        Assert.False(connection.AllowsBrowserCertificate("http://127.0.0.1:5274", certificate));
        Assert.False(connection.AllowsBrowserCertificate("https://127.0.0.1:5273", certificate));
        Assert.False(connection.AllowsBrowserCertificate("https://localhost:5274", certificate));
    }

    [Fact]
    public async Task NativeHttpClientCanUseThePinnedKestrelCertificate()
    {
        using var certificate = DesktopApiTransport.CreateCertificate(X509KeyStorageFlags.UserKeySet);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = DesktopApiTransport.BindListener);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        await using var app = builder.Build();
        app.MapGet("/", () => "ready");
        await app.StartAsync();

        var connection = new DesktopApiConnection(certificate.GetCertHash(HashAlgorithmName.SHA256));
        using var client = connection.CreateClient(TimeSpan.FromSeconds(5));
        Assert.Equal("ready", await client.GetStringAsync(app.Urls.Single()));
    }

    [Theory]
    [InlineData(false, "/desktop-account-connect", true)]
    [InlineData(false, "/", false)]
    [InlineData(false, "/api/desktop/prepare-exit", false)]
    [InlineData(false, "/hubs/telemetry", false)]
    [InlineData(true, "/desktop-account-connect", false)]
    [InlineData(true, "/", true)]
    [InlineData(true, "/api/desktop/prepare-exit", true)]
    [InlineData(true, "/hubs/telemetry", true)]
    public void PlainHttpOnlyCarriesTheAccountCallback(bool isHttps, string path, bool allowed) =>
        Assert.Equal(allowed, DesktopApiTransport.AllowsRequest(isHttps, path));
}
