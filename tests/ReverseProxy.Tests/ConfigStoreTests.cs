using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Config;
using ReverseProxy.Hosting;

namespace ReverseProxy.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private static readonly SiteConfig Site = new() { Name = "Intranet", Hosts = ["intranet.example.com"], Servers = [new() { Address = "http://10.0.0.11" }] };
    private readonly TestFolder _folder = new();
    private readonly EventBuffer _events = new(TimeProvider.System);

    public void Dispose() => _folder.Dispose();

    private ConfigStore Open() => new(_folder.Paths, new LoggerFactory([_events]).CreateLogger<ConfigStore>());

    /// <summary>Writes the file the way an editor would, with a new time stamp.</summary>
    private void Edit(string text)
    {
        var before = File.Exists(_folder.Paths.Config) ? File.GetLastWriteTimeUtc(_folder.Paths.Config) : DateTime.UtcNow;
        File.WriteAllText(_folder.Paths.Config, text);
        File.SetLastWriteTimeUtc(_folder.Paths.Config, before.AddSeconds(1));
    }

    [Fact]
    public void The_first_start_creates_a_config()
    {
        using var store = Open();
        Assert.True(File.Exists(_folder.Paths.Config));
        Assert.Empty(store.Current.Config.Sites);
        Assert.Null(store.FileError);
    }

    [Fact]
    public void Saving_applies_keeps_a_backup_and_survives_a_restart()
    {
        using var store = Open();
        var before = File.ReadAllText(_folder.Paths.Config);
        var announced = new List<ConfigSnapshot>();
        store.Changed += announced.Add;

        var result = store.Save(store.Current.Config with { Sites = [Site], AllowedClients = ["10.0.0.0/8"] }, store.Current.Version);

        Assert.Empty(result.Problems);
        Assert.Same(store.Current, Assert.Single(announced));
        Assert.Equal(before, File.ReadAllText(Assert.Single(Directory.GetFiles(_folder.Paths.Backups))));
        Assert.Equal("Settings changed in the admin page: site \"Intranet\" added, allowed addresses +10.0.0.0/8 -127.0.0.1 -::1.", _events.Latest[0].Message);

        using var restarted = Open();
        Assert.Equal(store.Current.Version, restarted.Current.Version);
        Assert.Equal("Intranet", restarted.Current.Config.Sites.Single().Name);
    }

    [Fact]
    public void An_invalid_config_changes_nothing()
    {
        using var store = Open();
        var before = File.ReadAllText(_folder.Paths.Config);
        var result = store.Save(store.Current.Config with { Sites = [Site with { Hosts = [] }] }, store.Current.Version);
        Assert.Equal("sites[0].hosts", Assert.Single(result.Problems).Field);
        Assert.Equal(before, File.ReadAllText(_folder.Paths.Config));
        Assert.Empty(store.Current.Config.Sites);
    }

    [Fact]
    public void Of_two_people_editing_at_once_the_second_is_told()
    {
        using var store = Open();
        var version = store.Current.Version;
        Assert.False(store.Save(store.Current.Config with { Sites = [Site] }, version).Outdated);
        Assert.True(store.Save(store.Current.Config with { Sites = [] }, version).Outdated);
        Assert.Single(store.Current.Config.Sites);
    }

    [Fact]
    public void An_edit_by_hand_is_picked_up()
    {
        using var store = Open();
        var announced = 0;
        store.Changed += _ => announced++;
        Edit("""{ "allowedClients": ["10.0.0.0/8"] }""");
        store.LookForChanges();
        store.LookForChanges();
        Assert.Equal(["10.0.0.0/8"], store.Current.Config.AllowedClients);
        Assert.Equal(1, announced);
    }

    [Fact]
    public void A_file_that_is_in_use_is_read_once_it_is_free()
    {
        using var store = Open();
        Edit("""{ "allowedClients": ["10.0.0.0/8"] }""");
        using (new FileStream(_folder.Paths.Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.LookForChanges();
            store.LookForChanges();
            Assert.NotNull(store.FileError);
            Assert.Single(_events.Latest); // Reported once, not every two seconds.
        }

        store.LookForChanges(); // The file is still the same as at the last look.
        Assert.Null(store.FileError);
        Assert.Equal(["10.0.0.0/8"], store.Current.Config.AllowedClients);
    }

    [Fact]
    public void A_virus_scanner_that_holds_the_file_for_a_moment_is_no_problem()
    {
        using var store = Open();
        Edit("""{ "allowedClients": ["10.0.0.0/8"] }""");
        using (HoldForAMoment(FileShare.None))
        {
            store.LookForChanges();
        }

        Assert.Equal(["10.0.0.0/8"], store.Current.Config.AllowedClients);

        // Windows refuses to replace a file that somebody is reading. Linux doesn't mind.
        using (HoldForAMoment(FileShare.Read))
        {
            store.Save(store.Current.Config with { Sites = [Site] }, store.Current.Version);
        }

        Assert.Single(store.Current.Config.Sites);
        Assert.DoesNotContain(_events.Latest, item => item.Level != "info");

        Timer HoldForAMoment(FileShare share)
        {
            var scanner = new FileStream(_folder.Paths.Config, FileMode.Open, FileAccess.Read, share);
            return new Timer(_ => scanner.Dispose(), null, 150, Timeout.Infinite);
        }
    }

    [Theory]
    [InlineData("{ broken", "Line 1")]
    [InlineData("""{ "allowedClients": ["10.0.0"] }""", "allowedClients[0]")]
    public void A_damaged_file_does_not_stop_the_proxy(string content, string expected)
    {
        using (var store = Open())
        {
            store.Save(store.Current.Config with { Sites = [Site] }, store.Current.Version);
            Edit(content);
            store.LookForChanges();
            Assert.Contains(expected, store.FileError);
            Assert.Single(store.Current.Config.Sites);
        }

        // Even a restart falls back to the last settings that worked, without touching the file.
        using (var restarted = Open())
        {
            Assert.Contains(expected, restarted.FileError);
            Assert.Single(restarted.Current.Config.Sites);
            Assert.Equal(content, File.ReadAllText(_folder.Paths.Config));

            Edit("{}");
            restarted.LookForChanges();
            Assert.Null(restarted.FileError);
            Assert.Empty(restarted.Current.Config.Sites);
        }
    }

    [Fact]
    public void Saving_replaces_a_damaged_file_but_keeps_a_copy_of_it()
    {
        Edit("{ broken");
        using var store = Open();
        store.Save(store.Current.Config with { Sites = [Site] }, store.Current.Version);
        Assert.Null(store.FileError);
        Assert.Contains("{ broken", Directory.GetFiles(_folder.Paths.Backups).Select(File.ReadAllText));
    }

    [Fact]
    public void Only_the_latest_backups_are_kept()
    {
        using var store = new ConfigStore(_folder.Paths, NullLogger<ConfigStore>.Instance);
        for (var i = 1; i <= 25; i++)
        {
            store.Save(store.Current.Config with { Log = new() { KeepDays = i } }, store.Current.Version);
            Thread.Sleep(2); // The names of the backups carry the time in milliseconds.
        }

        var backups = Directory.GetFiles(_folder.Paths.Backups).Order().ToList();
        Assert.Equal(20, backups.Count);
        Assert.Contains("\"keepDays\": 24", File.ReadAllText(backups[^1]));
    }
}
