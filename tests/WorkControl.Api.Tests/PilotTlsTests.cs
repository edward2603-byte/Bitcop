using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class PilotTlsTests
{
    [Fact]
    public async Task Pilot_accepts_correct_tls_and_rejects_untrusted_or_wrong_name()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certPath = Path.Combine(directory, "test.pfx");
        const string password = "Temporary-test-password-1!";
        await File.WriteAllBytesAsync(certPath, certificate.Export(X509ContentType.Pfx, password));
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "WorkControl.Api.dll"));
        start.Environment["WorkControl__Mode"] = "Pilot";
        start.Environment["Security__PilotHost"] = "localhost";
        start.Environment["Security__PilotBindAddress"] = "127.0.0.1";
        start.Environment["Security__DataProtectionKeyPath"] = Path.Combine(directory, "keys");
        start.Environment["ASPNETCORE_URLS"] = $"https://localhost:{port}";
        start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certPath;
        start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = password;
        start.Environment["ConnectionStrings__WorkControl"] = $"Data Source={Path.Combine(directory, "unused.db")}";
        start.Environment["Database__AutoMigrate"] = "false";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить тестовый API.");
        try
        {
            var chainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            chainPolicy.CustomTrustStore.Add(certificate);
            using var handler = new SocketsHttpHandler { UseProxy = false, SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chainPolicy } };
            using var trusted = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            HttpResponseMessage? response = null;
            for (var attempt = 0; attempt < 30 && response is null; attempt++)
            {
                if (process.HasExited) throw new InvalidOperationException($"Тестовый API завершился: {process.ExitCode}.");
                try { response = await trusted.GetAsync($"https://localhost:{port}/health"); }
                catch (HttpRequestException) { await Task.Delay(200); }
                catch (TaskCanceledException) { await Task.Delay(200); }
            }
            Assert.NotNull(response);
            using (response) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var untrusted = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync($"https://localhost:{port}/health"));
            await Assert.ThrowsAsync<HttpRequestException>(() => trusted.GetAsync($"https://127.0.0.1:{port}/health"));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
