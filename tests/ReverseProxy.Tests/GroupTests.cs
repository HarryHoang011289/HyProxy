using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

public class GroupTests
{
    private static CountryGroupConfig Group(string name, params string[] codes) => new() { Name = name, Countries = codes };
    private static readonly SiteConfig Site = TestProxy.Site("payroll", "http://127.0.0.1:8081");

    [Fact]
    public void Group_references_keep_the_declared_spelling_and_survive_disabling_the_check()
    {
        var (config, problems) = ConfigCheck.Run(new ProxyConfig
        {
            CountryGroups = [Group(" Oceania ", " au ", "nz", "AU")],
            RequireTrustedCountry = true,
            TrustedCountryGroups = ["oceania", " OCEANIA "],
            Sites = [Site with { TrustedCountryGroups = [" OCEANIA ", "Oceania"] }],
        });
        Assert.Empty(problems);
        Assert.Empty(config.TrustedCountries);
        Assert.Equal(["Oceania"], config.TrustedCountryGroups);
        var group = Assert.Single(config.CountryGroups);
        Assert.Equal("Oceania", group.Name);
        Assert.Equal(["AU", "NZ"], group.Countries);
        var json = ConfigJson.Write(config);
        Assert.True(ConfigJson.TryRead(json, out var read, out var error), error);
        var site = Assert.Single(read.Sites);
        Assert.False(site.RequireTrustedCountry);
        Assert.Equal(["Oceania"], site.TrustedCountryGroups);
        Assert.Equal(json, ConfigJson.Write(ConfigCheck.Run(read).Config));
    }

    [Fact]
    public void Unused_groups_and_disabled_references_are_checked_at_their_original_indexes()
    {
        var (_, problems) = ConfigCheck.Run(new ProxyConfig
        {
            CountryGroups =
            [
                Group("Office", "US"), Group(" OFFICE ", "AU"), Group(" "), Group("Other", "GB", "QZ", null!),
                Group(new string('a', 61), "FR"),
            ],
            TrustedCountryGroups = ["office", "Office", "missing", null!],
            Sites = [Site with { TrustedCountryGroups = ["Office", "Removed"] }],
        });
        Assert.Equal(
        [
            "countryGroups[1].name", "countryGroups[2].name", "countryGroups[2].countries",
            "countryGroups[3].countries[1]", "countryGroups[3].countries[2]", "countryGroups[4].name",
            "sites[0].trustedCountryGroups[1]", "trustedCountryGroups[2]", "trustedCountryGroups[3]",
        ], problems.Select(problem => problem.Field));
    }

    [Fact]
    public void Direct_and_group_countries_combine_within_each_check_and_both_checks_must_pass()
    {
        var site = Site with { RequireTrustedCountry = true, TrustedCountries = ["AU"], TrustedCountryGroups = ["Office"] };
        var config = TestProxy.LoopbackConfig(site) with
        {
            AllowedClients = ["8.8.8.8", "1.0.0.1", "127.0.0.1"],
            CountryGroups = [Group("Office", "US", "CA"), Group("Oceania", "AU", "NZ")],
            RequireTrustedCountry = true,
            TrustedCountries = ["US"],
            TrustedCountryGroups = ["Oceania"],
        };
        var active = new ActiveConfig(config);
        var url = new Uri("https://payroll.example.com/");
        Assert.True(active.PreviewAccess(IPAddress.Parse("8.8.8.8"), url).Allowed);
        Assert.True(active.PreviewAccess(IPAddress.Parse("1.0.0.1"), url).Allowed);
        Assert.False(active.PreviewAccess(IPAddress.Loopback, url).Allowed);
        Assert.NotNull(active.CountryDenial("CA"));
        Assert.Null(active.CountryDenial("CA", site));
        Assert.Null(active.CountryDenial("NZ"));
        Assert.NotNull(active.CountryDenial("NZ", site));
        Assert.Empty(active.CountryWarnings);

        var onlyOffice = new ActiveConfig(config with
        {
            RequireTrustedCountry = false,
            Sites = [site with { TrustedCountries = [] }],
            AllowedClients = ["1.0.0.1"],
        });
        var denied = onlyOffice.PreviewAccess(IPAddress.Parse("1.0.0.1"), url);
        Assert.False(denied.Allowed);
        Assert.Contains("payroll", denied.Message);
        Assert.Contains("No allowed IP address", Assert.Single(onlyOffice.CountryWarnings));
    }

    [Fact]
    public void Group_membership_changes_require_review_if_they_make_a_site_inaccessible()
    {
        using var folder = new TestFolder();
        using var store = new ConfigStore(folder.Paths, NullLogger<ConfigStore>.Instance);
        var site = Site with { RequireTrustedCountry = true, TrustedCountryGroups = ["Office"] };
        var config = TestProxy.LoopbackConfig(site) with
        {
            AllowedClients = ["8.8.8.8"],
            CountryGroups = [Group("Office", "US"), Group("Global", "US", "CA")],
            RequireTrustedCountry = true,
            TrustedCountryGroups = ["Global"],
        };
        Assert.Empty(store.Save(config, store.Current.Version).Problems);
        var before = store.Current;
        var changed = config with { CountryGroups = [Group("Office", "GB"), config.CountryGroups[1]] };
        var pending = store.Save(changed, before.Version, new ChangeReview(false, null, false));
        var proposal = Assert.IsType<ConfigSnapshot>(pending.Proposed);
        Assert.Same(before, store.Current);
        Assert.NotEqual(before.Version, proposal.Version);
        Assert.Equal(["payroll"], ChangeReview.NewlyUnavailable(before.Config, proposal.Config));
        Assert.Contains("no countries in common", Assert.Single(proposal.Active.CountryWarnings));
        var changes = ChangeReview.Describe(before.Config, proposal.Config).ToArray();
        Assert.Contains(changes, item => item.Name.Contains("Office") && item.Before == "US" && item.After == "GB");
        Assert.Contains(changes, item => item.Name.Contains("payroll") && item.Before.Contains("US") && item.After.Contains("GB"));

        var confirm = new ChangeReview(false, proposal.Version, false);
        var different = config with { CountryGroups = [Group("Office", "AU"), config.CountryGroups[1]] };
        Assert.True(store.Save(different, before.Version, confirm).Outdated);
        Assert.Same(before, store.Current);
        Assert.Equal(proposal.Version, store.Save(changed, before.Version, confirm).Current.Version);
        var client = IPAddress.Parse("8.8.8.8");
        var url = new Uri("https://payroll.example.com/");
        Assert.True(before.Active.PreviewAccess(client, url).Allowed);
        Assert.False(store.Current.Active.PreviewAccess(client, url).Allowed);
    }

    [Fact]
    public void Replacements_report_added_and_removed_groups_and_saved_selections()
    {
        var before = new ProxyConfig
        {
            CountryGroups = [Group("Office", "US")],
            TrustedCountryGroups = ["Office"],
            Sites = [Site with { TrustedCountryGroups = ["Office"] }],
        };
        var after = new ProxyConfig { CountryGroups = [Group("Remote", "GB")] };
        var changes = ChangeReview.DescribeCountries(before, after).ToArray();
        Assert.Contains(changes, item => item.Name.Contains("Office") && item.After == "Group absent");
        Assert.Contains(changes, item => item.Name.Contains("Remote") && item.Before == "Group absent");
        Assert.Contains(changes, item => item.Name.Contains("Global") && item.Before.Contains("Office") && item.After == "Off");
        Assert.Contains(changes, item => item.Name.Contains("payroll") && item.After == "Site absent");
        Assert.True(new ChangeReview(false, null, true).NeedsConfirmation(new ProxyConfig(), after));
    }
}
