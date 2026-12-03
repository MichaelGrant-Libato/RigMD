using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using RigMD.Api.Services;

namespace RigMD.Desktop;

public sealed class DesktopApiConnection
{
    private readonly byte[] _certificateHash;

    internal DesktopApiConnection(byte[] certificateHash) => _certificateHash = certificateHash;

    internal static async Task<DesktopApiConnection> ConnectAsync(NamedPipeServerStream pipe, Process child, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var readPin = ReadChildCertificateAsync(pipe, child.Id, budget.Token);
            var childExit = child.WaitForExitAsync(budget.Token);
            if (await Task.WhenAny(readPin, childExit).ConfigureAwait(false) == childExit && childExit.IsCompletedSuccessfully)
            {
                await budget.CancelAsync().ConfigureAwait(false);
                try { await readPin.ConfigureAwait(false); } catch (OperationCanceledException) { }
                throw new InvalidOperationException("The local API exited before providing its startup identity.");
            }

            var connection = new DesktopApiConnection(await readPin.ConfigureAwait(false));
            using var client = connection.CreateClient(TimeSpan.FromSeconds(2));
            await DesktopApiReadiness.WaitAsync(client, client.BaseAddress!, () => child.HasExited, cancellationToken: budget.Token)
                .ConfigureAwait(false);
            return connection;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The local API did not complete authenticated startup within the startup timeout.");
        }
        finally { await budget.CancelAsync().ConfigureAwait(false); }
    }

    internal static async Task<byte[]> ReadChildCertificateAsync(NamedPipeServerStream pipe, int childId, CancellationToken cancellationToken)
    {
        while (true)
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) && processId == childId)
            {
                var hash = new byte[SHA256.HashSizeInBytes];
                await pipe.ReadExactlyAsync(hash, cancellationToken).ConfigureAwait(false);
                return hash;
            }
            pipe.Disconnect();
        }
    }

    internal HttpClient CreateClient(TimeSpan timeout) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(250),
        SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => MatchesCertificate(certificate) }
    }) { BaseAddress = new Uri(DesktopApiTransport.Origin), Timeout = timeout };

    internal bool MatchesCertificate(X509Certificate? certificate) => certificate != null &&
        CryptographicOperations.FixedTimeEquals(_certificateHash, certificate.GetCertHash(HashAlgorithmName.SHA256));

    internal bool AllowsBrowserCertificate(string requestUri, string certificatePem)
    {
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Host != "127.0.0.1" || uri.Port != DesktopApiTransport.ApiPort || uri.Scheme is not ("https" or "wss"))
            return false;

        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return MatchesCertificate(certificate);
        }
        catch (CryptographicException) { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}
