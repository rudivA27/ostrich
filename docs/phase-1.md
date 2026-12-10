# Phase 1: OPC UA collector MVP

Goal: the collector logs real OPC UA data (WinCC, Ignition) into TimescaleDB, configured from the
web interface, with no data lost when the network or the server is down.

## Deliverables

- [x] Collector (Windows service) talks to the Ostrich Server over HTTP, never to the database: enrol, approval in the web interface, configuration pull, value upload, status reports, command channel for browsing
- [x] OPC UA client (OPC Foundation .NET Standard 1.5.378): security None / Sign / SignAndEncrypt, anonymous or user name, server certificate trust from the web interface, reconnect with back-off, source timestamps and status codes kept
- [x] Filtering per tag: exception deviation + swinging-door compression with heartbeat (CompMax), on-change for booleans, strings and step tags, "all" mode; quality changes always stored
- [x] Gap markers: `Bad_NoCommunication` when a connection or subscription is lost, `Bad_Shutdown` when the collector stops
- [x] Store-and-forward: values go to disk segment files whenever the server cannot be reached (default 20 GB cap, stops at 2 GB free disk), sent oldest first afterwards
- [x] Server: collector API, value writer (idempotent, replays ignored), configuration revision bumped by triggers so collectors only download on change
- [x] Web interface: approve/reject collectors, per-source connection status and rejected certificates, browse an OPC UA server and import tags (name prefix, signal type, range and unit from the server), last values on the Tags page, Trend page (zoom, live, stored values table)
- [x] OPC UA test server (`ostrich-opcua-sim`, optional in the installer) with a simulated plant
- [x] Installer 0.2.0: collector-only installs ask for the server address; optional test server
- [x] Tests: filters (incl. a property test of the error bound), wire format, OPC UA source against the simulator (plain and encrypted, server restart), collector API/ingest/trend against TimescaleDB; installer CI collects from the test server on Windows Server 2025
- [ ] Trial against a real WinCC and Ignition server on site

## Quick start (one PC)

1. Run `OstrichSetup-0.2.0.exe`, tick **OPC UA test server** as well, and finish the installer.
2. Open <http://localhost:5080/> and create the administrator.
3. Start menu > Ostrich > **OPC UA test server** (leave the window open).
4. **Collectors**: the collector shows as *waiting for approval*. Click **Approve**.
5. **Sources** > Add: kind OPC UA, collector = this PC, endpoint `opc.tcp://localhost:4841`.
   For a first test choose security None and anonymous. For an encrypted test use SignAndEncrypt,
   Basic256Sha256, user name `ostrich` / `ostrich`.
6. The first time with security, the Collectors page shows the server's certificate as rejected.
   Check the thumbprint and click **Trust this certificate**.
7. **Sources** > **Browse and add tags**: open `Plant`, select `Line1`, choose a name prefix and
   signal type, **Add**.
8. **Trend**: pick a tag. Values appear within a few seconds.

## Connecting to WinCC and Ignition

Both use their built-in OPC UA servers. The collector's certificate must be trusted by the OPC UA
server, and the server's certificate trusted in Ostrich (step 6 above).

**Siemens WinCC (V7 / Professional / Unified):** needs the OPC UA server option (licence for
WinCC V7: *WinCC/Connectivity Pack* or the built-in OPC UA server in newer versions). Endpoint is
usually `opc.tcp://<wincc-pc>:4862`. After the collector first connects, move its certificate from
`rejected` to `trusted` in the WinCC OPC UA server's PKI folder (WinCC V7:
`C:\ProgramData\Siemens\CertificateStore\rejected` → `trusted`; check the manual of your version. Unified: certificate manager in
WinCC Unified Configuration / OPC UA server settings).

**Ignition:** Config > OPC UA > Server Settings: make sure *Expose Tag Providers* is on and the
endpoint is enabled (default `opc.tcp://<gateway>:62541`). After the first connection attempt
go to Config > OPC UA > Security > Server and **Trust** the "Ostrich Collector" certificate. Use an
Ignition user with read access (user name authentication), or allow anonymous.

## Notes and known limits

- The collector's own certificate and PKI folders are in `%ProgramData%\Ostrich\collector\pki`.
- Collector-to-server traffic is plain HTTP on the site network in this phase; HTTPS comes with
  sign-in in a later phase. OPC UA passwords are stored in the source settings in the database.
- The `counter` signal type logs every change (compression deviation 0) on purpose.
