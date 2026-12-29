using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ReverseProxy.Admin;
using ReverseProxy.Config;

namespace ReverseProxy.Tests;

/// <summary>Runs the real program in a process of its own.</summary>
public sealed class CommandLineTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private async Task<(int Code, string Output, string Error)> RunAsync(string arguments, string? input = null)
    {
        var program = Path.ChangeExtension(typeof(ConfigStore).Assembly.Location, ".dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{program}\" {arguments} --data \"{_folder.Path}\"")
        {
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output, await error);
    }

    [Fact]
    public async Task Country_database_updates_verify_before_replacement_and_can_be_reset()
    {
        var original = await RunAsync("country-db");
        Assert.Equal(0, original.Code);
        var metadata = JsonNode.Parse(original.Output)!;
        Assert.Equal("Bundled", (string?)metadata["source"]);
        var sha = metadata["sha256"]!.GetValue<string>();
        var path = Path.Combine(_folder.Path, "candidate data.mmdb");
        var command = $"country-db --file \"{path}\"";
        Assert.Equal(2, (await RunAsync(command)).Code);
        Assert.Equal(2, (await RunAsync(command + " --sha256 not-hex")).Code);
        using (var bundled = typeof(ConfigStore).Assembly.GetManifestResourceStream("user-country.mmdb")!)
        using (var destination = File.Create(path))
        {
            await bundled.CopyToAsync(destination, TestContext.Current.CancellationToken);
        }

        var success = await RunAsync(command + " --sha256 " + sha.ToUpperInvariant());
        Assert.True(success.Code == 0, success.Error);
        Assert.Contains("Restart", success.Output);
        var installed = await RunAsync("country-db");
        Assert.Equal(0, installed.Code);
        Assert.Contains("Local update", installed.Output);
        Assert.Contains(sha, installed.Output);
        Assert.False(File.Exists(_folder.Paths.Config));
        var invalid = "invalid MMDB"u8.ToArray();
        File.WriteAllBytes(path, invalid);
        var mismatch = await RunAsync(command + " --sha256 " + sha);
        Assert.Equal(1, mismatch.Code);
        Assert.Contains("does not match", mismatch.Error);
        var malformed = await RunAsync(command + " --sha256 " + Convert.ToHexString(SHA256.HashData(invalid)));
        Assert.Equal(1, malformed.Code);
        Assert.Contains("Cannot use", malformed.Error);
        Assert.Equal(installed.Output, (await RunAsync("country-db")).Output);

        var package = Path.Combine(_folder.Path, "country-db.bin");
        using (var stream = File.OpenWrite(package))
        {
            stream.WriteByte(0);
            stream.SetLength(64);
        }

        var corrupted = await RunAsync("country-db");
        Assert.Equal(1, corrupted.Code);
        Assert.Contains("could not be verified", corrupted.Output);
        Assert.Equal(0, (await RunAsync("country-db-reset")).Code);
        Assert.Equal(original.Output, (await RunAsync("country-db")).Output);
    }

    [Fact]
    public async Task Init_writes_the_first_config_and_never_overwrites_it()
    {
        Assert.Equal(0, (await RunAsync("init --allow \"10.0.0.0/8, 192.168.1.20\" --http-port 8080 --https-port 0 --admin-port 9901 --address 10.0.0.5")).Code);
        Assert.True(ConfigJson.TryRead(File.ReadAllBytes(_folder.Paths.Config), out var config, out _));
        Assert.Equal(["127.0.0.1", "::1", "10.0.0.0/8", "192.168.1.20"], config.AllowedClients);
        Assert.Equal(new ListenSettings { Address = "10.0.0.5", HttpPort = 8080, HttpsPort = null, AdminPort = 9901 }, config.Listen);

        var before = File.ReadAllText(_folder.Paths.Config);
        var again = await RunAsync("init --http-port 1234");
        Assert.Equal(0, again.Code);
        Assert.Contains("stays as it is", again.Output);
        Assert.Equal(before, File.ReadAllText(_folder.Paths.Config));
    }

    [Fact]
    public async Task Init_refuses_to_replace_missing_settings_with_defaults_on_an_existing_installation()
    {
        File.WriteAllText(_folder.Paths.LastGoodConfig, """{"listen":{"httpPort":8081}}""");
        var result = await RunAsync("init");
        Assert.Equal(1, result.Code);
        Assert.Contains("Restore", result.Error);
        Assert.False(File.Exists(_folder.Paths.Config));
        Assert.Contains("8081", File.ReadAllText(_folder.Paths.LastGoodConfig));

        Directory.CreateDirectory(_folder.Paths.Backups);
        File.Delete(_folder.Paths.LastGoodConfig);
        Assert.Equal(1, (await RunAsync("init")).Code);
        Assert.False(File.Exists(_folder.Paths.Config));
    }

    [Theory]
    [InlineData("init --allow 10.0.0", "allowedClients[2]")]
    [InlineData("init --http-port abc", "listen.httpPort")]
    [InlineData("init --address 10.0.0.0/8", "listen.address")]
    public async Task Init_explains_mistakes_and_writes_nothing(string arguments, string expected)
    {
        var result = await RunAsync(arguments);
        Assert.Equal(1, result.Code);
        Assert.Contains(expected, result.Error);
        Assert.False(File.Exists(_folder.Paths.Config));
    }

    [Fact]
    public async Task Check_finds_mistakes_in_the_config()
    {
        Assert.Equal(1, (await RunAsync("check")).Code);
        File.WriteAllText(_folder.Paths.Config, "{}");
        Assert.Equal(0, (await RunAsync("check")).Code);
        File.WriteAllText(_folder.Paths.Config, """{ "sites": [{ "name": "x" }] }""");
        var result = await RunAsync("check");
        Assert.Equal(1, result.Code);
        Assert.Contains("sites[0].hosts", result.Error);
    }

    [Fact]
    public async Task Show_prints_plain_json_for_scripts()
    {
        File.WriteAllText(_folder.Paths.Config, """
            {
              // The installer's PowerShell can't read comments, so this command leaves them out.
              "listen": { "address": "10.0.0.5", "httpsPort": 0, },
              "rules": [{ "name": "“Büro” only", "action": "allow" }],
            }
            """);
        var result = await RunAsync("show");
        Assert.Equal(0, result.Code);
        Assert.True(System.Text.Ascii.IsValid(result.Output)); // Survives any console character set.
        var config = JsonNode.Parse(result.Output)!; // Fails on comments and trailing commas.
        Assert.Equal("“Büro” only", (string?)config["rules"]![0]!["name"]);
        var listen = config["listen"]!;
        Assert.Equal(("10.0.0.5", 80, null, 9900), ((string?)listen["address"], (int?)listen["httpPort"], (int?)listen["httpsPort"], (int?)listen["adminPort"]));

        File.WriteAllText(_folder.Paths.Config, "{ \"nonsense\": 1 }");
        result = await RunAsync("show");
        Assert.Equal((1, ""), (result.Code, result.Output));
        Assert.Contains("nonsense", result.Error);
    }

    [Fact]
    public async Task The_password_can_be_set_by_a_script()
    {
        Assert.Equal(1, (await RunAsync("set-password", "short\n")).Code);
        Assert.False(new AdminPassword(_folder.Paths).IsSet);
        Assert.Equal(0, (await RunAsync("set-password", "Grüße an alle 123\r\n")).Code);
        Assert.True(new AdminPassword(_folder.Paths).Verify("Grüße an alle 123"));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("init --allow")]
    [InlineData("--port 80")]
    public async Task Unknown_input_shows_the_help(string arguments)
    {
        // Appending --data gives "--allow" a value in the second case, which then isn't an address.
        var result = await RunAsync(arguments);
        Assert.NotEqual(0, result.Code);
        Assert.NotEmpty(result.Error);
    }
}
