using System.Security.Cryptography;
using System.Text;

namespace FeeSyncer.Shared;

public enum UpdateOutcome
{
    /// <summary>A newer, permitted release should be staged/applied.</summary>
    UpdateAvailable,

    /// <summary>Nothing newer than what is installed (includes equal and older versions).</summary>
    UpToDate,

    /// <summary>Not allowed right now (paused, rollout bucket, pinned/ceiling); try again later.</summary>
    Deferred,

    /// <summary>The release must not be installed (blocked, replayed, expired or untrustworthy manifest).</summary>
    Rejected,
}

public sealed record UpdateDecision(UpdateOutcome Outcome, string Reason, ChannelRelease? Release = null)
{
    public bool ShouldUpdate => Outcome == UpdateOutcome.UpdateAvailable;
}

public sealed record UpdatePolicySettings
{
    public string Channel { get; init; } = SignedUpdateManifest.StableChannel;

    /// <summary>Hold the site on exactly this version.</summary>
    public string? PinnedVersion { get; init; }

    /// <summary>Never go above this version.</summary>
    public string? MaxVersion { get; init; }
}

public sealed record UpdateContext(
    string InstalledVersion,
    long LastSeenSequence,
    UpdateInstallerFlavor Flavor,
    int? InstalledRuntimeMajor,
    string UpdaterVersion,
    string MachineId,
    DateTimeOffset Now);

/// <summary>
/// Pure decision logic over an already signature-verified manifest. No I/O, so it is fully unit-testable.
/// </summary>
public static class UpdatePolicy
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(10);

    public static UpdateDecision Evaluate(
        SignedUpdateManifest manifest,
        UpdateContext context,
        UpdatePolicySettings settings)
    {
        if (manifest.Schema > SignedUpdateManifest.CurrentSchema)
            return Reject("The manifest schema is newer than this updater understands; the updater must be updated first.");

        if (manifest.ExpiresAt is null || manifest.IssuedAt is null)
            return Reject("The manifest has no issue/expiry time.");

        if (manifest.ExpiresAt <= context.Now)
            return Reject("The manifest has expired.");

        if (manifest.IssuedAt > context.Now + ClockSkew)
            return Reject("The manifest was issued in the future (check the system clock).");

        if (manifest.Sequence < context.LastSeenSequence)
            return Reject("The manifest sequence is older than one already seen (replay or rollback).");

        var release = manifest.ResolveChannel(settings.Channel);
        if (release is null || !TryParseVersion(release.Version, out var target))
            return new UpdateDecision(UpdateOutcome.UpToDate, $"No release is published on channel '{settings.Channel}'.");

        if (!TryParseVersion(context.InstalledVersion, out var installed))
            return Reject("The installed version could not be determined.");

        if (target <= installed)
            return new UpdateDecision(UpdateOutcome.UpToDate, "The installed version is current (older or equal versions are never installed).");

        if (release.Paused)
            return new UpdateDecision(UpdateOutcome.Deferred, "Updates are paused by the publisher.");

        if (release.BlockedVersions?.Any(blocked => TryParseVersion(blocked, out var b) && b == target) == true)
            return Reject($"Version {target} is blocked by the publisher.");

        if (settings.PinnedVersion is not null)
        {
            if (!TryParseVersion(settings.PinnedVersion, out var pinned))
                return Reject("The configured pinned version is invalid.");
            if (target != pinned)
                return new UpdateDecision(UpdateOutcome.Deferred, $"The site is pinned to {pinned}.");
        }

        if (settings.MaxVersion is not null &&
            TryParseVersion(settings.MaxVersion, out var ceiling) &&
            target > ceiling)
        {
            return new UpdateDecision(UpdateOutcome.Deferred, $"Version {target} is above the configured maximum {ceiling}.");
        }

        if (release.MinFromVersion is not null &&
            TryParseVersion(release.MinFromVersion, out var minFrom) &&
            installed < minFrom)
        {
            return Reject($"Version {target} cannot be installed over {installed}; install {minFrom} or newer first.");
        }

        if (release.MinUpdaterVersion is not null &&
            TryParseVersion(release.MinUpdaterVersion, out var minUpdater) &&
            TryParseVersion(context.UpdaterVersion, out var updater) &&
            updater < minUpdater)
        {
            return new UpdateDecision(UpdateOutcome.Deferred, $"The updater ({updater}) must be updated to {minUpdater} first.");
        }

        if (context.Flavor == UpdateInstallerFlavor.Framework &&
            release.RequiresRuntime is int requiredRuntime &&
            (context.InstalledRuntimeMajor is null || context.InstalledRuntimeMajor < requiredRuntime))
        {
            return new UpdateDecision(UpdateOutcome.Deferred, $"Version {target} requires .NET {requiredRuntime}, which is not installed.");
        }

        var rollout = Math.Clamp(release.RolloutPercent, 0, 100);
        if (RolloutBucket(context.MachineId, target.ToString()) >= rollout)
            return new UpdateDecision(UpdateOutcome.Deferred, $"This machine is not yet in the {rollout}% rollout for {target}.");

        return new UpdateDecision(UpdateOutcome.UpdateAvailable, $"Update {installed} -> {target} is permitted.", release);
    }

    /// <summary>
    /// Deterministic 0-99 bucket from the machine id and version, so a given machine stays in or out
    /// of a rollout percentage and raising the percentage only adds machines.
    /// </summary>
    public static int RolloutBucket(string machineId, string version)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{machineId}|{version}"));
        return (int)(BitConverter.ToUInt32(hash, 0) % 100);
    }

    private static UpdateDecision Reject(string reason) => new(UpdateOutcome.Rejected, reason);

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return Version.TryParse(text.TrimStart('v', 'V'), out version!);
    }
}
