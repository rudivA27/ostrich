namespace Ostrich.Collector;

/// <summary>
/// Collector settings, from %ProgramData%\Ostrich\collector.json (written by the installer),
/// appsettings.json or OSTRICH_ environment variables.
/// </summary>
public sealed class CollectorOptions
{
    /// <summary>Address of the Ostrich Server web interface, e.g. http://historian01:5080/.</summary>
    public string ServerUrl { get; set; } = "http://localhost:5080/";
    /// <summary>Name shown in the web interface; defaults to the computer name.</summary>
    public string Name { get; set; } = Environment.MachineName;
    /// <summary>Folder for the key, certificates, cached configuration and the disk buffer.</summary>
    public string DataDirectory { get; set; } = DefaultDataDirectory;
    /// <summary>Most disk space the store-and-forward buffer may use.</summary>
    public long BufferMaxBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    /// <summary>Stop buffering when the disk has less free space than this.</summary>
    public long BufferMinFreeBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    /// <summary>How often the collector asks the server for configuration changes.</summary>
    public TimeSpan ConfigPollInterval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan StatusInterval { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Largest number of values per upload.</summary>
    public int BatchSize { get; set; } = 20_000;
    /// <summary>Longest time values wait before they are uploaded.</summary>
    public TimeSpan BatchDelay { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>Write a Bad_Shutdown marker for every tag when the service stops.</summary>
    public bool WriteShutdownMarkers { get; set; } = true;

    public static string DefaultDataDirectory =>
        Environment.GetEnvironmentVariable("OSTRICH_DATA")
        ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ostrich")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ostrich"));

    public string CollectorDirectory => Path.Combine(DataDirectory, "collector");
    public string BufferDirectory => Path.Combine(CollectorDirectory, "buffer");
    public string PkiDirectory => Path.Combine(CollectorDirectory, "pki");
    public string KeyFile => Path.Combine(CollectorDirectory, "collector.key");
    public string ConfigCacheFile => Path.Combine(CollectorDirectory, "config-cache.json");
}

public static class CollectorInfo
{
    public static string Version { get; } = typeof(CollectorInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
