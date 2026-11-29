using frontend.Services;
using System.Security.Cryptography;
using System.ServiceProcess;

static void Reject(Action action)
{
    try { action(); }
    catch (IOException) { return; }
    throw new Exception("Invalid legacy migration package was accepted.");
}

const string version = "3.0.0";
const string name = "BigBrother-3.0.0-Client-Setup.exe";
byte[] content = [42, 2, 5, 76];
var update = new ClientUpdate(version, name, $@"\\server\share\{name}", content.Length,
    Convert.ToHexStringLower(SHA256.HashData(content)));
update.Validate();
BridgeSetup.RequirePublishedName(update);
BridgeSetup.RequireContent(new MemoryStream(content), update);
BridgeSetup.RequireIdentity("BigBrother Client  ", "BigBrother Client Setup  ", "3.0.0  ", version);
foreach (var wrong in new[] { name.Replace("Setup", "Update"), name.Replace("Client", "Server"), name.Replace(version, "3.0.1") })
{
    Reject(() => BridgeSetup.RequirePublishedName(update with { File = wrong }));
    Reject(() => BridgeSetup.RequirePublishedName(update with { Location = $@"Z:\updates\{wrong}" }));
}
Reject(() => BridgeSetup.RequireIdentity("BigBrother Client Update", "BigBrother Client Update Setup", version, version));
Reject(() => BridgeSetup.RequireIdentity("BigBrother Client", "BigBrother Client", version, version));
Reject(() => BridgeSetup.RequireIdentity("BigBrother Server", "BigBrother Server Setup", version, version));
Reject(() => BridgeSetup.RequireIdentity("BigBrother Client", "BigBrother Client Setup", "2.2.0", version));
Reject(() => BridgeSetup.RequireIdentity(null, null, null, version));
Reject(() => BridgeSetup.RequireContent(new MemoryStream([0, 0, 0, 0]), update));
Reject(() => BridgeSetup.RequireContent(new MemoryStream(content[..2]), update));
Reject(() => BridgeSetup.RequireContent(new MemoryStream([.. content, 0]), update));
foreach (var (mode, expected) in new[] {
    (ServiceStartMode.Automatic, "serviceautomatic,firewallautomatic"),
    (ServiceStartMode.Manual, "servicemanual"),
    (ServiceStartMode.Disabled, "servicemanual")
})
{
    if (BridgeSetup.Tasks(mode, false) != expected || BridgeSetup.Tasks(mode, true) != expected + ",startclientservice")
        throw new Exception("Migration lost the previous Windows startup or running state.");
}
Console.WriteLine("PASS: legacy bridge publication identity, package length and SHA-256, setup product version and service startup modes.");
