using System.Text;
using FeeSyncer.Shared;
using FluentAssertions;
using Xunit;

namespace FeeSyncer.Tray.Tests;

/// <summary>
/// Guards that the CI signing script (openssl dgst -sha256 -sign) produces signatures the
/// Updater's verifier accepts. The key below is a throwaway test key, not a production key.
/// </summary>
public class ManifestOpenSslInteropTests
{
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAExFWIJFzdOyoaHCHj/w3f2ZkUk3ZzISNLfhWPXU1pUHqK9FMJaGlgOyMc5zdMtb0P/4U+tKawVEoD4XntUfuerQ==";
    private const string Signature = "MEQCIB2R9gpJsZA7Rxm8CFGVX0YRZJ7t4v4MND3oeKNbngF7AiAu9JpYwPr40lcj/iIa0ujh5nchGdM8TVASo1/3EvMC9A==";
    private const string Manifest = "{\"schema\":2,\"version\":\"1.2.3\"}";

    [Fact]
    public void OpenSslSignature_IsAcceptedByVerifier()
    {
        var verifier = ManifestSignatureVerifier.FromBase64([PublicKey]);

        verifier.Verify(Encoding.UTF8.GetBytes(Manifest), Convert.FromBase64String(Signature)).Should().BeTrue();
    }

    [Fact]
    public void OpenSslSignature_IsRejectedWhenManifestChanges()
    {
        var verifier = ManifestSignatureVerifier.FromBase64([PublicKey]);

        verifier.Verify(Encoding.UTF8.GetBytes(Manifest + " "), Convert.FromBase64String(Signature)).Should().BeFalse();
    }
}
