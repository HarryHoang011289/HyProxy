using System.Net;
using System.Net.Sockets;
using MaxMind.Db;
using ReverseProxy.Hosting;

namespace ReverseProxy.Access;

/// <summary>Offline IP locations from the bundled or locally verified user-country snapshot.</summary>
internal static class CountryDatabase
{
    // One immutable in-memory reader for the process. No file handles, network calls or per-IP cache.
    private static readonly Lazy<CountryFile> Bundled = new(() => CountryFile.Open(null));
    private static CountryFile? _active;
    private static CountryFile Database => _active ?? Bundled.Value;

    // Pin the data before either listener starts, even if the first request comes much later.
    internal static void Configure(AppPaths paths) => _active = CountryFile.Open(paths);
    public static CountryVersion Version => Database.Version;

    // Keep the supported codes stable across data updates, including the source's AC, AN, TA and XK.
    public static IReadOnlyList<string> Codes { get; } = """
        AC AD AE AF AG AI AL AM AN AO AQ AR AS AT AU AW AX AZ BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ
        CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR
        GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP
        KE KG KH KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT
        MU MV MW MX MY MZ NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY QA RE RO RS RU RW
        SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ TA TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ
        UA UG UM US UY UZ VA VC VE VG VI VN VU WF WS XK YE YT ZA ZM ZW
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static bool IsSupported(string code) =>
        code.Length == 2 && code.All(char.IsAsciiLetter) && Codes.Contains(code, StringComparer.OrdinalIgnoreCase);

    public static string? Find(IPAddress client)
    {
        try
        {
            return Database.Reader?.Find<Location>(AddressRange.Normalize(client))?.Code;
        }
        catch (Exception ex) when (ex is InvalidDatabaseException or DeserializationException)
        {
            return null;
        }
    }

    /// <summary>Which trusted countries occur anywhere inside the checked client address list?</summary>
    internal static HashSet<string> Reachable(IReadOnlyList<string> allowedClients, IReadOnlySet<string> wanted) =>
        Reachable(Database.Reader, allowedClients, wanted);

    internal static HashSet<string> Reachable(Reader? reader, IReadOnlyList<string> allowedClients, IReadOnlySet<string> wanted)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (reader is null || wanted.Count == 0 || allowedClients.Count == 0)
        {
            return found;
        }

        foreach (var (family, first, last) in AddressRange.Merged(allowedClients))
        {
            var bits = family == AddressFamily.InterNetwork ? 32 : 128;
            var current = first;
            while (true)
            {
                var ip = AddressRange.FromNumber(current, family);
                UInt128 end;
                if (ip.IsIPv4MappedToIPv6)
                {
                    // Mapped clients are checked against IPv4 ranges only, even with an IPv6 /0.
                    end = current | uint.MaxValue;
                }
                else
                {
                    // The prefix covers the whole matching network, even when its country is unknown.
                    var code = reader.Find<Location>(ip, out var prefix)?.Code;
                    if (code is not null && wanted.Contains(code) && found.Add(code) && found.Count == wanted.Count)
                    {
                        return found;
                    }

                    if (prefix < 0 || prefix > bits)
                    {
                        throw new InvalidDataException("The country database returned an invalid network prefix.");
                    }

                    end = current | AddressRange.HostMask(bits - prefix);
                }

                // Check before adding one so a network ending at the maximum IPv6 address cannot wrap.
                if (end >= last)
                {
                    break;
                }

                current = end + 1;
            }
        }

        return found;
    }

    internal sealed class Location
    {
        [MapKey("country_code")]
        public string? Code { get; init; }
    }
}
