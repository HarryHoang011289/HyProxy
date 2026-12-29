namespace ReverseProxy.Hosting;

/// <summary>Where the proxy keeps its files: C:\ProgramData\ReverseProxy unless --data says otherwise.</summary>
public sealed class AppPaths(string data)
{
    public string Data { get; } = Path.GetFullPath(data);
    public string Config => Path.Combine(Data, "config.json");
    public string LastGoodConfig => Path.Combine(Data, "config.last-good.json");
    public string Backups => Path.Combine(Data, "backups");
    public string Password => Path.Combine(Data, "admin-password.json");
    public string TrafficLogs => Path.Combine(Data, "logs");

    public static string DefaultData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReverseProxy");
}
