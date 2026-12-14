using FeeSyncer.Shared.Logging;
using FluentAssertions;
using Xunit;

namespace FeeSyncer.Sms.Tests;

public sealed class LogSizeCapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "feesyncer-logcap-" + Guid.NewGuid().ToString("N"));

    public LogSizeCapTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Create(string name, int bytes, int daysOld)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    [Fact]
    public void Nothing_is_deleted_when_under_the_cap()
    {
        var file = Create("Sms-20261201.json", 1000, 5);

        LogSizeCap.Enforce(_dir, 10_000).Should().Be(0);

        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public void Cap_of_zero_means_unlimited()
    {
        var file = Create("Sms-20261201.json", 1000, 5);

        LogSizeCap.Enforce(_dir, 0).Should().Be(0);

        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public void Oldest_files_are_deleted_first_until_the_folder_fits()
    {
        var oldest = Create("Sms-20261201.json", 1000, 5);
        var middle = Create("Sms-20261202.json", 1000, 4);
        var newest = Create("Sms-20261203.json", 1000, 3);

        var deleted = LogSizeCap.Enforce(_dir, 2500);

        deleted.Should().Be(1);
        File.Exists(oldest).Should().BeFalse();
        File.Exists(middle).Should().BeTrue();
        File.Exists(newest).Should().BeTrue();
    }

    [Fact]
    public void The_newest_file_of_each_application_is_never_deleted()
    {
        var smsOld = Create("Sms-20261201.json", 1000, 5);
        var smsNew = Create("Sms-20261203.json", 1000, 1);
        var agentOnly = Create("Agent-20261130.json", 1000, 9);

        LogSizeCap.Enforce(_dir, 1).Should().Be(1);

        File.Exists(smsOld).Should().BeFalse();
        File.Exists(smsNew).Should().BeTrue();
        File.Exists(agentOnly).Should().BeTrue();
    }

    [Fact]
    public void Size_rolled_files_belong_to_the_same_application()
    {
        var first = Create("Updater-20261203.json", 1000, 2);
        var rolled = Create("Updater-20261203_001.json", 1000, 1);

        LogSizeCap.Enforce(_dir, 1).Should().Be(1);

        File.Exists(first).Should().BeFalse();
        File.Exists(rolled).Should().BeTrue();
    }

    [Fact]
    public void Files_other_than_json_logs_are_left_alone()
    {
        var other = Create("notes.txt", 5000, 30);
        Create("Sms-20261201.json", 1000, 5);
        Create("Sms-20261202.json", 1000, 4);

        LogSizeCap.Enforce(_dir, 1);

        File.Exists(other).Should().BeTrue();
    }

    [Fact]
    public void A_missing_folder_is_not_an_error()
    {
        LogSizeCap.Enforce(Path.Combine(_dir, "nope"), 100).Should().Be(0);
    }

    [Fact]
    public void A_locked_file_is_skipped_and_the_rest_still_trimmed()
    {
        var locked = Create("Sms-20261201.json", 1000, 6);
        var deletable = Create("Sms-20261202.json", 1000, 5);
        Create("Sms-20261203.json", 1000, 1);

        using var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        LogSizeCap.Enforce(_dir, 1100).Should().Be(1);

        File.Exists(locked).Should().BeTrue();
        File.Exists(deletable).Should().BeFalse();
    }
}
