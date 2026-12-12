using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public sealed class UpdateCheckerSignatureTests
{
    private const string S3Url = "https://s3.munywele.co.ke/fee-syncer/99.0.0/FeeSyncer-Setup-99.0.0.exe";

    private static readonly string Manifest =
        "{\"version\":\"99.0.0\",\"publishedAt\":\"2026-08-20T00:00:00Z\",\"installers\":{\"selfContained\":{\"url\":\""
        + S3Url + "\",\"sha256\":\"" + new string('A', 64) + "\",\"size\":123}}}";

    private static (ManifestSignatureVerifier Verifier, ECDsa Key) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (new ManifestSignatureVerifier([key.ExportSubjectPublicKeyInfo()]), key);
    }

    private static byte[] Sign(ECDsa key, string text) =>
        key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    private static HttpClient Client(Func<string, HttpResponseMessage> respond) => new(new StubHandler(request =>
        respond(request.RequestUri!.AbsoluteUri)));

    [Fact]
    public async Task NoPinnedKeys_UnsignedManifestIsAccepted()
    {
        var requests = new List<string>();
        using var http = Client(url =>
        {
            requests.Add(url);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest) };
        });
        using var checker = new UpdateChecker(http, new ManifestSignatureVerifier([]));

        var result = await checker.CheckAsync(notifyAvailable: false);

        result.Succeeded.Should().BeTrue();
        requests.Should().ContainSingle();
    }

    [Fact]
    public async Task PinnedKey_ValidSignatureIsAccepted()
    {
        var (verifier, key) = NewKey();
        using var http = Client(url => url.EndsWith(".sig", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Sign(key, Manifest)) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest) });
        using var checker = new UpdateChecker(http, verifier);

        var result = await checker.CheckAsync(notifyAvailable: false);

        result.Succeeded.Should().BeTrue();
        result.LatestVersion.Should().Be("99.0.0");
    }

    [Fact]
    public async Task PinnedKey_MissingSignatureIsRejected()
    {
        var (verifier, _) = NewKey();
        using var http = Client(url => url.EndsWith(".sig", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest) });
        using var checker = new UpdateChecker(http, verifier);

        var result = await checker.CheckAsync(notifyAvailable: false);

        result.Succeeded.Should().BeFalse();
        result.ErrorMessage.Should().Contain("signature");
    }

    [Fact]
    public async Task PinnedKey_TamperedManifestIsRejectedOnBothSources()
    {
        var (verifier, key) = NewKey();
        var signature = Sign(key, Manifest);
        using var http = Client(url => url.EndsWith(".sig", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signature) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest.Replace("99.0.0", "99.0.1", StringComparison.Ordinal)) });
        using var checker = new UpdateChecker(http, verifier);

        var result = await checker.CheckAsync(notifyAvailable: false);

        result.Succeeded.Should().BeFalse();
        result.ErrorMessage.Should().Contain("signature is invalid");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}
