using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using Microsoft.Extensions.Logging;

namespace Ostrich.OpcUaSim;

public sealed class SimTelemetry(ILoggerFactory f) : TelemetryContextBase(f);

/// <summary>The OPC UA server with the simulated plant.</summary>
public sealed class SimServer(SimOptions options) : StandardServer
{
    public SimNodeManager? Nodes { get; private set; }

    protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
    {
        Nodes = new SimNodeManager(server, configuration, options);
        return new MasterNodeManager(server, configuration, null, Nodes);
    }

    protected override ServerProperties LoadServerProperties() => new()
    {
        ManufacturerName = "Ostrich",
        ProductName = "Ostrich OPC UA Simulator",
        ProductUri = "urn:ostrich:opcua-sim",
        SoftwareVersion = typeof(SimServer).Assembly.GetName().Version?.ToString(3) ?? "0",
        BuildNumber = "1",
        BuildDate = DateTime.UtcNow,
    };

    protected override void OnServerStarted(IServerInternal server)
    {
        base.OnServerStarted(server);
        server.SessionManager.ImpersonateUser += (session, args) =>
        {
            if (args.NewIdentity is UserNameIdentityToken t)
            {
                var pw = t.DecryptedPassword is null ? "" : System.Text.Encoding.UTF8.GetString(t.DecryptedPassword);
                if (t.UserName != options.User || pw != options.Password)
                    throw ServiceResultException.Create(StatusCodes.BadUserAccessDenied, "Invalid user name or password.");
                args.Identity = new UserIdentity(t);
            }
        };
    }

    /// <summary>Creates the configuration and certificate, and starts listening.</summary>
    public static async Task<(ApplicationInstance App, SimServer Server)> StartAsync(SimOptions options, ILoggerFactory loggers, CancellationToken ct = default)
    {
        var telemetry = new SimTelemetry(loggers);
        var app = new ApplicationInstance(telemetry) { ApplicationName = "Ostrich OPC UA Simulator", ApplicationType = ApplicationType.Server };
        var certs = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            $"CN=Ostrich OPC UA Simulator, O=Ostrich, DC={Environment.MachineName}", CertificateStoreType.Directory, options.PkiDirectory);
        certs = [.. certs.Where(c => c.CertificateType == null || c.CertificateType == ObjectTypeIds.RsaSha256ApplicationCertificateType)];
        await app.Build($"urn:{Environment.MachineName}:Ostrich:OpcUaSim", "urn:ostrich:opcua-sim")
            .AsServer([$"opc.tcp://{Environment.MachineName}:{options.Port}/"])
            .AddUnsecurePolicyNone()
            .AddSignPolicies()
            .AddSignAndEncryptPolicies()
            .AddUserTokenPolicy(UserTokenType.Anonymous)
            .AddUserTokenPolicy(UserTokenType.UserName)
            .SetMaxSubscriptionCount(200)
            .AddSecurityConfiguration(certs, options.PkiDirectory)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync(ct);
        if (!await app.CheckApplicationInstanceCertificatesAsync(false, null, ct))
            throw new InvalidOperationException("Could not create the simulator's certificate.");
        var server = new SimServer(options);
        await app.StartAsync(server);
        return (app, server);
    }
}
