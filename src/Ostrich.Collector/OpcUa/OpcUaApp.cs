using System.Security.Cryptography.X509Certificates;
using Opc.Ua;
using Opc.Ua.Configuration;

namespace Ostrich.Collector.OpcUa;

/// <summary>Bridges the OPC UA stack's logging to the host's.</summary>
public sealed class OpcTelemetry(ILoggerFactory loggerFactory) : TelemetryContextBase(loggerFactory);

/// <summary>
/// Creates OPC UA client configurations. All sources share one application certificate
/// (CN=Ostrich Collector, created on first start in the collector's pki folder), but each source
/// gets its own configuration object so it can trust server certificates on its own terms.
/// </summary>
public sealed class OpcUaApp(CollectorOptions options, ILoggerFactory loggerFactory)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public ITelemetryContext Telemetry { get; } = new OpcTelemetry(loggerFactory);

    public string ApplicationUri => $"urn:{Environment.MachineName}:Ostrich:Collector";

    /// <param name="accept">Decides whether to trust a server certificate the trust list does not hold.</param>
    public async Task<ApplicationConfiguration> CreateAsync(Func<X509Certificate2, StatusCode, bool> accept, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var pki = options.PkiDirectory;
            var app = new ApplicationInstance(Telemetry)
            {
                ApplicationName = "Ostrich Collector",
                ApplicationType = ApplicationType.Client,
            };
            var certs = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                $"CN=Ostrich Collector, O=Ostrich, DC={Environment.MachineName}", CertificateStoreType.Directory, pki);
            // RSA only: ECC application certificates are not supported by every SCADA server.
            certs = [.. certs.Where(c => c.CertificateType == null || c.CertificateType == ObjectTypeIds.RsaSha256ApplicationCertificateType)];

            var config = await app
                .Build(ApplicationUri, "urn:ostrich:collector")
                .SetMaxStringLength(1024 * 1024)
                .SetMaxByteStringLength(4 * 1024 * 1024)
                .SetMaxArrayLength(65535)
                .SetMaxMessageSize(16 * 1024 * 1024)
                .SetOperationTimeout(60_000)
                .AsClient()
                .SetDefaultSessionTimeout(60_000)
                .SetMinSubscriptionLifetime(10_000)
                .AddSecurityConfiguration(certs, pki)
                .SetAutoAcceptUntrustedCertificates(false)
                .SetRejectSHA1SignedCertificates(true)
                .SetMinimumCertificateKeySize(2048)
                .CreateAsync(ct);

            if (!await app.CheckApplicationInstanceCertificatesAsync(false, null, ct))
                throw new InvalidOperationException("The collector's OPC UA application certificate is not valid.");

            config.CertificateValidator.CertificateValidation += (_, e) =>
            {
                if (e.Error.StatusCode == StatusCodes.BadCertificateUntrusted && accept(e.Certificate, e.Error.StatusCode))
                    e.Accept = true;
            };
            return config;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Thumbprint and subject of the collector's own certificate (to trust it on WinCC or Ignition).</summary>
    public async Task<(string Thumbprint, string Subject)?> OwnCertificateAsync()
    {
        try
        {
            using var store = CertificateStoreIdentifier.CreateStore(CertificateStoreType.Directory, Telemetry);
            store.Open(Path.Combine(options.PkiDirectory, "own"), false);
            var all = await store.EnumerateAsync();
            var c = all.FirstOrDefault();
            return c is null ? null : (c.Thumbprint, c.Subject);
        }
        catch
        {
            return null;
        }
    }
}
