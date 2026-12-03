using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RigMD.Api.Services;

public static class DesktopApiTransport
{
    public const string PipeEnvironmentVariable = "RIGMD_DESKTOP_STARTUP_PIPE";
    public const int CallbackPort = 5273;
    public const int ApiPort = 5274;
    public const string Origin = "https://127.0.0.1:5274";
    public const string CallbackPath = "/desktop-account-connect";

    public static bool IsDesktopOrigin(string? source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 &&
        uri.GetLeftPart(UriPartial.Authority) == Origin;

    public static bool AllowsRequest(bool isHttps, PathString path) =>
        isHttps != path.Equals(new PathString(CallbackPath));

    internal static Socket BindListener(EndPoint endpoint)
    {
        if (endpoint is not IPEndPoint ip || !IPAddress.IsLoopback(ip.Address))
            throw new InvalidOperationException("RigMD Desktop can only listen on loopback.");

        var listener = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.ExclusiveAddressUse = true;
            listener.Bind(endpoint);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    internal static X509Certificate2 CreateCertificate(X509KeyStorageFlags storage = X509KeyStorageFlags.MachineKeySet)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RigMD local API", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(7));
        // Schannel resolves the server private key outside the process. The temporary Windows key
        // container belongs to the returned certificate and is removed when it is disposed.
        var pfx = generated.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, storage); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static async Task PublishCertificateAsync(string pipeName, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken);
        await pipe.WriteAsync(certificate.GetCertHash(HashAlgorithmName.SHA256), cancellationToken);
    }
}
