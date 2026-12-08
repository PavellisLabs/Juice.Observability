using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Juice.Observability.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// G1 (#319): the API reads the provider's metadata and keys over HTTPS, trusting the CA of Auth:CaFile for those calls. A provider here is
    /// an HTTPS server on loopback with a certificate from a CA made for the test, so no stack is needed.
    /// </summary>
    public sealed class ProviderTlsTests : IAsyncLifetime
    {
        private readonly string caFile = Path.Combine(Path.GetTempPath(), $"provider-ca-{Guid.NewGuid():N}.crt");
        private WebApplication? provider;
        private string authority = "";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public async ValueTask InitializeAsync()
        {
            var (from, to) = (DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            using var caKey = RSA.Create(2048);
            var caRequest = new CertificateRequest("CN=provider test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = caRequest.CreateSelfSigned(from, to);
            await File.WriteAllTextAsync(caFile, ca.ExportCertificatePem(), Ct);

            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var signed = request.Create(ca, from, to, [1, 2, 3, 4]);
            // Through PKCS#12: Windows' TLS stack won't use an ephemeral key.
            var certificate = X509CertificateLoader.LoadPkcs12(signed.CopyWithPrivateKey(key).Export(X509ContentType.Pfx), null);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, o => o.UseHttps(certificate)));
            provider = builder.Build();
            provider.MapGet("/realm/.well-known/openid-configuration", (HttpContext http) =>
                Results.Json(new { issuer = "http://localhost:8080/realm", jwks_uri = $"https://{http.Request.Host}/realm/certs" }));
            var rsa = key.ExportParameters(false);
            var jwk = new { kty = "RSA", use = "sig", kid = "k1", n = Base64UrlEncode(rsa.Modulus!), e = Base64UrlEncode(rsa.Exponent!) };
            provider.MapGet("/realm/certs", () => Results.Json(new { keys = new[] { jwk } }));
            await provider.StartAsync(Ct);
            authority = $"{provider.Urls.Single().Replace("127.0.0.1", "localhost")}/realm";
        }

        public async ValueTask DisposeAsync()
        {
            if (provider is not null) await provider.DisposeAsync();
            File.Delete(caFile);
        }

        [Fact]
        public async Task The_CA_file_is_trusted_for_the_provider_Async()
        {
            var configuration = await MetadataAsync(authority, caFile);

            Assert.Equal("http://localhost:8080/realm", configuration.Issuer);
        }

        [Fact]
        public async Task Without_the_CA_the_certificate_is_refused_Async()
        {
            var e = await Assert.ThrowsAnyAsync<Exception>(() => MetadataAsync(authority, ""));

            Assert.NotNull(Innermost<AuthenticationException>(e));
        }

        [Fact]
        public async Task Plain_HTTP_metadata_is_refused_Async()
            => await Assert.ThrowsAsync<InvalidOperationException>(() => MetadataAsync(authority.Replace("https://", "http://"), caFile));

        /// <summary>The provider's metadata as the API's JwtBearer handler loads it.</summary>
        private static async Task<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration> MetadataAsync(string authority, string caFile)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Authority"] = authority,
                ["Auth:CaFile"] = caFile,
            }).Build();
            await using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddPlatformAuthentication(configuration).BuildServiceProvider();
            var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
            return await options.ConfigurationManager!.GetConfigurationAsync(Ct);
        }

        private static string Base64UrlEncode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static T? Innermost<T>(Exception? e) where T : Exception
        {
            T? found = null;
            for (; e is not null; e = e.InnerException) found = e as T ?? found;
            return found;
        }
    }
}
