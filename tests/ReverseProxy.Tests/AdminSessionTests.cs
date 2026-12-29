using ReverseProxy.Admin;

namespace ReverseProxy.Tests;

public sealed class AdminSessionTests : IDisposable
{
    private const string Right = "correct horse battery";
    private readonly TestFolder _folder = new();
    private readonly ManualTime _time = new("2026-03-10T12:00:00Z");
    private readonly AdminPassword _password;
    private readonly AdminSessions _sessions;

    public AdminSessionTests()
    {
        _password = new AdminPassword(_folder.Paths);
        _sessions = new AdminSessions(_password, _time);
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Without_a_password_nobody_gets_in()
    {
        Assert.False(_password.IsSet);
        Assert.Null((await _sessions.SignInAsync("")).Key);
        Assert.False(_sessions.IsValid(""));
    }

    [Fact]
    public async Task Only_the_right_password_opens_a_session()
    {
        _password.Set(Right);
        Assert.Null((await _sessions.SignInAsync(Right + " ")).Key);
        var key = (await _sessions.SignInAsync(Right)).Key;
        Assert.True(_sessions.IsValid(key!));
        Assert.False(_sessions.IsValid(key + "0"));
        _sessions.End(key!);
        Assert.False(_sessions.IsValid(key!));
    }

    [Fact]
    public void The_password_itself_is_not_stored()
    {
        _password.Set(Right);
        var first = File.ReadAllText(_folder.Paths.Password);
        Assert.DoesNotContain(Right, first);
        _password.Set(Right);
        Assert.NotEqual(first, File.ReadAllText(_folder.Paths.Password)); // salted
    }

    [Theory]
    [InlineData("short")]
    [InlineData("aaaaaaaaaaaaaaaa")]
    public void Weak_passwords_are_rejected(string password) => Assert.NotNull(AdminPassword.FindProblem(password));

    [Fact]
    public async Task Guessing_is_slowed_down()
    {
        _password.Set(Right);
        for (var i = 0; i < 4; i++)
        {
            Assert.Null((await _sessions.SignInAsync("wrong")).Wait);
        }

        Assert.NotNull((await _sessions.SignInAsync("wrong")).Wait);
        var locked = await _sessions.SignInAsync(Right);
        Assert.Null(locked.Key);
        Assert.Equal(TimeSpan.FromMinutes(1), locked.Wait);

        _time.Now += TimeSpan.FromMinutes(1);
        Assert.NotNull((await _sessions.SignInAsync(Right)).Key);
    }

    [Fact]
    public async Task Sign_in_and_password_checks_share_a_lockout_only_for_the_same_normalized_account()
    {
        _password.Set(Right);
        Assert.True(_sessions.Accounts.Add("ops", "a separate account password"));
        for (var i = 0; i < 4; i++)
        {
            Assert.Null((await _sessions.SignInAsync("wrong", " OPS ")).Wait);
        }

        // Using another account cannot clear the first one's failures.
        Assert.NotNull((await _sessions.SignInAsync(Right)).Key);
        Assert.Equal(TimeSpan.FromMinutes(1), (await _sessions.CheckAsync("ops", "wrong")).Wait);
        Assert.NotNull((await _sessions.SignInAsync(Right)).Key);
        Assert.NotNull((await _sessions.SignInAsync("a separate account password", "Ops")).Wait);
        _time.Now += TimeSpan.FromMinutes(1);
        Assert.NotNull((await _sessions.SignInAsync("a separate account password", "ops")).Key);
    }

    [Fact]
    public async Task Unknown_names_get_the_same_limits_and_quiet_failure_counters_expire()
    {
        _password.Set(Right);
        for (var i = 0; i < 4; i++)
        {
            Assert.Null((await _sessions.SignInAsync("wrong")).Wait);
            Assert.Null((await _sessions.SignInAsync("wrong", "missing")).Wait);
        }
        Assert.Equal(TimeSpan.FromMinutes(1), (await _sessions.SignInAsync("wrong", "missing")).Wait);
        Assert.Null((await _sessions.SignInAsync("wrong", "different")).Wait);
        _time.Now += TimeSpan.FromMinutes(15);
        Assert.Null((await _sessions.SignInAsync("wrong")).Wait);
    }

    [Fact]
    public async Task Changing_names_cannot_exceed_the_global_check_budget()
    {
        // No password file is needed to exercise admission to the verification step.
        for (var i = 0; i < 30; i++)
        {
            Assert.Null((await _sessions.SignInAsync("wrong", $"name{i}")).Wait);
        }

        _time.Now += TimeSpan.FromSeconds(50);
        Assert.Equal(TimeSpan.FromSeconds(10), (await _sessions.SignInAsync("wrong", "another")).Wait);
        _time.Now += TimeSpan.FromSeconds(10);
        Assert.Null((await _sessions.SignInAsync("wrong", "another")).Wait);
    }

    [Fact]
    public void A_session_ends_after_an_hour_without_use_and_after_half_a_day_in_any_case()
    {
        _password.Set(Right);
        var key = _sessions.Start();
        _time.Now += TimeSpan.FromMinutes(61);
        Assert.False(_sessions.IsValid(key));

        key = _sessions.Start();
        for (var i = 0; i < 12; i++)
        {
            _time.Now += TimeSpan.FromMinutes(59);
            Assert.True(_sessions.IsValid(key));
        }

        _time.Now += TimeSpan.FromMinutes(12); // exactly 12 hours since sign-in
        Assert.False(_sessions.IsValid(key));
    }

    [Fact]
    public void Setting_a_new_password_ends_all_sessions()
    {
        _password.Set(Right);
        var key = _sessions.Start();
        new AdminPassword(_folder.Paths).Set("another good password"); // as set-password does, in another process
        Assert.False(_sessions.IsValid(key));
    }
}
