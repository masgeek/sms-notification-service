using FeeSyncer.Shared;
using FluentAssertions;

namespace FeeSyncer.Tray.Tests;

public class InstallRegistrationTests
{
    private const string SelfContained = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B8E3F2A1-7C4D-4E6F-8A2B-1D3C5E7F9A0B}_is1";
    private const string Framework = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}_is1";

    private sealed class FakeRegistry : IInstallRegistry
    {
        public Dictionary<(string Key, string Name, RegistryViewKind View), string> Values = new();
        public HashSet<(string Key, RegistryViewKind View)> Keys = new();
        public bool ThrowOnSet;

        public void Add(string key, RegistryViewKind view, params (string Name, string Value)[] values)
        {
            Keys.Add((key, view));
            foreach (var (name, value) in values)
                Values[(key, name, view)] = value;
        }

        public bool KeyExists(string subKey, RegistryViewKind view) => Keys.Contains((subKey, view));

        public string? GetString(string subKey, string name, RegistryViewKind view) =>
            Values.TryGetValue((subKey, name, view), out var v) ? v : null;

        public void SetString(string subKey, string name, string value, RegistryViewKind view)
        {
            if (ThrowOnSet)
                throw new UnauthorizedAccessException("denied");
            Values[(subKey, name, view)] = value;
        }
    }

    [Fact]
    public void SelfContained_entry_gets_new_version_and_name()
    {
        var reg = new FakeRegistry();
        reg.Add(SelfContained, RegistryViewKind.Registry64, ("DisplayVersion", "1.0.0"), ("DisplayName", "FeeSyncer 1.0.0"));

        InstallRegistration.Sync(reg, "1.2.0", _ => { });

        reg.GetString(SelfContained, "DisplayVersion", RegistryViewKind.Registry64).Should().Be("1.2.0");
        reg.GetString(SelfContained, "DisplayName", RegistryViewKind.Registry64).Should().Be("FeeSyncer 1.2.0");
        reg.KeyExists(Framework, RegistryViewKind.Registry64).Should().BeFalse();
    }

    [Fact]
    public void Framework_entry_keeps_its_suffix()
    {
        var reg = new FakeRegistry();
        reg.Add(Framework, RegistryViewKind.Registry64, ("DisplayVersion", "1.0.0"), ("DisplayName", "FeeSyncer 1.0.0 (Framework)"));

        InstallRegistration.Sync(reg, "1.2.0", _ => { });

        reg.GetString(Framework, "DisplayName", RegistryViewKind.Registry64).Should().Be("FeeSyncer 1.2.0 (Framework)");
        reg.GetString(Framework, "DisplayVersion", RegistryViewKind.Registry64).Should().Be("1.2.0");
    }

    [Fact]
    public void Wow6432_view_is_updated_too()
    {
        var reg = new FakeRegistry();
        reg.Add(SelfContained, RegistryViewKind.Registry32, ("DisplayVersion", "1.0.0"), ("DisplayName", "FeeSyncer 1.0.0"));

        InstallRegistration.Sync(reg, "2.0.0", _ => { });

        reg.GetString(SelfContained, "DisplayVersion", RegistryViewKind.Registry32).Should().Be("2.0.0");
    }

    [Fact]
    public void Rollback_writes_the_older_running_version()
    {
        var reg = new FakeRegistry();
        reg.Add(SelfContained, RegistryViewKind.Registry64, ("DisplayVersion", "1.2.0"), ("DisplayName", "FeeSyncer 1.2.0"));

        InstallRegistration.Sync(reg, "1.1.0", _ => { });

        reg.GetString(SelfContained, "DisplayName", RegistryViewKind.Registry64).Should().Be("FeeSyncer 1.1.0");
    }

    [Fact]
    public void InstalledVersion_is_refreshed_but_never_created()
    {
        var reg = new FakeRegistry();
        InstallRegistration.Sync(reg, "1.2.0", _ => { });
        reg.GetString(InstallRegistration.FeeSyncerKey, "InstalledVersion", RegistryViewKind.Registry64).Should().BeNull();

        reg.Add(InstallRegistration.FeeSyncerKey, RegistryViewKind.Registry64, ("InstalledVersion", "1.0.0"));
        InstallRegistration.Sync(reg, "1.2.0", _ => { });
        reg.GetString(InstallRegistration.FeeSyncerKey, "InstalledVersion", RegistryViewKind.Registry64).Should().Be("1.2.0");
    }

    [Fact]
    public void Registry_failure_is_logged_and_not_thrown()
    {
        var reg = new FakeRegistry { ThrowOnSet = true };
        reg.Add(SelfContained, RegistryViewKind.Registry64, ("DisplayVersion", "1.0.0"), ("DisplayName", "FeeSyncer 1.0.0"));
        var warnings = new List<string>();

        var act = () => InstallRegistration.Sync(reg, "1.2.0", warnings.Add);

        act.Should().NotThrow();
        warnings.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("FeeSyncer 1.0.0", "1.0.0", "2.0.0", "FeeSyncer 2.0.0")]
    [InlineData("FeeSyncer 1.0.0 (Framework)", "", "2.0.0", "FeeSyncer 2.0.0 (Framework)")]
    [InlineData("FeeSyncer", "", "2.0.0", "FeeSyncer 2.0.0")]
    [InlineData(null, "", "2.0.0", "FeeSyncer 2.0.0")]
    public void RewriteDisplayName_cases(string? existing, string oldVersion, string newVersion, string expected) =>
        InstallRegistration.RewriteDisplayName(existing, oldVersion, newVersion).Should().Be(expected);
}
