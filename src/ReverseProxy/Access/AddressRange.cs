using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ReverseProxy.Access;

/// <summary>A single address, a CIDR block such as 10.0.0.0/8, or a range such as 10.0.0.10-10.0.0.50.</summary>
public readonly struct AddressRange
{
    private readonly AddressFamily _family;
    private readonly UInt128 _first;
    private readonly UInt128 _last;

    private AddressRange(AddressFamily family, UInt128 first, UInt128 last, string text)
    {
        (_family, _first, _last, Text) = (family, first, last, text);
    }

    /// <summary>The range in its tidiest form, for example 10.0.0.0/8 when 10.1.2.3/8 was typed.</summary>
    public string Text { get; }

    public bool Contains(IPAddress address)
    {
        address = Normalize(address);
        if (address.AddressFamily != _family)
        {
            return false;
        }

        var value = ToNumber(address);
        return value >= _first && value <= _last;
    }

    /// <summary>
    /// A listener for IPv4 and IPv6 reports IPv4 clients as ::ffff:10.0.0.5, and link-local
    /// addresses carry a network card number. Lists and logs use the plain address.
    /// </summary>
    public static IPAddress Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        return address is { AddressFamily: AddressFamily.InterNetworkV6, ScopeId: not 0 }
            ? new IPAddress(address.GetAddressBytes())
            : address;
    }

    public static bool TryParse(string? text, out AddressRange range, out string error)
    {
        range = default;
        error = $"\"{text}\" is not an address or range. Use 10.0.0.5, 10.0.0.0/24 or 10.0.0.10-10.0.0.50.";
        text = text?.Trim() ?? "";

        if (text.IndexOf('-') is > 0 and var dash)
        {
            if (!TryParseAddress(text[..dash].Trim(), out var from) || !TryParseAddress(text[(dash + 1)..].Trim(), out var to)
                || from.AddressFamily != to.AddressFamily)
            {
                return false;
            }

            var (first, last) = (ToNumber(from), ToNumber(to));
            if (first > last)
            {
                error = $"\"{text}\" runs backwards. Put the lower address first.";
                return false;
            }

            range = new(from.AddressFamily, first, last, first == last ? from.ToString() : $"{from}-{to}");
            return true;
        }

        if (text.IndexOf('/') is > 0 and var slash)
        {
            if (!TryParseAddress(text[..slash], out var network))
            {
                return false;
            }

            var bits = network.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            if (!int.TryParse(text.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) || prefix > bits)
            {
                error = $"In \"{text}\", the number after the slash must be from 0 to {bits}.";
                return false;
            }

            var hostMask = HostMask(bits - prefix);
            var first = ToNumber(network) & ~hostMask;
            range = new(network.AddressFamily, first, first | hostMask, $"{FromNumber(first, network.AddressFamily)}/{prefix}");
            return true;
        }

        if (!TryParseAddress(text, out var address))
        {
            return false;
        }

        range = new(address.AddressFamily, ToNumber(address), ToNumber(address), address.ToString());
        return true;
    }

    internal static AddressRange Parse(string entry) =>
        TryParse(entry, out var range, out var error) ? range : throw new FormatException(error);

    /// <summary>Combine overlapping entries of the same family before scanning their networks.</summary>
    internal static IEnumerable<(AddressFamily Family, UInt128 First, UInt128 Last)> Merged(IEnumerable<string> entries)
    {
        var ranges = entries.Select(Parse).OrderBy(range => range._family).ThenBy(range => range._first).ToArray();
        for (var i = 0; i < ranges.Length; i++)
        {
            var current = ranges[i];
            var last = current._last;
            while (i + 1 < ranges.Length && ranges[i + 1]._family == current._family && ranges[i + 1]._first <= last)
            {
                i++;
                last = UInt128.Max(last, ranges[i]._last);
            }

            yield return (current._family, current._first, last);
        }
    }

    // Shifting a 128-bit number by 128 would leave it unchanged, so /0 on IPv6 needs its own case.
    internal static UInt128 HostMask(int hostBits) =>
        hostBits == 128 ? UInt128.MaxValue : (UInt128.One << hostBits) - 1;

    internal static bool TryParseAddress(string text, out IPAddress address)
    {
        if (!IPAddress.TryParse(text, out var parsed) || text.Contains('%') || text.Contains('['))
        {
            address = IPAddress.None;
            return false;
        }

        address = Normalize(parsed);

        // The parser also accepts old notations such as "10.1" (10.0.0.1) and "010.0.0.1" (8.0.0.1).
        // In an access list those are far more likely to be mistakes.
        return parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() == text;
    }

    private static UInt128 ToNumber(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out var length);
        return length == 4 ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    internal static IPAddress FromNumber(UInt128 number, AddressFamily family)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, number);
        return new IPAddress(family == AddressFamily.InterNetwork ? bytes[12..] : bytes);
    }
}

/// <summary>A set of address ranges.</summary>
public sealed class AddressList
{
    private readonly AddressRange[] _ranges;

    private AddressList(AddressRange[] ranges) => _ranges = ranges;

    public bool Contains(IPAddress address)
    {
        foreach (var range in _ranges)
        {
            if (range.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    /// <exception cref="FormatException">An entry is invalid. <see cref="Config.ConfigCheck"/> reports those first.</exception>
    public static AddressList Parse(IEnumerable<string> entries) => new([.. entries.Select(AddressRange.Parse)]);
}
