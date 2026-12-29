using System.Net;
using ReverseProxy.Access;

namespace ReverseProxy.Tests;

public class AddressRangeTests
{
    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5", true)]
    [InlineData("10.0.0.5", "10.0.0.6", false)]
    [InlineData("10.0.0.0/8", "10.255.255.255", true)]
    [InlineData("10.0.0.0/8", "11.0.0.0", false)]
    [InlineData("192.168.1.0/25", "192.168.1.127", true)]
    [InlineData("192.168.1.0/25", "192.168.1.128", false)]
    [InlineData("0.0.0.0/0", "8.8.8.8", true)]
    [InlineData("0.0.0.0/0", "::1", false)]
    [InlineData("::/0", "2001:db8::1", true)]
    [InlineData("::/0", "8.8.8.8", false)]
    [InlineData("10.0.0.10-10.0.0.50", "10.0.0.10", true)]
    [InlineData("10.0.0.10-10.0.0.50", "10.0.0.50", true)]
    [InlineData("10.0.0.10-10.0.0.50", "10.0.0.51", false)]
    [InlineData("10.0.0.250 - 10.0.1.5", "10.0.1.0", true)]
    [InlineData("2001:db8::/32", "2001:db8:ffff::1", true)]
    [InlineData("2001:db8::/32", "2001:db9::1", false)]
    [InlineData("2001:db8::1/128", "2001:db8::1", true)]
    [InlineData("fe80::/10", "fe80::1%4", true)]
    // Windows reports IPv4 clients of a listener for both protocols in this form.
    [InlineData("10.0.0.0/8", "::ffff:10.1.2.3", true)]
    [InlineData("::ffff:10.1.2.3", "10.1.2.3", true)]
    public void Contains(string range, string address, bool expected)
    {
        Assert.True(AddressRange.TryParse(range, out var parsed, out var error), error);
        Assert.Equal(expected, parsed.Contains(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData(" 10.1.2.3/8 ", "10.0.0.0/8")]
    [InlineData("10.0.0.1-10.0.0.1", "10.0.0.1")]
    [InlineData("10.0.0.1 - 10.0.0.9", "10.0.0.1-10.0.0.9")]
    [InlineData("2001:DB8:0::1", "2001:db8::1")]
    [InlineData("2001:db8::ff/64", "2001:db8::/64")]
    public void Is_tidied(string typed, string tidy)
    {
        Assert.True(AddressRange.TryParse(typed, out var range, out _));
        Assert.Equal(tidy, range.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("10.0.0")]
    [InlineData("10.0.0.256")]
    [InlineData("010.0.0.1")] // The parser would read this as 8.0.0.1.
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/")]
    [InlineData("10.0.0.0/255.0.0.0")]
    [InlineData("10.0.0.9-10.0.0.1")]
    [InlineData("10.0.0.1-::1")]
    [InlineData("10.0.0.*")]
    [InlineData("intranet.example.com")]
    [InlineData("::1/129")]
    public void Rejects_mistakes(string? text)
    {
        Assert.False(AddressRange.TryParse(text, out _, out var error));
        Assert.NotEmpty(error);
    }
}
