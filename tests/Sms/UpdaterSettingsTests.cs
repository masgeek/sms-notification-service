using FeeSyncer.Shared;
using FluentAssertions;
using Xunit;

namespace FeeSyncer.Sms.Tests;

public sealed class UpdaterSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "feesyncer-updatersettings-" + Guid.NewGuid().ToString("N"));

    public UpdaterSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string json)
    {
        var path = Path.Combine(_dir, "updatersettings.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Saving_the_check_interval_keeps_every_other_setting()
    {
        var path = Write("""{ "enabled": false, "channel": "beta", "applyMode": "InWindow", "checkIntervalMinutes": 360, "pinnedVersion": "5.1.0" }""");

        UpdaterSettings.SaveCheckInterval(path, 60);

        var loaded = UpdaterSettings.Load(path);
        loaded.CheckIntervalMinutes.Should().Be(60);
        loaded.Enabled.Should().BeFalse();
        loaded.Channel.Should().Be("beta");
        loaded.ApplyMode.Should().Be(ApplyMode.InWindow);
        loaded.PinnedVersion.Should().Be("5.1.0");
    }

    [Fact]
    public void Saving_adds_the_key_when_the_file_does_not_have_it()
    {
        var path = Write("{ \"enabled\": true }");

        UpdaterSettings.SaveCheckInterval(path, 120);

        UpdaterSettings.Load(path).CheckIntervalMinutes.Should().Be(120);
    }

    [Fact]
    public void Saving_reuses_a_differently_cased_key_instead_of_adding_a_duplicate()
    {
        var path = Write("""{ "CheckIntervalMinutes": 360 }""");

        UpdaterSettings.SaveCheckInterval(path, 30);

        File.ReadAllText(path).Split("heckIntervalMinutes").Length.Should().Be(2);
        UpdaterSettings.Load(path).CheckIntervalMinutes.Should().Be(30);
    }

    [Theory]
    [InlineData(1, UpdaterSettings.MinCheckIntervalMinutes)]
    [InlineData(-10, UpdaterSettings.MinCheckIntervalMinutes)]
    [InlineData(100000, UpdaterSettings.MaxCheckIntervalMinutes)]
    public void Saved_interval_is_clamped(int requested, int expected)
    {
        var path = Write("{ }");

        UpdaterSettings.SaveCheckInterval(path, requested);

        UpdaterSettings.Load(path).CheckIntervalMinutes.Should().Be(expected);
    }

    [Fact]
    public void A_file_with_comments_and_trailing_commas_can_still_be_updated()
    {
        var path = Write("{ // policy\n \"enabled\": true, }");

        UpdaterSettings.SaveCheckInterval(path, 45);

        UpdaterSettings.Load(path).CheckIntervalMinutes.Should().Be(45);
    }

    [Fact]
    public void A_broken_file_is_left_untouched_and_the_save_throws()
    {
        var path = Write("{ not json");

        var act = () => UpdaterSettings.SaveCheckInterval(path, 45);

        act.Should().Throw<System.Text.Json.JsonException>();
        File.ReadAllText(path).Should().Be("{ not json");
    }

    [Fact]
    public void A_missing_file_is_not_created()
    {
        var path = Path.Combine(_dir, "absent.json");

        var act = () => UpdaterSettings.SaveCheckInterval(path, 45);

        act.Should().Throw<FileNotFoundException>();
        File.Exists(path).Should().BeFalse();
    }
}
