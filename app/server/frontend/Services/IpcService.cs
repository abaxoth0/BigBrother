using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using frontend.Models;
using frontend.Validation;

namespace frontend.Services;

public class IpcService : IDisposable
{
    private const string PipeName = "BigBrother.Server.Frontend";
    private const int MaxRetries = 3;
    private readonly string _pipeName;

    public IpcService() : this(PipeName) { }

    internal IpcService(string pipeName)
    {
        _pipeName = pipeName;
    }
    private NamedPipeClientStream? _pipe;
    private bool _isConnected;
    private string _lastError = "";
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private CancellationTokenSource? _eventSubCts;

    /// <summary>Raised on the subscription background thread for each event pushed by the server.</summary>
    public event Action<string, Dictionary<string, string>>? EventReceived;

    /// <summary>Raised when the event subscription (re)establishes a connection.</summary>
    public event Action? Resubscribed;

    public bool IsConnected => _isConnected;
    public string LastError => _lastError;

    public void StartEventSubscription()
    {
        if (_eventSubCts != null) return;
        _eventSubCts = new CancellationTokenSource();
        _ = SubscribeLoopAsync(_eventSubCts.Token);
    }

    public void StopEventSubscription()
    {
        if (_eventSubCts != null)
        {
            _eventSubCts.Cancel();
            _eventSubCts.Dispose();
            _eventSubCts = null;
        }
    }

    private async Task SubscribeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
                // Non-blocking probe: fails instantly when the server is not running
                // (a timed ConnectAsync busy-waits for the full timeout, burning CPU).
                await pipe.ConnectAsync(0, ct);
                var writer = new StreamWriter(pipe) { AutoFlush = true };
                var reader = new StreamReader(pipe);

                // SUBSCRIBE\n\n (no username needed)
                await writer.WriteAsync("SUBSCRIBE\n\n").ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);

                var status = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (status != "OK")
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }
                // consume empty line terminator
                await reader.ReadLineAsync(ct).ConfigureAwait(false);

                // Subscribed — signal UI to refresh once (covers reconnects)
                Resubscribed?.Invoke();

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break; // pipe closed
                    if (line == "EVENT")
                    {
                        var ev = ReadEvent(reader, ct);
                        if (ev != null)
                            EventReceived?.Invoke(ev.Value.type, ev.Value.data);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                // pipe unavailable — retry after delay
            }

            if (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Reads a single event pushed by the server, or null if the connection closed.</summary>
    private (string type, Dictionary<string, string> data)? ReadEvent(StreamReader reader, CancellationToken ct)
    {
        var lenLine = reader.ReadLine();
        if (lenLine == null) return null;
        if (!int.TryParse(lenLine, out var typeLen) || typeLen < 0) return null;

        var type = reader.ReadLine();
        if (type == null || Encoding.UTF8.GetByteCount(type) != typeLen) return null;

        var data = new Dictionary<string, string>();
        while (true)
        {
            var l = reader.ReadLine();
            if (l == null) return null;
            if (l.Length == 0) break; // empty line terminates event

            if (!int.TryParse(l, out var dataLen) || dataLen < 0) return null;
            var kv = reader.ReadLine();
            if (kv == null || Encoding.UTF8.GetByteCount(kv) != dataLen) return null;

            var idx = kv.IndexOf('=');
            if (idx > 0)
                data[kv.Substring(0, idx)] = kv.Substring(idx + 1);
        }

        return (type, data);
    }

    public async Task<bool> ConnectAsync(int timeoutMs = 1000)
    {
        // IMPORTANT: use a non-blocking probe (ConnectAsync(0)). When the pipe
        // server is absent, a timed ConnectAsync busy-waits (SpinWait) for the
        // full timeout, burning CPU on every retry while the service is down.
        try
        {
            if (_pipe != null)
            {
                try { _pipe.Dispose(); } catch { }
                _pipe = null;
                _isConnected = false;
            }

            for (int attempt = 0; attempt < MaxRetries; attempt++)
            {
                try
                {
                    _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
                    await _pipe.ConnectAsync(0);
                    _isConnected = true;
                    _lastError = "";
                    return true;
                }
                catch (TimeoutException)
                {
                    // Server not running — fail fast instead of busy-waiting.
                    _isConnected = false;
                    if (_pipe != null)
                    {
                        try { _pipe.Dispose(); } catch { }
                        _pipe = null;
                    }
                    if (attempt < MaxRetries - 1)
                    {
                        await Task.Delay(50 * (attempt + 1));
                    }
                }
                catch (Exception)
                {
                    _isConnected = false;
                    if (_pipe != null)
                    {
                        try { _pipe.Dispose(); } catch { }
                        _pipe = null;
                    }

                    if (attempt < MaxRetries - 1)
                    {
                        await Task.Delay(50 * (attempt + 1));
                    }
                }
            }

            _lastError = "Failed to connect after " + MaxRetries + " attempts";
            return false;
        }
        finally { }
    }

    private void Disconnect()
    {
        try
        {
            if (_pipe != null)
            {
                _pipe.Flush();
                _pipe.Close();
                _pipe.Dispose();
            }
        }
        catch { }
        finally
        {
            _pipe = null;
            _isConnected = false;
        }
    }

    private (string status, List<string> data) SendCommand(string cmd, params string[] args)
    {
        if (_pipe == null || !_isConnected)
        {
            _lastError = "Not connected";
            return ("", new List<string>());
        }

        try
        {
            var writer = new StreamWriter(_pipe) { AutoFlush = true };
            var reader = new StreamReader(_pipe);

            // Write TLV request: command\n<byte_len>\n<arg>\n...\n (empty line terminates)
            // Use Write() with explicit \n to avoid \r\n on Windows
            // Length is UTF-8 byte count to match Go's len() (protocol.go)
            writer.Write(cmd + "\n");
            foreach (var arg in args)
            {
                writer.Write(Encoding.UTF8.GetByteCount(arg) + "\n");
                writer.Write(arg + "\n");
            }
            writer.Write("\n"); // empty line terminates request

            // Read response: status\n[TLV data...\n] (empty line terminates)
            var status = reader.ReadLine();
            if (string.IsNullOrEmpty(status)) return ("", new List<string>());

            var data = new List<string>();
            if (status == "OK")
            {
                // Read TLV data until empty line
                while (true)
                {
                    var lenLine = reader.ReadLine();
                    if (lenLine == null) throw new EndOfStreamException();
                    if (lenLine.Length == 0) break;

                    if (!int.TryParse(lenLine, out int len) || len < 0)
                    {
                        throw new InvalidDataException("Некорректная длина ответа сервера");
                    }

                    var value = reader.ReadLine();
                    if (value == null || Encoding.UTF8.GetByteCount(value) != len)
                        throw new InvalidDataException("Неполный ответ сервера");

                    data.Add(value);
                }
            }
            else if (status == "ERROR")
            {
                // Read error message as TLV
                var lenLine = reader.ReadLine();
                if (!string.IsNullOrEmpty(lenLine) && int.TryParse(lenLine, out int len))
                {
                    var errorMsg = reader.ReadLine();
                    _lastError = errorMsg ?? "Unknown error";
                }
            }

            return (status, data);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _isConnected = false;
            return ("", new List<string>());
        }
    }

    public async Task<ServerStatus> GetServerStatusAsync()
    {
        // An independent, bounded request keeps health checks responsive even
        // while another command holds the normal request connection.
        var status = new ServerStatus { IsRunning = false };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        var ct = timeout.Token;
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await writer.WriteAsync("GET_SERVER_STATUS\n\n".AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            if (await reader.ReadLineAsync(ct).ConfigureAwait(false) != "OK") return status;

            var lengthLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (!int.TryParse(lengthLine, out int length) || length <= 0 || length > 65536)
                return status;
            var value = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (value == null || Encoding.UTF8.GetByteCount(value) != length ||
                await reader.ReadLineAsync(ct).ConfigureAwait(false) != "")
                return status;

            var parts = value.Split(':');
            if (parts.Length != 8 || parts[0] != "uptime" || parts[2] != "clients" ||
                parts[4] != "pending" || parts[6] != "filtration" ||
                !int.TryParse(parts[3], out int clients) || clients < 0 ||
                !int.TryParse(parts[5], out int pending) || pending < 0 ||
                (parts[7] != "0" && parts[7] != "1"))
                return status;
            status.IsRunning = true;
            status.UptimeText = parts[1];
            status.ConnectedClients = clients;
            status.PendingCount = pending;
            status.FiltrationEnabled = parts[7] == "1";
        }
        catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is OperationCanceledException)
        {
            // An absent, stalled, or closed pipe means the backend is unavailable.
        }
        return status;
    }

    public async Task<List<ConnectedClient>> GetClientsAsync()
    {
        var clients = new List<ConnectedClient>();

        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync())
            {
                throw new IOException(_lastError);
            }

            try
            {
                var (status, data) = SendCommand("GET_CLIENTS_DETAILS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить клиентов");
                clients = JsonSerializer.Deserialize<List<ConnectedClient>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Некорректный ответ при загрузке клиентов");
                foreach (var client in clients)
                    client.LastActivity = client.LastActivity?.ToLocalTime();
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }

        return clients;
    }

    public async Task<List<ConnectedClient>> GetRegisteredUsersAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = SendCommand("GET_REGISTERED_USERS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить всех пользователей");
                return JsonSerializer.Deserialize<List<ConnectedClient>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Некорректный список пользователей");
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<List<PendingRegistration>> GetPendingAsync()
    {
        var pending = new List<PendingRegistration>();

        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync())
            {
                return pending;
            }

            try
            {
                var (status, data) = SendCommand("GET_PENDING", "registration-ids");
                if (status == "OK" && data.FirstOrDefault() == "registration-ids")
                {
                    if ((data.Count - 1) % 4 != 0) throw new InvalidDataException("Incomplete registration details");
                    for (int i = 1; i < data.Count; i += 4)
                    {
                        pending.Add(new PendingRegistration
                        {
                            Name = data[i], Address = data[i + 1],
                            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(data[i + 2])).LocalDateTime,
                            RegistrationId = data[i + 3]
                        });
                    }
                    return pending;
                }
                if (status == "OK")
                {
                    foreach (var line in data)
                    {
                        var parts = line.Split(':');
                        if (parts.Length >= 2)
                        {
                            var reg = new PendingRegistration
                            {
                                Name = parts[0],
                                Address = parts[1]
                            };
                            if (parts.Length > 2 && long.TryParse(parts[2], out var unixSecs))
                            {
                                reg.CreatedAt = DateTimeOffset.FromUnixTimeSeconds(unixSecs).LocalDateTime;
                            }
                            pending.Add(reg);
                        }
                    }
                }
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }

        return pending;
    }

    public async Task<bool> ApproveUserAsync(string name, string? registrationId = null)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("APPROVE", registrationId == null ? [name] : [name, registrationId]);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> GetUserTokenAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = SendCommand("GET_USER_TOKEN", name);
                return status == "OK" && data.Count > 0 ? data[0] : "";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> RegenerateUserTokenAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = SendCommand("REGENERATE_TOKEN", name);
                return status == "OK" && data.Count > 0 ? data[0] : "";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> RejectUserAsync(string name, string? registrationId = null)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("REJECT", registrationId == null ? [name] : [name, registrationId]);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> DisconnectUserAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("DISCONNECT", name);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SetClientIpv6BlockAsync(string name, bool enabled)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, _) = await Task.Run(() => SendCommand("SET_CLIENT_IPV6_BLOCK", name, enabled ? "1" : "0"));
                if (status != "OK") throw new IOException(string.IsNullOrEmpty(_lastError)
                    ? "Не удалось изменить блокировку IPv6" : _lastError);
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<List<WhitelistInfo>> GetWhitelistsAsync()
    {
        var whitelists = new List<WhitelistInfo>();

        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync())
            {
                throw new IOException(_lastError);
            }

            try
            {
                var (status, data) = SendCommand("GET_WHITELISTS_DETAILS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить белые списки");
                var rows = JsonSerializer.Deserialize<List<WhitelistInfo>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                foreach (var row in rows) row.UpdateTimer(row.Temporary, row.IsActive);
                foreach (var row in rows)
                {
                    var (entriesStatus, entries) = SendCommand("GET_WHITELIST", row.Name);
                    if (entriesStatus != "OK") throw new IOException($"Не удалось загрузить записи списка «{row.Name}»");
                    row.EntryCount = WhitelistRules.Analyze(string.Join("\n", entries)).Rules.Count;
                    whitelists.Add(row);
                }
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }

        return whitelists;
    }

    public async Task<List<WhitelistPreset>> GetWhitelistPresetsAsync()
    {
        var data = await PolicyCommandAsync("GET_WHITELIST_PRESETS");
        if (data.Count != 1) throw new IOException("Не удалось загрузить пресеты");
        return JsonSerializer.Deserialize<List<WhitelistPreset>>(data[0],
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new IOException("Не удалось загрузить пресеты");
    }

    public Task SaveWhitelistPresetAsync(string name, bool replace, IEnumerable<string> activeWhitelists) =>
        PolicyCommandAsync("SAVE_WHITELIST_PRESET", new[] { name, replace ? "1" : "0" }.Concat(activeWhitelists).ToArray());

    public Task LoadWhitelistPresetAsync(string name) => PolicyCommandAsync("LOAD_WHITELIST_PRESET", name);
    public Task DeleteWhitelistPresetAsync(string name) => PolicyCommandAsync("DELETE_WHITELIST_PRESET", name);
    public Task<List<string>> GetWhitelistPreviewEntriesAsync(string name) => GetWhitelistEntriesAsync(name);

    public Task<List<string>> GetProcessBlacklistAsync() => PolicyCommandAsync("GET_PROCESS_BLACKLIST");
    public Task SaveProcessBlacklistAsync(string[] lines) => PolicyCommandAsync("SAVE_PROCESS_BLACKLIST", lines);

    private async Task<List<string>> PolicyCommandAsync(string command, params string[] args)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await Task.Run(() => SendCommand(command, args));
                if (status != "OK") throw new IOException(string.IsNullOrEmpty(_lastError) ? "Не удалось выполнить команду сервера" : _lastError);
                return data;
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<List<string>> TemporaryWhitelistCommandAsync(string command, params string[] args)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await Task.Run(() => SendCommand(command, args));
                if (status != "OK") throw new IOException(string.IsNullOrEmpty(_lastError) ? "Не удалось изменить временный список" : _lastError);
                return data;
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public Task<List<string>> GetWhitelistEntriesAsync(string name) => PolicyCommandAsync("GET_WHITELIST", name);

    public async Task CommitWhitelistAsync(string? originalName, string name, bool temporary, IEnumerable<string> entries)
    {
        if (originalName == name)
        {
            await PolicyCommandAsync("SAVE_WHITELIST", new[] { name }.Concat(entries).ToArray());
            return;
        }

        var mode = originalName != null ? "edit" : temporary ? "temporary" : "create";
        try
        {
            await PolicyCommandAsync("EDIT_WHITELIST", new[] { mode, originalName ?? "", name }.Concat(entries).ToArray());
        }
        catch (IOException ex) when (ex.Message == "unknown command: EDIT_WHITELIST")
        {
            throw new IOException("Для создания или переименования списка обновите службу сервера.", ex);
        }
    }

    public async Task<List<ComposedWhitelistEntry>> GetComposedWhitelistAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = SendCommand("GET_COMPOSED_WHITELIST_DETAILS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить общий белый список");
                return JsonSerializer.Deserialize<List<ComposedWhitelistEntry>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> CreateWhitelistAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("CREATE_WHITELIST", name);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> DeleteWhitelistAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("DELETE_WHITELIST", name);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SyncWhitelistsAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SYNC_WHITELISTS");
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SetWhitelistsActiveAsync(IReadOnlyDictionary<string, bool> states)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SET_WHITELISTS_ACTIVE",
                    states.SelectMany(pair => new[] { pair.Key, pair.Value ? "1" : "0" }).ToArray());
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SaveWhitelistAsync(string name, List<string> entries)
    {
        var args = new List<string> { name };
        args.AddRange(entries.Where(e => !string.IsNullOrWhiteSpace(e)));
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SAVE_WHITELIST", args.ToArray());
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> RenameWhitelistAsync(string oldName, string newName)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("RENAME_WHITELIST", oldName, newName);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> ClientUpdateAsync(string? metadata = null, bool bundle = false)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException("Нет соединения с сервером.");
            try
            {
                var (status, data) = await Task.Run(() => metadata == null
                    ? SendCommand("GET_CLIENT_UPDATE")
                    : SendCommand(bundle ? "SET_CLIENT_UPDATE_BUNDLE" : "SET_CLIENT_UPDATE", metadata));
                if (status != "OK") throw new IOException(data.FirstOrDefault() ?? "Не удалось изменить обновление клиентов.");
                return data.FirstOrDefault() ?? "";
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<string> GetServerPortAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = SendCommand("GET_SERVER_PORT");
                return status == "OK" && data.Count > 0 ? data[0] : "1984";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SetServerPortAsync(string port)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SET_SERVER_PORT", port);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<List<WhitelistConflict>> GetWhitelistConflictsAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = SendCommand("GET_WHITELIST_CONFLICTS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить конфликты списков");
                return JsonSerializer.Deserialize<List<WhitelistConflict>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> GetServerNameAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = SendCommand("GET_SERVER_NAME");
                return status == "OK" && data.Count > 0 ? data[0] : "";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SetServerNameAsync(string name)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SET_SERVER_NAME", name);
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> GetLogPathAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = SendCommand("GET_LOG_PATH");
                return status == "OK" && data.Count > 0 ? data[0] : "";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public Task<bool> GetFiltrationEnabledAsync() => ReadPolicySwitchAsync("GET_FILTRATION");
    public Task SetFiltrationEnabledAsync(bool enabled) => PolicyCommandAsync("SET_FILTRATION", enabled ? "1" : "0");

    public Task<bool> GetProcessBlacklistEnabledAsync() => ReadPolicySwitchAsync("GET_PROCESS_BLACKLIST_ENABLED");
    public Task SetProcessBlacklistEnabledAsync(bool enabled) =>
        PolicyCommandAsync("SET_PROCESS_BLACKLIST_ENABLED", enabled ? "1" : "0");

    private async Task<bool> ReadPolicySwitchAsync(string command)
    {
        var values = await PolicyCommandAsync(command);
        return values switch
        {
            ["1"] => true,
            ["0"] => false,
            _ => throw new InvalidDataException("Некорректное состояние в ответе сервера")
        };
    }

    public async Task<bool?> GetFirewallPublicAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return null;
            try
            {
                var (status, data) = SendCommand("GET_FIREWALL_PUBLIC");
                return status == "OK" && data.Count > 0 && (data[0] == "0" || data[0] == "1")
                    ? data[0] == "1" : null;
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SetFirewallPublicAsync(bool enabled)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SET_FIREWALL_PUBLIC", enabled ? "1" : "0");
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool?> GetWindowsNotificationsAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return null;
            try
            {
                var (status, data) = SendCommand("GET_WINDOWS_NOTIFICATIONS");
                return status == "OK" && data.Count > 0 && (data[0] == "0" || data[0] == "1")
                    ? data[0] == "1" : null;
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SetWindowsNotificationsAsync(bool enabled)
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = SendCommand("SET_WINDOWS_NOTIFICATIONS", enabled ? "1" : "0");
                return status == "OK";
            }
            finally
            {
                Disconnect();
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<string> GetCertificateFingerprintAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        var ct = timeout.Token;
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await writer.WriteAsync("GET_CERTIFICATE_FINGERPRINT\n\n".AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            if (await reader.ReadLineAsync(ct).ConfigureAwait(false) != "OK" ||
                await reader.ReadLineAsync(ct).ConfigureAwait(false) != "64") return "";
            var fingerprint = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            return fingerprint?.Length == 64 && fingerprint.All(char.IsAsciiHexDigit) &&
                await reader.ReadLineAsync(ct).ConfigureAwait(false) == ""
                ? fingerprint.ToUpperInvariant() : "";
        }
        catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is OperationCanceledException)
        {
            return "";
        }
    }

    public void Dispose()
    {
        StopEventSubscription();
        try
        {
            if (_pipe != null)
            {
                _pipe.Close();
                _pipe.Dispose();
            }
        }
        catch { }
        _pipe = null;
        _isConnected = false;
        _connectionLock.Dispose();
    }
}
