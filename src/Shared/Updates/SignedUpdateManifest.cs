using System.Text.Json;
using System.Text.Json.Serialization;

namespace FeeSyncer.Shared;

/// <summary>
/// Update manifest, schema 2. Additive over the schema-1 <c>latest.json</c>: the root
/// <c>version</c>/<c>installers</c> still describe the stable release for older clients.
/// The manifest is only trusted after <see cref="ManifestSignatureVerifier"/> accepted the
/// detached signature over its exact bytes.
/// </summary>
public sealed class SignedUpdateManifest
{
    public const int CurrentSchema = 2;
    public const string StableChannel = "stable";

    public int Schema { get; set; } = 1;

    /// <summary>Monotonic number; clients refuse a lower value than the last one they saw.</summary>
    public long Sequence { get; set; }

    public DateTimeOffset? IssuedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }

    // Schema-1 / legacy stable release, kept for older clients.
    public string? Version { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public ManifestInstallers? Installers { get; set; }

    public Dictionary<string, ChannelRelease>? Channels { get; set; }

    /// <summary>The Updater's own installer, published in the same signed file.</summary>
    public ManifestArtifact? Updater { get; set; }

    /// <summary>
    /// Returns the release for <paramref name="channel"/>. A missing stable channel falls back to the
    /// legacy root fields so schema-1 style manifests keep working.
    /// </summary>
    public ChannelRelease? ResolveChannel(string channel)
    {
        if (Channels is not null)
        {
            foreach (var (name, release) in Channels)
            {
                if (string.Equals(name, channel, StringComparison.OrdinalIgnoreCase))
                    return release;
            }
        }

        if (string.Equals(channel, StableChannel, StringComparison.OrdinalIgnoreCase) &&
            Version is not null)
        {
            return new ChannelRelease
            {
                Version = Version,
                PublishedAt = PublishedAt,
                Installers = Installers,
            };
        }

        return null;
    }
}

public sealed class ChannelRelease
{
    public string? Version { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public ManifestInstallers? Installers { get; set; }

    /// <summary>Optional signed payload zip for side-by-side staging (one flavor-neutral payload).</summary>
    public ManifestArtifact? Payload { get; set; }

    /// <summary>Optional per-flavor payload zips; preferred over <see cref="Payload"/> when present.</summary>
    public ManifestInstallers? Payloads { get; set; }

    /// <summary>Optional per-flavor Tray-only payload zips (Tray files at the zip root). Applied without a service restart.</summary>
    public ManifestInstallers? TrayPayloads { get; set; }

    /// <summary>Remote kill switch: no new installs while true.</summary>
    public bool Paused { get; set; }

    /// <summary>May bypass the maintenance window (never the busy gate).</summary>
    public bool Urgent { get; set; }

    /// <summary>Staged rollout percentage, 0-100.</summary>
    public int RolloutPercent { get; set; } = 100;

    /// <summary>Installed versions below this must step through an intermediate release first.</summary>
    public string? MinFromVersion { get; set; }

    public string? MinUpdaterVersion { get; set; }

    /// <summary>Major .NET runtime required by framework-dependent installs (e.g. 10).</summary>
    public int? RequiresRuntime { get; set; }

    /// <summary>Release changes service registration or the installer: use the full installer.</summary>
    public bool RequiresInstaller { get; set; }

    public List<string>? BlockedVersions { get; set; }

    /// <summary>Short plain-text release notes shown in the Tray while the update is pending.</summary>
    public string? Notes { get; set; }

    /// <summary>Optional file-level deltas against earlier releases; the full payload is always the fallback.</summary>
    public ManifestDeltas? Deltas { get; set; }

    public const int MaxNotesLength = 4000;
}

public sealed class ManifestDeltas
{
    public List<ManifestDelta>? SelfContained { get; set; }
    public List<ManifestDelta>? Framework { get; set; }
}

/// <summary>A delta zip that turns installed version <see cref="From"/> into this release.</summary>
public sealed class ManifestDelta
{
    public string? From { get; set; }
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
    public long? Size { get; set; }
}

public sealed class ManifestInstallers
{
    public ManifestArtifact? SelfContained { get; set; }
    public ManifestArtifact? Framework { get; set; }
}

public sealed class ManifestArtifact
{
    public string? Version { get; set; }
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
    public long? Size { get; set; }
}

public static class SignedUpdateManifestParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 16,
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>Parses manifest bytes. Call only after the signature over the same bytes verified.</summary>
    public static SignedUpdateManifest Parse(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            return JsonSerializer.Deserialize<SignedUpdateManifest>(utf8Json, Options)
                ?? throw new InvalidDataException("The update manifest was empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The update manifest is not valid JSON.", exception);
        }
    }
}
