namespace Ostrich.Core.Protocol;

/// <summary>OPC UA connection settings of a data source, stored in source.settings (jsonb).</summary>
public sealed class OpcUaSettings
{
    public string SecurityMode { get; set; } = "SignAndEncrypt";      // None | Sign | SignAndEncrypt
    public string SecurityPolicy { get; set; } = "Basic256Sha256";    // None | Basic256Sha256 | Aes128_Sha256_RsaOaep | Aes256_Sha256_RsaPss
    public string Authentication { get; set; } = "Anonymous";         // Anonymous | Username
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int PublishingIntervalMs { get; set; } = 1000;
    public int SessionTimeoutMs { get; set; } = 60000;
    public int MaxItemsPerSubscription { get; set; } = 5000;
    public bool AutoAcceptServerCertificate { get; set; }
    /// <summary>SHA-1 thumbprints of server certificates an engineer trusted in the web interface.</summary>
    public List<string> TrustedCertificates { get; set; } = [];

    public static readonly string[] SecurityModes = ["None", "Sign", "SignAndEncrypt"];
    public static readonly string[] SecurityPolicies = ["None", "Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss"];
}
