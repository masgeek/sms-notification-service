using System.Text.RegularExpressions;

namespace FeeSyncer.Shared;

/// <summary>Which registry view a key lives in (installers are x64, so uninstall keys normally sit in the 64-bit view).</summary>
public enum RegistryViewKind
{
    Registry64,
    Registry32,
}

/// <summary>Minimal HKLM access so the Add/Remove Programs sync can be unit tested without a real registry.</summary>
public interface IInstallRegistry
{
    bool KeyExists(string subKey, RegistryViewKind view);

    string? GetString(string subKey, string name, RegistryViewKind view);

    void SetString(string subKey, string name, string value, RegistryViewKind view);
}

/// <summary>
/// Keeps the Windows "Apps &amp; features" entry (and the <c>InstalledVersion</c> value) in step with the version the
/// <c>current</c> junction points at. Inno Setup writes both once at install; a payload swap never touches them.
/// Failures are reported through <c>warn</c> and never thrown, so an update is never failed or rolled back over them.
/// </summary>
public static class InstallRegistration
{
    public const string FeeSyncerKey = @"SOFTWARE\Munywele\FeeSyncer";

    private const string UninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    /// <summary>Inno AppIds (without braces' doubling) of <c>installer.iss</c> and <c>installer-framework.iss</c>.</summary>
    public static readonly string[] UninstallKeys =
    [
        UninstallRoot + "{B8E3F2A1-7C4D-4E6F-8A2B-1D3C5E7F9A0B}_is1",
        UninstallRoot + "{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}_is1",
    ];

    private static readonly Regex VersionToken = new(@"\d+(\.\d+){1,3}(-[0-9A-Za-z.]+)?", RegexOptions.Compiled);

    public static void Sync(IInstallRegistry registry, string version, Action<string> warn)
    {
        if (string.IsNullOrWhiteSpace(version))
            return;

        foreach (var view in new[] { RegistryViewKind.Registry64, RegistryViewKind.Registry32 })
        {
            Try(() => SyncFeeSyncerKey(registry, version, view), "InstalledVersion", warn);

            foreach (var key in UninstallKeys)
                Try(() => SyncUninstallKey(registry, key, version, view), key, warn);
        }
    }

    /// <summary>Swaps the version inside an existing display name, preserving any suffix such as "(Framework)".</summary>
    public static string RewriteDisplayName(string? existing, string oldVersion, string newVersion)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return $"FeeSyncer {newVersion}";

        if (!string.IsNullOrEmpty(oldVersion) && existing.Contains(oldVersion, StringComparison.Ordinal))
            return existing.Replace(oldVersion, newVersion, StringComparison.Ordinal);

        return VersionToken.IsMatch(existing)
            ? VersionToken.Replace(existing, newVersion, 1)
            : $"{existing} {newVersion}";
    }

    private static void SyncFeeSyncerKey(IInstallRegistry registry, string version, RegistryViewKind view)
    {
        // Only refresh a value the installer wrote; never create the key from the Updater.
        if (registry.GetString(FeeSyncerKey, "InstalledVersion", view) is { } current && current != version)
            registry.SetString(FeeSyncerKey, "InstalledVersion", version, view);
    }

    private static void SyncUninstallKey(IInstallRegistry registry, string key, string version, RegistryViewKind view)
    {
        if (!registry.KeyExists(key, view))
            return;

        var oldVersion = registry.GetString(key, "DisplayVersion", view) ?? string.Empty;
        if (oldVersion != version)
            registry.SetString(key, "DisplayVersion", version, view);

        var name = registry.GetString(key, "DisplayName", view);
        var rewritten = RewriteDisplayName(name, oldVersion, version);
        if (rewritten != name)
            registry.SetString(key, "DisplayName", rewritten, view);
    }

    private static void Try(Action action, string what, Action<string> warn)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            warn($"Could not update the installed-version registry entry ({what}): {ex.Message}");
        }
    }
}
