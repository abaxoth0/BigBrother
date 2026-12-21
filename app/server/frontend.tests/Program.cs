using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using frontend.Services;
using frontend.Validation;

if (OperatingSystem.IsWindows() && args is ["--check-access", "operator" or "outsider", var report])
{
    try
    {
        await OperatorAccess.CheckAsync(args[1] == "operator");
        File.WriteAllText(report, "PASS");
    }
    catch (Exception error)
    {
        File.WriteAllText(report, error.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

ClientUpdatePublicationTests.Run();
ClientUpdateBundleTests.Run();

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task Reply(string name, string response, bool expectedRunning = false)
{
    using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var ipc = new IpcService(name);
    var request = ipc.GetServerStatusAsync();
    await pipe.WaitForConnectionAsync(timeout.Token);
    using var reader = new StreamReader(pipe, leaveOpen: true);
    Check(await reader.ReadLineAsync(timeout.Token) == "GET_SERVER_STATUS", "Unexpected command");
    Check(await reader.ReadLineAsync(timeout.Token) == "", "Missing request terminator");
    await pipe.WriteAsync(Encoding.UTF8.GetBytes(response), timeout.Token);
    await pipe.FlushAsync(timeout.Token);
    var result = await request;
    Check(result.IsRunning == expectedRunning, "Incorrect backend availability");
    if (expectedRunning)
    {
        Check(result.ConnectedClients == 2 && result.PendingCount == 1, "Incorrect client counts");
        Check(result.FiltrationEnabled && result.UptimeText == "1h 2m", "Incorrect status fields");
    }
}

var name = "BigBrother.Connectivity.Test." + Guid.NewGuid().ToString("N");
using var ipc = new IpcService(name);
Check(!(await ipc.GetServerStatusAsync()).IsRunning, "Missing pipe appeared connected");
const string value = "uptime:1h 2m:clients:2:pending:1:filtration:1";
var validReply = $"OK\n{Encoding.UTF8.GetByteCount(value)}\n{value}\n\n";
await Reply(name, validReply, true);
await Reply(name, "ERROR\n6\ndenied\n\n");
await Reply(name, "OK\n99\ninvalid\n\n");
await Reply(name, "OK\n7\ninvalid\n\n");
await Reply(name, $"OK\n{value.Length}\n{value}\nextra\n");

using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
    PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
{
    var watch = Stopwatch.StartNew();
    var request = ipc.GetServerStatusAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await pipe.WaitForConnectionAsync(timeout.Token);
    Check(!(await request).IsRunning, "Stalled pipe appeared connected");
    Check(watch.Elapsed < TimeSpan.FromSeconds(4), "Status request did not time out");
}
await Reply(name, validReply, true);
Check(!(await ipc.GetServerStatusAsync()).IsRunning, "Disconnected pipe appeared connected");
try
{
    await ipc.GetClientsAsync();
    throw new Exception("Disconnected client query returned a successful empty snapshot");
}
catch (IOException) { }
var fingerprint = new string('A', 64);
foreach (var (reply, expected) in new[]
{
    ($"OK\n64\n{fingerprint}\n\n", fingerprint),
    ("OK\n64\ninvalid\n\n", ""),
    ($"OK\n64\n{new string('G', 64)}\n\n", ""),
})
{
    using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var request = ipc.GetCertificateFingerprintAsync();
    await pipe.WaitForConnectionAsync(timeout.Token);
    using var reader = new StreamReader(pipe, leaveOpen: true);
    Check(await reader.ReadLineAsync(timeout.Token) == "GET_CERTIFICATE_FINGERPRINT", "Unexpected fingerprint command");
    Check(await reader.ReadLineAsync(timeout.Token) == "", "Missing request terminator");
    await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply), timeout.Token);
    await pipe.FlushAsync(timeout.Token);
    Check(await request == expected, "Invalid fingerprint reply accepted");
}
static async Task<T> WhitelistReply<T>(string name, Func<IpcService, Task<T>> action,
    string[] expectedRequest, string[] data, string status = "OK",
    (string[] Request, string[] Data, string Status)[]? followupReplies = null, Action<int>? recordExchange = null)
{
    using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var service = new IpcService(name);
    var request = Task.Run(() => action(service));
    await pipe.WaitForConnectionAsync(timeout.Token);
    using var reader = new StreamReader(pipe, leaveOpen: true);
    async Task SendReply(string[] expected, string[] values, string replyStatus)
    {
        foreach (var line in expected)
            Check(await reader.ReadLineAsync(timeout.Token) == line, "Unexpected whitelist request");
        Check(await reader.ReadLineAsync(timeout.Token) == "", "Missing whitelist request terminator");
        var response = replyStatus + "\n" + string.Concat(values.Select(v => $"{Encoding.UTF8.GetByteCount(v)}\n{v}\n")) + "\n";
        recordExchange?.Invoke(Encoding.UTF8.GetByteCount(string.Join("\n", expected) + "\n\n" + response));
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(response), timeout.Token);
        await pipe.FlushAsync(timeout.Token);
    }
    await SendReply(expectedRequest, data, status);
    foreach (var reply in followupReplies ?? [])
        await SendReply(reply.Request, reply.Data, reply.Status);
    return await request.WaitAsync(timeout.Token);
}

var registrationId = Guid.NewGuid().ToString();
var pendingRequest = new[] { "GET_PENDING", "16", "identity-details" };
var currentPending = await WhitelistReply(name, service => service.GetPendingAsync(), pendingRequest,
    ["identity-details", "alice", "[::1]", "1", registrationId, "192.0.2.1", fingerprint]);
Check(currentPending.Single().RegistrationId == registrationId && currentPending.Single().Address == "[::1]" &&
    currentPending.Single().ObservedAddress == "192.0.2.1" && currentPending.Single().KeyFingerprint == fingerprint,
    "Pending request identity or address lost");
await WhitelistReply(name, service => service.ApproveUserAsync("alice", registrationId),
    ["APPROVE", "5", "alice", "36", registrationId], []);
var target = await WhitelistReply(name, service => service.GetReplacementTargetAsync("alice"),
    ["GET_REPLACEMENT_TARGET", "5", "alice"], ["alice", "192.0.2.10", fingerprint, fingerprint]);
Check(target.Address == "192.0.2.10" && target.Revision == fingerprint, "Replacement target lost");
await WhitelistReply(name, async service => { await service.ReplaceRegistrationAsync("alice", registrationId, target.Revision); return true; },
    ["REPLACE_REGISTRATION", "5", "alice", "36", registrationId, "64", fingerprint], []);
var legacyPending = await WhitelistReply(name, service => service.GetPendingAsync(), pendingRequest, ["alice:127.0.0.1:1"]);
Check(legacyPending.Single().RegistrationId == null, "Legacy registration carried an ID");
await WhitelistReply(name, service => service.RejectUserAsync("alice"), ["REJECT", "5", "alice"], []);
// A failed read must never reach the editable-dialog callback.
var editor = new RecordingWhitelistDialog();
try
{
    await WhitelistReply(name, async service =>
    {
        await new WhitelistDocuments(service).OpenAsync(editor, "main", false, (_, _) => Task.CompletedTask);
        return true;
    }, ["GET_WHITELIST", "4", "main"], ["busy"], "ERROR");
    throw new Exception("Failed whitelist read opened an editor");
}
catch (IOException) { }
Check(editor.Opens == 0, "Failed load created a writable draft");
await WhitelistReply(name, async service =>
{
    await new WhitelistDocuments(service).OpenAsync(editor, "main", false, (_, _) => Task.CompletedTask);
    return true;
}, ["GET_WHITELIST", "4", "main"], []);
Check(editor.Opens == 1 && editor.Entries?.Count == 0, "Valid empty whitelist could not be edited");

var export = Path.GetTempFileName();
try
{
    File.WriteAllText(export, "original");
    using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
    using (var service = new IpcService(name))
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
    {
        var writing = new WhitelistDocuments(service).ExportAsync(export, ["main", "other"]);
        foreach (var list in new[] { "main", "other" })
        {
            await server.WaitForConnectionAsync(timeout.Token);
            using var reader = new StreamReader(server, leaveOpen: true);
            foreach (var field in new[] { "GET_WHITELIST", list.Length.ToString(), list, "" })
                Check(await reader.ReadLineAsync(timeout.Token) == field, "Unexpected export request");
            var reply = list == "main" ? "OK\n3\na.b\n\n" : "OK\n3\na.";
            await server.WriteAsync(Encoding.UTF8.GetBytes(reply), timeout.Token);
            await server.FlushAsync(timeout.Token);
            server.Disconnect();
        }
        try
        {
            await writing.WaitAsync(timeout.Token);
            throw new Exception("Incomplete export reported success");
        }
        catch (IOException) { }
    }
    Check(File.ReadAllText(export) == "original", "Failed export changed the previous file");
    await WhitelistReply(name, async service =>
    {
        await new WhitelistDocuments(service).ExportAsync(export, ["main"]);
        return true;
    }, ["GET_WHITELIST", "4", "main"], ["[3]", "example.com", "[0]!other.com"]);
    Check(File.ReadAllLines(export).SequenceEqual(["# Whitelist: main", "[3]", "example.com", "[0]!other.com", ""]), "Export retry failed");
    var (section, entries) = WhitelistDocuments.ReadSections(export).Single();
    var rules = WhitelistRules.Analyze(string.Join("\n", entries));
    Check(section == "main" && !rules.HasErrors && rules.Rules.Select(r => r.Priority).SequenceEqual([3, 0]),
        "Export and import changed the priority of an inherited or explicit rule");
    var combined = WhitelistRules.Analyze(string.Join("\n", entries) + "\n[2]!example.com", allowConflicts: true);
    Check(WhitelistRules.Test(combined, "example.com:443").Contains("Разрешён правилами (приоритет 3)"),
        "Imported list priority no longer wins against the lower priority exclusion");
    File.WriteAllLines(export, ["; comment", "[0]", "example.com:443"]);
    var plain = WhitelistDocuments.ReadSections(export).Single();
    Check(plain.Name == Path.GetFileNameWithoutExtension(export) &&
        plain.Entries.SequenceEqual(["; comment", "[0]", "example.com:443"]), "Plain import lost the file name or rules");
    File.WriteAllLines(export, ["# comment", "# Whitelist: first", "[10]", "*.example.com", "# Whitelist: empty",
        "# whitelist: invalid", "bad:65536", "# Whitelist: last", "sample.test"]);
    var sections = WhitelistDocuments.ReadSections(export).ToList();
    Check(sections.Select(s => s.Name).SequenceEqual(["first", "empty", "invalid", "last"]) &&
        sections[0].Entries[0] == "[10]" && sections[1].Entries.Count == 0 &&
        WhitelistRules.Analyze(string.Join("\n", sections[2].Entries)).HasErrors &&
        sections[3].Entries.Single() == "sample.test", "Section boundaries or validation changed during import");
}
finally { File.Delete(export); }

await WhitelistReply(name, async service =>
{
    await service.CommitWhitelistAsync("old", "new", false, ["a.b"]);
    return true;
}, ["EDIT_WHITELIST", "4", "edit", "3", "old", "3", "new", "3", "a.b"], []);
using (var bounded = new IpcService(name, commandTimeoutMs: 200))
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using (var stalled = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
    {
        var request = bounded.GetServerNameAsync();
        await stalled.WaitForConnectionAsync(deadline.Token);
        await stalled.WriteAsync("OK\n8\npartial"u8.ToArray(), deadline.Token);
        Check(await request.WaitAsync(deadline.Token) == "", "Incomplete command frame reported success");
    }
    using var healthy = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var retry = bounded.GetServerNameAsync();
    await healthy.WaitForConnectionAsync(deadline.Token);
    await healthy.WriteAsync("OK\n4\nroom\n\n"u8.ToArray(), deadline.Token);
    Check(await retry.WaitAsync(deadline.Token) == "room", "Incomplete command blocked the next request");
}

foreach (var enabled in new[] { false, true })
{
    var valueText = enabled ? "1" : "0";
    var verification = await WhitelistReply(name, service => service.GetPublicationVerificationAsync(),
        ["GET_PUBLICATION_VERIFICATION"], [valueText]);
    Check(verification == enabled, "Incorrect publication verification state");
    await WhitelistReply(name, async service =>
    {
        await service.SetPublicationVerificationAsync(enabled);
        return true;
    }, ["SET_PUBLICATION_VERIFICATION", "1", valueText], []);

    var state = await WhitelistReply(name, service => service.GetProcessBlacklistEnabledAsync(),
        ["GET_PROCESS_BLACKLIST_ENABLED"], [valueText]);
    Check(state == enabled, "Incorrect global blacklist state");

    await WhitelistReply(name, async service =>
    {
        await service.SetProcessBlacklistEnabledAsync(enabled);
        return true;
    }, ["SET_PROCESS_BLACKLIST_ENABLED", "1", valueText], []);
}

foreach (var (values, replyStatus) in new (string[], string)[]
         { ([], "OK"), (["false"], "OK"), (["0", "1"], "OK"), (["unknown command"], "ERROR") })
{
    try
    {
        await WhitelistReply(name, service => service.GetProcessBlacklistEnabledAsync(),
            ["GET_PROCESS_BLACKLIST_ENABLED"], values, replyStatus);
        throw new Exception("Unavailable blacklist setting appeared enabled or disabled");
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException) { }
}

var processSource = new[] { "[10]", "Игра*.exe", "!Игра Editor.exe" };
var processLines = await WhitelistReply(name, service => service.GetProcessBlacklistAsync(),
    ["GET_PROCESS_BLACKLIST"], processSource);
Check(processLines.SequenceEqual(processSource), "Process blacklist source changed in transit");

var saveProcessLines = new[] { "SAVE_PROCESS_BLACKLIST" }
    .Concat(processSource.SelectMany(line => new[] { Encoding.UTF8.GetByteCount(line).ToString(), line }))
    .ToArray();
await WhitelistReply(name, async service =>
{
    await service.SaveProcessBlacklistAsync(processSource);
    return true;
}, saveProcessLines, []);

try
{
    await WhitelistReply(name, async service =>
    {
        await service.SaveProcessBlacklistAsync(["*.exe"]);
        return true;
    }, ["SAVE_PROCESS_BLACKLIST", "5", "*.exe"], ["line 1: invalid rule"], "ERROR");
    throw new Exception("Process blacklist save failure ignored");
}
catch (IOException ex)
{
    Check(ex.Message.Contains("line 1"), "Process rule validation message lost");
}

foreach (var listCount in new[] { 1, 25, 100 })
{
    string[] entries = ["# notes", "[10]", "example.org", "!private.org", "example.org:443"];
    var names = Enumerable.Range(0, listCount).Select(index => $"list-{index}").ToArray();
    foreach (var legacy in new[] { true, false })
    {
        var metadata = legacy
            ? System.Text.Json.JsonSerializer.Serialize(names.Select(n => new { Name = n }))
            : System.Text.Json.JsonSerializer.Serialize(names.Select(n => new { Name = n, entryCount = 3 }));
        var exchanges = 0;
        var bytes = 0;
        var elapsed = Stopwatch.StartNew();
        var rows = await WhitelistReply(name, service => service.GetWhitelistsAsync(),
            ["GET_WHITELISTS_DETAILS"], [metadata], followupReplies: legacy
                ? names.Select(n => (new[] { "GET_WHITELIST", n.Length.ToString(), n }, entries, "OK")).ToArray() : [],
            recordExchange: size => { exchanges++; bytes += size; });
        Check(rows.Count == listCount && rows.All(row => row.EntryCount == 3), "Rule counts changed");
        Check(exchanges == (legacy ? 1 + listCount : 1), "Unexpected number of list refresh requests");
        Console.WriteLine($"List refresh ({(legacy ? "legacy" : "batched")}, {listCount} lists) {exchanges} requests, {bytes} bytes, {elapsed.Elapsed.TotalMilliseconds:F2} ms");
    }
}
Check((await WhitelistReply(name, service => service.GetWhitelistsAsync(),
    ["GET_WHITELISTS_DETAILS"], ["""[{"Name":"empty","entryCount":0}]"""])).Single().EntryCount == 0,
    "Zero count in metadata must not require another request");

var whitelists = await WhitelistReply(name, service => service.GetWhitelistsAsync(),
    ["GET_WHITELISTS_DETAILS"], ["""[{"Name":"Работа:основной","IsActive":true},{"Name":"Второй","IsActive":false}]"""], followupReplies:
    [
        (["GET_WHITELIST", Encoding.UTF8.GetByteCount("Работа:основной").ToString(), "Работа:основной"],
            ["; test", "; comment", "portquiz.net:{8000-9000}", "portquiz.net:{2000-3000|5432}", "!portquiz.net:50"], "OK"),
        (["GET_WHITELIST", "12", "Второй"], ["  # comment", "\t; comment"], "OK")
    ]);
Check(whitelists.Count == 2 && whitelists[0].Name == "Работа:основной" &&
    whitelists[0].EntryCount == 3 && whitelists[1].EntryCount == 0 &&
    whitelists[0].IsActive && !whitelists[1].IsActive,
    "Whitelist table must count parsed rules instead of the backend's raw entry totals");
Check((await WhitelistReply(name, service => service.GetWhitelistsAsync(),
    ["GET_WHITELISTS_DETAILS"], ["""[{"Name":"empty","IsActive":false}]"""], followupReplies:
    [(["GET_WHITELIST", "5", "empty"], [], "OK")])).Single().EntryCount == 0,
    "Empty whitelist must show zero rules");
try
{
    await WhitelistReply(name, service => service.GetWhitelistsAsync(),
        ["GET_WHITELISTS_DETAILS"], ["""[{"Name":"ports","IsActive":false}]"""], followupReplies:
        [(["GET_WHITELIST", "5", "ports"], ["load failed"], "ERROR")]);
    throw new Exception("Failed entry load accepted as a zero rule count");
}
catch (IOException) { }

var defaultPriorityRows = await WhitelistReply(name, service => service.GetWhitelistsAsync(),
    ["GET_WHITELISTS_DETAILS"], ["""[{"Name":"priority","IsActive":true}]"""],
    followupReplies: [(["GET_WHITELIST", "8", "priority"], ["# comment", "[10]", "github.com", "[0]!gist.github.com"], "OK")]);
Check(defaultPriorityRows.Single().EntryCount == 2, "Default priority declaration must not count as a whitelist rule");
var temporaryRows = await WhitelistReply(name, service => service.GetWhitelistsAsync(),
    ["GET_WHITELISTS_DETAILS"],
    ["""[{"Name":"temporary","IsActive":true,"temporary":{"durationSeconds":600,"remainingSeconds":1200,"autoDelete":true}}]"""],
    followupReplies: [(["GET_WHITELIST", "9", "temporary"], ["example.com"], "OK")]);
Check(temporaryRows.Single() is { IsTemporary: true, TimerIsRunning: true, Temporary.DurationSeconds: 600, Temporary.AutoDelete: true } &&
    temporaryRows[0].RemainingSeconds > 1195 && temporaryRows[0].RemainingSeconds <= 1200,
    "Temporary timer metadata or countdown above initial duration lost");
foreach (var command in new[] {
    (Name: "CREATE_TEMPORARY_WHITELIST", Args: new[] { "temporary", "900", "0" }),
    (Name: "UPDATE_WHITELIST_TIMER", Args: new[] { "temporary", "1200", "unchanged", "1" }),
    (Name: "UPDATE_WHITELIST_TIMER", Args: new[] { "temporary", "600", "1200", "0" }),
    (Name: "RESET_WHITELIST_TIMERS", Args: new[] { "temporary" }),
    (Name: "SET_SAVE_TEMPORARY_WHITELIST_STATE", Args: new[] { "1" })
})
{
    var expected = new[] { command.Name }.Concat(command.Args.SelectMany(arg => new[] { Encoding.UTF8.GetByteCount(arg).ToString(), arg })).ToArray();
    await WhitelistReply(name, service => service.TemporaryWhitelistCommandAsync(command.Name, command.Args), expected, []);
}
Check((await WhitelistReply(name, service => service.TemporaryWhitelistCommandAsync("GET_SAVE_TEMPORARY_WHITELIST_STATE"),
    ["GET_SAVE_TEMPORARY_WHITELIST_STATE"], ["1"])).Single() == "1", "Timer persistence preference lost");
try
{
    await WhitelistReply(name, service => service.TemporaryWhitelistCommandAsync("RESET_WHITELIST_TIMERS", "gone"),
        ["RESET_WHITELIST_TIMERS", "4", "gone"], ["missing whitelist"], "ERROR");
    throw new Exception("Timer command failure ignored");
}
catch (IOException ex) { Check(ex.Message == "missing whitelist", "Timer command error details lost"); }

Check(await WhitelistReply(name, service => service.SyncWhitelistsAsync(), ["SYNC_WHITELISTS"], []),
    "Whitelist synchronization request failed");
Check(!await WhitelistReply(name, service => service.SyncWhitelistsAsync(), ["SYNC_WHITELISTS"], ["load failed"], "ERROR"),
    "Whitelist synchronization failure ignored");

var clientDetails = "[{\"name\":\"Клиент:1\",\"address\":\"[::1]:1984\",\"lastActivity\":\"2026-10-22T09:10:11Z\"," +
    "\"policy\":{\"whitelistRevision\":\"revision\",\"filtrationEnabled\":true,\"blockIpv6\":false,\"canSetIpv6Block\":true},\"whitelistCurrent\":true}," +
    "{\"name\":\"old\",\"address\":\"10.0.0.2\",\"policy\":null,\"whitelistCurrent\":null}]";
var clients = await WhitelistReply(name, service => service.GetClientsAsync(),
    ["GET_CLIENTS_DETAILS"], [clientDetails]);
Check(clients.Count == 2 && clients[0].Name == "Клиент:1" && clients[0].Address == "[::1]:1984",
    "Client names or IPv6 addresses lost");
var registeredUsers = await WhitelistReply(name, service => service.GetRegisteredUsersAsync(),
    ["GET_REGISTERED_USERS"], ["[{\"name\":\"offline:клиент\",\"address\":\"[2001:db8::2]:1984\"}]"]);
Check(registeredUsers.Count == 1 && registeredUsers[0].Name == "offline:клиент" &&
    registeredUsers[0].Address == "[2001:db8::2]:1984" && registeredUsers[0].Policy == null && registeredUsers[0].LastActivity == null,
    "Registry fields or unknown offline policy/activity were corrupted");
Check((await WhitelistReply(name, service => service.GetRegisteredUsersAsync(), ["GET_REGISTERED_USERS"], ["[]"])).Count == 0,
    "Empty registry did not remain empty");
try
{
    await WhitelistReply(name, service => service.GetRegisteredUsersAsync(), ["GET_REGISTERED_USERS"], ["database error"], "ERROR");
    throw new Exception("Failed registry query returned an empty successful list");
}
catch (IOException) { }
Check(clients[0].Whitelist == "Актуален" && clients[0].FiltrationText == "Вкл" && clients[0].Ipv6BlockText == "Выкл",
    "Incorrect client policy labels");
Check(clients[0].Policy?.CanSetIpv6Block == true, "IPv6 control capability lost");
Check(clients[0].LastActivity == new DateTime(2026, 10, 22, 9, 10, 11, DateTimeKind.Utc).ToLocalTime(),
    "Last activity was not converted to local time");
Check(clients[1].LastActivity == null && clients[1].Whitelist == "Нет данных" && clients[1].FiltrationText == "Нет данных",
    "Older client displayed invented policy or activity");
var changedProperties = new List<string?>();
clients[1].PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);
clients[1].Policy = clients[0].Policy;
clients[1].WhitelistCurrent = false;
clients[1].LastActivity = clients[0].LastActivity;
Check(clients[1].Whitelist == "Устарел" && changedProperties.Contains("Whitelist") &&
    changedProperties.Contains("FiltrationText") && changedProperties.Contains("Ipv6BlockText") && changedProperties.Contains("LastActivity"),
    "Policy or activity changes do not update existing rows");
clients[1].WhitelistCurrent = null;
Check(clients[1].Whitelist == "Недоступен", "Unknown firewall revision displayed as applied");
clients[1].Policy = new frontend.Models.ClientPolicyStatus { BlockIpv6 = true };
Check(clients[1].Ipv6BlockText == "Вкл" && !clients[1].Policy!.CanSetIpv6Block,
    "IPv6 state did not update or legacy client gained control capability");
foreach (var enabled in new[] { true, false })
    await WhitelistReply(name, async service => { await service.SetClientIpv6BlockAsync("Клиент:1", enabled); return true; },
        ["SET_CLIENT_IPV6_BLOCK", "14", "Клиент:1", "1", enabled ? "1" : "0"], []);
try
{
    await WhitelistReply(name, async service => { await service.SetClientIpv6BlockAsync("old", true); return true; },
        ["SET_CLIENT_IPV6_BLOCK", "3", "old", "1", "1"], ["unsupported client"], "ERROR");
    throw new Exception("IPv6 control rejection was ignored");
}
catch (IOException ex) { Check(ex.Message == "unsupported client", "IPv6 control rejection details lost"); }

var conflicts = await WhitelistReply(name, service => service.GetWhitelistConflictsAsync(),
    ["GET_WHITELIST_CONFLICTS"],
    ["[{\"pattern\":\"google.com\",\"allowedBy\":[\"Работа\",\"Учёба\"],\"excludedBy\":[\"Исключения\"]}]"]);
Check(conflicts.Count == 1 && conflicts[0].AllowedRule == "google.com" &&
    conflicts[0].ExcludedRule == "!google.com" && conflicts[0].AllowedSources == "Работа, Учёба" &&
    conflicts[0].ExcludedSources == "Исключения", "Conflict details lost");
Check((await WhitelistReply(name, service => service.GetWhitelistConflictsAsync(),
    ["GET_WHITELIST_CONFLICTS"], ["[]"])).Count == 0, "Resolved conflicts retained");

foreach (var active in new[] { true, false })
{
    var states = new Dictionary<string, bool> { ["Работа"] = active, ["Учёба"] = !active };
    Check(await WhitelistReply(name, service => service.SetWhitelistsActiveAsync(states),
        ["SET_WHITELISTS_ACTIVE", "12", "Работа", "1", active ? "1" : "0", "10", "Учёба", "1", active ? "0" : "1"], []),
        "Batch activation request failed");
}
Check(!await WhitelistReply(name, service => service.SetWhitelistsActiveAsync(new Dictionary<string, bool> { ["Работа"] = true }),
    ["SET_WHITELISTS_ACTIVE", "12", "Работа", "1", "1"], ["save failed"], "ERROR"),
    "Activation failure ignored");
try
{
    await WhitelistReply(name, service => service.GetWhitelistsAsync(), ["GET_WHITELISTS_DETAILS"], ["load failed"], "ERROR");
    throw new Exception("Failed whitelist load accepted as empty list");
}
catch (IOException) { }
var composed = await WhitelistReply(name, service => service.GetComposedWhitelistAsync(),
    ["GET_COMPOSED_WHITELIST_DETAILS"],
    ["[{\"ID\":\"a\",\"Value\":\"*.example.com\",\"sources\":[\"Работа\",\"Учёба\"]},{\"ID\":\"b\",\"Value\":\"!blocked.example.com\",\"sources\":[\"Исключения\"]}]"]);
Check(composed.Select(r => r.Value).SequenceEqual(new[] { "*.example.com", "!blocked.example.com" }), "Composed rules lost");
Check(composed[0].Sources.SequenceEqual(new[] { "Работа", "Учёба" }) &&
    composed[1].Sources.SequenceEqual(new[] { "Исключения" }), "Composed rule sources lost");
Check((await WhitelistReply(name, service => service.GetComposedWhitelistAsync(),
    ["GET_COMPOSED_WHITELIST_DETAILS"], ["[]"])).Count == 0, "Empty composition rejected");
try
{
    await WhitelistReply(name, service => service.GetComposedWhitelistAsync(),
        ["GET_COMPOSED_WHITELIST_DETAILS"], ["load failed"], "ERROR");
    throw new Exception("Composition load failure ignored");
}
catch (IOException) { }
UserTableViewTests.Run();
UserOverviewTests.Run();
NetworkSchemeTests.Run();
Console.WriteLine("Connectivity, certificate fingerprint, client policy, user overview/selection and whitelist pipe tests passed.");


internal sealed class RecordingWhitelistDialog : IWhitelistDialogService
{
    public int Opens { get; private set; }
    public List<string>? Entries { get; private set; }
    public Task ShowDialogAsync(WhitelistDialogMode mode, Func<WhitelistDialogResult, Task<bool>> saveAsync,
        string? initialName = null, List<string>? initialEntries = null)
    {
        Opens++;
        Entries = initialEntries;
        return Task.CompletedTask;
    }
}
