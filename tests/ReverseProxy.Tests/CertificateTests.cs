using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using ReverseProxy.Hosting;
using ReverseProxy.Tls;

namespace ReverseProxy.Tests;

public sealed class CertificateTests : IDisposable
{
    private readonly TestCertificates _store = new();
    private readonly EventBuffer _events = new(TimeProvider.System);
    private readonly string _domain = TestCertificates.UniqueName();

    public void Dispose() => _store.Dispose();

    private CertificateCatalog Open(TimeProvider? time = null) =>
        new(StoreLocation.CurrentUser, time ?? TimeProvider.System, new LoggerFactory([_events]).CreateLogger<CertificateCatalog>());

    [Fact]
    public void An_exact_name_beats_a_wildcard()
    {
        var wildcard = _store.Add([$"*.{_domain}"]);
        var exact = _store.Add([$"www.{_domain}", _domain]);
        using var catalog = Open();
        Assert.Equal(exact.Thumbprint, catalog.Find($"WWW.{_domain}")?.Certificate.Thumbprint);
        Assert.Equal(exact.Thumbprint, catalog.Find(_domain)?.Certificate.Thumbprint);
        Assert.Equal(wildcard.Thumbprint, catalog.Find($"shop.{_domain}")?.Certificate.Thumbprint);
        Assert.Null(catalog.Find($"a.b.{_domain}")); // Browsers let a wildcard stand for one level only.
        Assert.Equal(wildcard.Thumbprint, catalog.Find($"*.{_domain}")?.Certificate.Thumbprint);
        Assert.Null(catalog.Find("nothing.example.org"));
    }

    [Fact]
    public void Enrollment_tracks_the_runtime_choice_for_the_exact_name_only()
    {
        var name = $"www.{_domain}";
        _store.Add([$"*.{_domain}"]);
        _store.Add([name], forServers: false);
        using var catalog = Open();
        Assert.Null(CommandLine.ExactCertificateThumbprint(catalog, name));

        _store.Add([name], daysAgo: 300, daysLeft: 90);
        var selected = _store.Add([name], daysAgo: 60, daysLeft: 1);
        catalog.Refresh();
        Assert.Equal(selected.Thumbprint, CommandLine.ExactCertificateThumbprint(catalog, name.ToUpperInvariant()));
    }

    [Fact]
    public void A_renewed_certificate_takes_over_and_removing_it_goes_back()
    {
        var old = _store.Add([_domain], daysAgo: 300, daysLeft: 20);
        using var catalog = Open();
        Assert.Equal(old.Thumbprint, catalog.Find(_domain)?.Certificate.Thumbprint);

        var renewed = _store.Add([_domain], daysAgo: 0, daysLeft: 90);
        catalog.Refresh();
        Assert.Equal(renewed.Thumbprint, catalog.Find(_domain)?.Certificate.Thumbprint);

        _store.Remove(renewed);
        catalog.Refresh();
        Assert.Equal(old.Thumbprint, catalog.Find(_domain)?.Certificate.Thumbprint);
    }

    [Fact]
    public void Expired_certificates_are_not_used_even_without_a_refresh()
    {
        _store.Add([_domain], daysAgo: 100, daysLeft: 10);
        var time = new ManualTime(DateTimeOffset.UtcNow.ToString("O"));
        using var catalog = Open(time);
        Assert.NotNull(catalog.Find(_domain));
        time.Now = time.Now.AddDays(11);
        Assert.Null(catalog.Find(_domain));
    }

    [Fact]
    public void Certificates_that_are_not_for_servers_are_ignored()
    {
        _store.Add([_domain], forServers: false);
        using var catalog = Open();
        Assert.Null(catalog.Find(_domain));
    }

    [Fact]
    public void Old_certificates_with_only_a_subject_work()
    {
        var certificate = _store.Add([], subject: _domain);
        using var catalog = Open();
        Assert.Equal(certificate.Thumbprint, catalog.Find(_domain)?.Certificate.Thumbprint);
    }

    [Fact]
    public void A_missing_certificate_is_reported_once()
    {
        using var catalog = Open();
        catalog.ReportMissing(_domain);
        catalog.ReportMissing(_domain);
        Assert.Single(_events.Latest, item => item.Id == AppEvents.CertificateMissing.Id && item.Message.Contains(_domain));
    }

    [Theory]
    [InlineData(300, 29, true)]
    [InlineData(300, 31, false)]
    [InlineData(5, 3, false)] // A certificate that lives a week is renewed late by design.
    [InlineData(6, 1, true)]
    public void Warns_a_month_ahead_or_less_for_short_lived_certificates(int daysAgo, int daysLeft, bool soon)
    {
        _store.Add([_domain], daysAgo, daysLeft);
        using var catalog = Open();
        Assert.Equal(soon, CertificateExpiry.ExpiresSoon(catalog.Find(_domain)!, DateTimeOffset.UtcNow));
    }
}
