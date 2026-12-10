namespace Ostrich.OpcUaSim;

public sealed class SimOptions
{
    public int Port { get; set; } = 4841;
    /// <summary>Process lines to simulate (8 tags each).</summary>
    public int Lines { get; set; } = 5;
    /// <summary>Extra analogue tags under Bulk/ for load tests.</summary>
    public int Bulk { get; set; }
    public int RateMs { get; set; } = 1000;
    public string User { get; set; } = "ostrich";
    public string Password { get; set; } = "ostrich";
    public string PkiDirectory { get; set; } = Path.Combine(
        OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) : Path.GetTempPath(),
        "Ostrich", "opcua-sim", "pki");

    public const string NamespaceUri = "urn:ostrich:opcua-sim";

    public static SimOptions Parse(string[] args)
    {
        var o = new SimOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--port": o.Port = int.Parse(Next()); break;
                case "--lines": o.Lines = int.Parse(Next()); break;
                case "--bulk": o.Bulk = int.Parse(Next()); break;
                case "--rate": o.RateMs = int.Parse(Next()); break;
                case "--user": o.User = Next(); break;
                case "--password": o.Password = Next(); break;
                case "--pki": o.PkiDirectory = Next(); break;
                case "-h" or "--help":
                    Console.WriteLine("""
                        Ostrich OPC UA simulator: a test OPC UA server with simulated plant tags.

                        Usage: ostrich-opcua-sim [--port 4841] [--lines 5] [--bulk 0] [--rate 1000]
                                                 [--user ostrich --password ostrich] [--pki <dir>]

                          --lines   process lines to simulate, 8 tags each (level, temperature, flow,
                                    pump running/speed, totaliser, mode, batch id)
                          --bulk    extra analogue tags for load tests (Bulk/Analog00001 ...)
                          --rate    update interval in milliseconds

                        Endpoint: opc.tcp://<this computer>:<port>/ with security None, Sign and
                        SignAndEncrypt (Basic256Sha256), anonymous or user name sign-in. Client
                        certificates are trusted automatically (this is a test tool).
                        """);
                    Environment.Exit(0);
                    break;
                default: throw new ArgumentException($"Unknown option {args[i]} (try --help)");
            }
        }
        return o;
    }
}
