using FeeSyncer.Shared.Logging;
using FluentAssertions;
using Serilog;
using Xunit;

namespace FeeSyncer.Sms.Tests;

public sealed class LogSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "feesyncer-logsettings-" + Guid.NewGuid().ToString("N"));

    public LogSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteGlobal(string json)
    {
        var path = Path.Combine(_dir, "logsettings.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static Func<string, string?> Config(params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
        return key => map.GetValueOrDefault(key);
    }

    [Fact]
    public void Defaults_apply_when_nothing_is_configured()
    {
        var settings = LogSettings.Resolve(Config(), globalFile: Path.Combine(_dir, "missing.json"));

        settings.RetentionDays.Should().Be(7);
        settings.MaxFileSizeMb.Should().Be(10);
        settings.MaxTotalSizeMb.Should().Be(500);
        settings.MaxFileCount.Should().Be(60);
        settings.RollingInterval.Should().Be(RollingInterval.Day);
    }

    [Fact]
    public void Caller_defaults_are_used_below_everything_else()
    {
        var settings = LogSettings.Resolve(
            Config(),
            defaults: new LogSettings { RetentionDays = 14 },
            globalFile: Path.Combine(_dir, "missing.json"));

        settings.RetentionDays.Should().Be(14);
    }

    [Fact]
    public void Global_file_overrides_defaults_for_every_setting()
    {
        var file = WriteGlobal("""
            { "Log": { "RetentionDays": 30, "MaxFileSizeMb": 25, "MaxTotalSizeMb": 2048, "MaxFileCount": 120, "RollingInterval": "Hour" } }
            """);

        var settings = LogSettings.Resolve(Config(), defaults: new LogSettings { RetentionDays = 14 }, globalFile: file);

        settings.RetentionDays.Should().Be(30);
        settings.MaxFileSizeMb.Should().Be(25);
        settings.MaxTotalSizeMb.Should().Be(2048);
        settings.MaxFileCount.Should().Be(120);
        settings.RollingInterval.Should().Be(RollingInterval.Hour);
    }

    [Fact]
    public void Service_config_overrides_the_global_file()
    {
        var file = WriteGlobal("""{ "Log": { "RetentionDays": 30, "MaxFileSizeMb": 25 } }""");

        var settings = LogSettings.Resolve(Config(("Log:RetentionDays", "3")), globalFile: file);

        settings.RetentionDays.Should().Be(3);
        settings.MaxFileSizeMb.Should().Be(25);
    }

    [Fact]
    public void Legacy_service_keys_override_everything_else()
    {
        var file = WriteGlobal("""{ "Log": { "RetentionDays": 30, "MaxFileSizeMb": 25 } }""");
        var config = Config(
            ("Log:RetentionDays", "3"),
            ("SmsService:LogRetentionDays", "21"),
            ("SmsService:MaxLogFileSizeMb", "50"));

        var settings = LogSettings.Resolve(config, "SmsService", globalFile: file);

        settings.RetentionDays.Should().Be(21);
        settings.MaxFileSizeMb.Should().Be(50);
    }

    [Fact]
    public void Legacy_keys_are_ignored_for_services_without_a_legacy_section()
    {
        var config = Config(("SmsService:LogRetentionDays", "21"));

        LogSettings.Resolve(config, globalFile: Path.Combine(_dir, "missing.json")).RetentionDays.Should().Be(7);
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("9999", 365)]
    public void Retention_is_clamped(string configured, int expected)
    {
        var settings = LogSettings.Resolve(Config(("Log:RetentionDays", configured)), globalFile: Path.Combine(_dir, "missing.json"));

        settings.RetentionDays.Should().Be(expected);
    }

    [Fact]
    public void File_size_is_clamped_and_total_cap_zero_means_unlimited()
    {
        var settings = LogSettings.Resolve(
            Config(("Log:MaxFileSizeMb", "100000"), ("Log:MaxTotalSizeMb", "0")),
            globalFile: Path.Combine(_dir, "missing.json"));

        settings.MaxFileSizeMb.Should().Be(1024);
        settings.MaxTotalSizeMb.Should().Be(0);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("-3", 0)]
    [InlineData("15", 15)]
    [InlineData("99999", 10_000)]
    public void File_count_is_clamped_and_zero_means_no_limit(string configured, int expected)
    {
        var settings = LogSettings.Resolve(Config(("Log:MaxFileCount", configured)), globalFile: Path.Combine(_dir, "missing.json"));

        settings.MaxFileCount.Should().Be(expected);
    }

    [Theory]
    [InlineData("Hour", RollingInterval.Hour)]
    [InlineData("month", RollingInterval.Month)]
    [InlineData("Infinite", RollingInterval.Infinite)]
    [InlineData("Minute", RollingInterval.Day)]
    [InlineData("fortnightly", RollingInterval.Day)]
    public void Rolling_interval_accepts_supported_values_only(string configured, RollingInterval expected)
    {
        var settings = LogSettings.Resolve(Config(("Log:RollingInterval", configured)), globalFile: Path.Combine(_dir, "missing.json"));

        settings.RollingInterval.Should().Be(expected);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{ "Log": "nope" }""")]
    [InlineData("")]
    public void A_broken_global_file_falls_back_to_defaults(string content)
    {
        var settings = LogSettings.Resolve(Config(), globalFile: WriteGlobal(content));

        settings.RetentionDays.Should().Be(7);
    }

    [Fact]
    public void Saved_settings_round_trip_through_the_global_file()
    {
        var path = Path.Combine(_dir, "nested", "logsettings.json");
        var saved = new LogSettings
        {
            RetentionDays = 21,
            MaxFileSizeMb = 40,
            MaxFileCount = 90,
            MaxTotalSizeMb = 1500,
            RollingInterval = RollingInterval.Month,
        };

        LogSettings.SaveGlobal(saved, path);

        LogSettings.LoadGlobal(path).Should().Be(saved);
    }

    [Fact]
    public void Saving_keeps_other_content_and_normalizes_values()
    {
        var path = WriteGlobal("""{ "Other": { "Keep": true }, "Log": { "RetentionDays": 3 } }""");

        LogSettings.SaveGlobal(new LogSettings { RetentionDays = 5000, MaxFileCount = -1 }, path);

        File.ReadAllText(path).Should().Contain("Keep");
        var loaded = LogSettings.LoadGlobal(path);
        loaded.RetentionDays.Should().Be(365);
        loaded.MaxFileCount.Should().Be(0);
    }

    [Fact]
    public void Saving_replaces_an_unreadable_file()
    {
        var path = WriteGlobal("{ not json");

        LogSettings.SaveGlobal(new LogSettings { RetentionDays = 9 }, path);

        LogSettings.LoadGlobal(path).RetentionDays.Should().Be(9);
    }

    [Fact]
    public void Unparseable_values_keep_the_previous_layer()
    {
        var file = WriteGlobal("""{ "Log": { "RetentionDays": 30 } }""");

        var settings = LogSettings.Resolve(Config(("Log:RetentionDays", "lots")), globalFile: file);

        settings.RetentionDays.Should().Be(30);
    }
}
