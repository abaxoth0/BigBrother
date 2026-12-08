using System.IO.Pipes;
using System.Text;
using frontend.Services;

internal static class BrokerTests
{
    public static async Task RunAsync()
    {
        string name = "BigBrother.Broker.Test." + Guid.NewGuid().ToString("N");
        using var ipc = new IpcService(name);
        async Task<T> Exchange<T>(Func<Task<T>> invoke, string command, string[] arguments, string[] reply, bool ok = true)
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var pending = invoke();
            await server.WaitForConnectionAsync(timeout.Token);
            using var input = new StreamReader(server, leaveOpen: true);
            if (await input.ReadLineAsync(timeout.Token) != command) throw new Exception("Wrong broker command.");
            foreach (var argument in arguments)
            {
                if (await input.ReadLineAsync(timeout.Token) != Encoding.UTF8.GetByteCount(argument).ToString())
                    throw new Exception("Wrong broker argument length.");
                var chars = new char[argument.Length];
                if (await input.ReadBlockAsync(chars, timeout.Token) != chars.Length) throw new Exception("Truncated argument.");
                if (new string(chars) != argument || await input.ReadLineAsync(timeout.Token) != "")
                    throw new Exception("Wrong broker argument.");
            }
            if (await input.ReadLineAsync(timeout.Token) != "") throw new Exception("Missing terminator.");
            string payload = (ok ? "OK\n" : "ERROR\n") + string.Concat(reply.Select(value =>
                Encoding.UTF8.GetByteCount(value) + "\n" + value + "\n")) + "\n";
            await server.WriteAsync(Encoding.UTF8.GetBytes(payload), timeout.Token);
            await server.FlushAsync(timeout.Token);
            return await pending;
        }

        var digest = new string('A', 64);
        foreach (var (value, expected) in new (string, string?)[] { (digest.ToLowerInvariant(), digest), ("", ""), ("invalid", null) })
        {
            if (await Exchange(ipc.GetDeviceKeyFingerprintAsync, "GET_DEVICE_KEY_FINGERPRINT", [], [value]) != expected)
                throw new Exception("Incorrect device-key fingerprint reply");
        }
        foreach (var (value, received, expected) in new[] {
            ("", true, RegistrationResult.PinRequired),
            ("invalid", true, RegistrationResult.PinUnavailable),
            ("unknown command", false, RegistrationResult.PinUnavailable) })
        {
            if (await Exchange(() => ipc.RegisterAsync("device"), "GET_SAVED_SERVER_FINGERPRINT", [], [value], received) != expected)
                throw new Exception("Registration advanced without a valid saved pin");
        }

        using (var preflight = new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var pending = ipc.RegisterAsync("device");
            await preflight.WaitForConnectionAsync(timeout.Token);
            using var reader = new StreamReader(preflight, leaveOpen: true);
            if (await reader.ReadLineAsync(timeout.Token) != "GET_SAVED_SERVER_FINGERPRINT" || await reader.ReadLineAsync(timeout.Token) != "")
                throw new Exception("Registration skipped pin verification");
            using var registration = new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await preflight.WriteAsync(Encoding.UTF8.GetBytes($"OK\n64\n{digest}\n\n"), timeout.Token);
            await preflight.FlushAsync(timeout.Token);
            await registration.WaitForConnectionAsync(timeout.Token);
            using var request = new StreamReader(registration, leaveOpen: true);
            foreach (var line in new[] { "REGISTER", "6", "device", "" })
                if (await request.ReadLineAsync(timeout.Token) != line) throw new Exception("Incorrect registration request");
            await registration.WriteAsync("OK\n\n"u8.ToArray(), timeout.Token);
            await registration.FlushAsync(timeout.Token);
            if (await pending.WaitAsync(timeout.Token) != RegistrationResult.Accepted) throw new Exception("Pinned registration failed");
        }

        var offline = await ipc.GetStatusAsync();
        if (offline.IsConnected || offline.ClientPid != 0 || offline.DaemonStatus != "NOT_RUNNING")
            throw new Exception("Unavailable backend did not report stopped status.");
        var online = await Exchange(ipc.GetStatusAsync, "GET_STATUS", [],
            ["alice", "127.0.0.1", "stopped", "running", "0", "1234", "stopped", "disconnected", "0"]);
        if (!online.IsConnected || online.ClientPid != 1234 || online.DaemonStatus != "NOT_RUNNING"
            || online.ProcessBlacklistEnabled != null)
            throw new Exception("Frontend did not reconnect to a backend with a stopped firewall.");
        if ((await ipc.GetStatusAsync()).IsConnected)
            throw new Exception("Backend stop did not restore disconnected status.");

        foreach (var (field, expected) in new (string, bool?)[] { ("0", false), ("1", true), ("invalid", null) })
        {
            var current = await Exchange(ipc.GetStatusAsync, "GET_STATUS", [],
                ["alice", "127.0.0.1", "stopped", "running", "0", "1234", "stopped", "disconnected", "0", field]);
            if (current.ProcessBlacklistEnabled != expected || current.ServerProcessBlacklistEnabled != null) throw new Exception("Incorrect local blacklist preference.");
        }

        foreach (var (session, field, expected) in new (string, string, bool?)[]
        {
            ("connected", "0", false), ("connected", "1", true), ("connected", "unknown", null),
            ("connected", "invalid", null), ("disconnected", "1", null)
        })
        {
            var current = await Exchange(ipc.GetStatusAsync, "GET_STATUS", [],
                ["alice", "127.0.0.1", "stopped", "running", "0", "1234", "running", session, "0", "1", field]);
            if (current.ProcessBlacklistEnabled != true || current.ServerProcessBlacklistEnabled != expected)
                throw new Exception("Incorrect local or server blacklist switch.");
        }

        async Task<bool> SetBlacklist(bool enabled)
        {
            await ipc.SetProcessBlacklistEnabledAsync(enabled);
            return true;
        }

        foreach (bool enabled in new[] { false, true })
            await Exchange(() => SetBlacklist(enabled), "SET_PROCESS_BLACKLIST_ENABLED", [enabled ? "1" : "0"], []);
        try
        {
            await Exchange(() => SetBlacklist(false), "SET_PROCESS_BLACKLIST_ENABLED", ["0"], ["denied"], false);
            throw new Exception("The rejected blacklist toggle was reported as successful.");
        }
        catch (IOException ex) when (ex.Message == "denied") { }

        foreach (var action in new[] { "start", "stop", "restart" })
            if (!await Exchange(() => ipc.ControlFirewallAsync(action), action.ToUpperInvariant() + "_FIREWALL", [], []))
                throw new Exception("Firewall control did not use the backend.");
        if (await Exchange(() => ipc.ControlFirewallAsync("start"), "START_FIREWALL", [], ["failed"], false))
            throw new Exception("Failed service start was reported as successful.");
        var chunk = await Exchange(() => ipc.ReadLogChunkAsync("firewall", 12, "old"),
            "READ_LOG", ["firewall", "12", "old"], ["new", "3", "3", "00abff"]);
        if (chunk is not { Identity: "new", Offset: 3, Length: 3 } || !chunk.Value.Bytes.SequenceEqual(new byte[] { 0, 171, 255 }))
            throw new Exception("Broker log bytes were corrupted.");
        if (await Exchange(() => ipc.ReadLogChunkAsync("client", 0),
                "READ_LOG", ["client", "0", ""], ["id", "0", "0", "invalid"]) != null)
            throw new Exception("Invalid log data was accepted.");
        if (!await Exchange(() => ipc.InstallClientUpdateAsync("{\"version\":\"3.0.0\"}"),
                "INSTALL_CLIENT_UPDATE", ["{\"version\":\"3.0.0\"}"], []))
            throw new Exception("Update preparation did not use the backend.");
        if (await Exchange(ipc.GetApprovedUpdateAsync, "GET_APPROVED_UPDATE", [], ["{}"]) != "{}")
            throw new Exception("Update worker did not retrieve its approved metadata.");
        Console.WriteLine("Broker tests passed: firewall controls, service failures, binary logs, invalid data and update worker coordination.");
    }
}
