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

    internal IpcService(string pipeName, int commandTimeoutMs = 10000)
    {
        _pipeName = pipeName;
        _commandTimeout = TimeSpan.FromMilliseconds(commandTimeoutMs);
        _closed = _lifetime.Token;
    }
    private readonly TimeSpan _commandTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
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
        if (_closed.IsCancellationRequested || _eventSubCts != null) return;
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

    private NamedPipeClientStream CreatePipe()
    {
        if (!OperatingSystem.IsWindows())
            return new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        // Generic write includes the right to create another server pipe instance.
        return new NamedPipeClientStream(".", _pipeName, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification,
            HandleInheritability.None);
    }

    private async Task SubscribeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreatePipe();
                await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
                var reader = new FrameReader(pipe);
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    handshake.CancelAfter(_commandTimeout);
                    await pipe.WriteAsync("SUBSCRIBE\n\n"u8.ToArray(), handshake.Token).ConfigureAwait(false);
                    if (await reader.LineAsync(16, handshake.Token) != "OK" ||
                        await reader.LineAsync(0, handshake.Token) != "")
                        throw new InvalidDataException("Invalid subscription response");
                }

                Resubscribed?.Invoke();
                while (await reader.LineAsync(16, ct) == "EVENT")
                {
                    using var frame = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    frame.CancelAfter(_commandTimeout);
                    var fields = await reader.FieldsAsync(frame.Token);
                    if (fields.Count == 0) throw new InvalidDataException("Missing event type");
                    var data = new Dictionary<string, string>();
                    foreach (var field in fields.Skip(1))
                    {
                        var index = field.IndexOf('=');
                        if (index > 0) data[field[..index]] = field[(index + 1)..];
                    }
                    EventReceived?.Invoke(fields[0], data);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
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

    private const int MaxFrameBytes = 16 * 1024 * 1024;
    private const int MaxValueBytes = 4 * 1024 * 1024 - 1;
    private const int MaxFields = 65536;

    private sealed class FrameReader(Stream stream)
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false, true), true, leaveOpen: true);
        private readonly char[] _buffer = new char[4096];
        private int _position;
        private int _count;

        public async ValueTask<string> LineAsync(int limit, CancellationToken token)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_position == _count)
                {
                    _count = await _reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                    _position = 0;
                    if (_count == 0) throw new EndOfStreamException();
                }
                var end = Array.IndexOf(_buffer, '\n', _position, _count - _position);
                var length = (end < 0 ? _count : end) - _position;
                if (line.Length + length > limit + 1)
                    throw new InvalidDataException("Pipe response line exceeds its limit");
                line.Append(_buffer, _position, length);
                _position += length;
                if (end < 0) continue;
                _position++;
                if (line.Length > 0 && line[^1] == '\r') line.Length--;
                if (line.Length > limit) throw new InvalidDataException("Pipe response line exceeds its limit");
                return line.ToString();
            }
        }

        public async Task<List<string>> FieldsAsync(CancellationToken token)
        {
            var remaining = MaxFrameBytes;
            var fields = new List<string>();
            while (true)
            {
                string header = await LineAsync(10, token).ConfigureAwait(false);
                if (header.Length == 0) return fields;
                if (fields.Count >= MaxFields || !int.TryParse(header, out int length) ||
                    length < 0 || length > MaxValueBytes || length > remaining)
                    throw new InvalidDataException("Invalid pipe response length");
                string value = await LineAsync(length, token).ConfigureAwait(false);
                if (Encoding.UTF8.GetByteCount(value) != length)
                    throw new InvalidDataException("Incomplete pipe response");
                remaining -= length;
                fields.Add(value);
            }
        }
    }

    public async Task<bool> ConnectAsync(int timeoutMs = 1000)
    {
        Disconnect();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed);
        timeout.CancelAfter(timeoutMs);
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                var pipe = CreatePipe();
                _pipe = pipe;
                await pipe.ConnectAsync(0, timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                _isConnected = true;
                _lastError = "";
                return true;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
            {
                Disconnect();
                _lastError = ex.Message;
                if (timeout.IsCancellationRequested || attempt + 1 == MaxRetries) return false;
                await Task.Delay(50 * (attempt + 1), timeout.Token).ConfigureAwait(false);
            }
        }
        return false;
    }

    private void Disconnect()
    {
        Interlocked.Exchange(ref _pipe, null)?.Dispose();
        _isConnected = false;
    }

    private async Task<(string status, List<string> data)> SendCommandAsync(string cmd, params string[] args)
    {
        var pipe = _pipe;
        if (pipe == null || !_isConnected)
        {
            _lastError = "Not connected";
            return ("", []);
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed);
            timeout.CancelAfter(_commandTimeout);
            var token = timeout.Token;
            var request = new StringBuilder(cmd).Append('\n');
            var remaining = MaxFrameBytes;
            if (args.Length > MaxFields) throw new InvalidDataException("Too many request fields");
            foreach (var arg in args)
            {
                var size = Encoding.UTF8.GetByteCount(arg);
                if (size > MaxValueBytes || size > remaining || arg.Contains('\n'))
                    throw new InvalidDataException("Invalid pipe request field");
                remaining -= size;
                request.Append(size).Append('\n').Append(arg).Append('\n');
            }
            request.Append('\n');
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()), token).ConfigureAwait(false);
            var reader = new FrameReader(pipe);
            var status = await reader.LineAsync(16, token).ConfigureAwait(false);
            if (status is not ("OK" or "ERROR")) throw new InvalidDataException("Invalid pipe response");
            var fields = await reader.FieldsAsync(token).ConfigureAwait(false);
            if (status == "ERROR") _lastError = fields.FirstOrDefault() ?? "Server error";
            return (status, fields);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or DecoderFallbackException or ObjectDisposedException)
        {
            _lastError = ex.Message;
            Disconnect();
            return ("", []);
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
            using var pipe = CreatePipe();
            await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            var reader = new FrameReader(pipe);
            await writer.WriteAsync("GET_SERVER_STATUS\n\n".AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            if (await reader.LineAsync(16, ct).ConfigureAwait(false) != "OK") return status;

            var lengthLine = await reader.LineAsync(10, ct).ConfigureAwait(false);
            if (!int.TryParse(lengthLine, out int length) || length <= 0 || length > 65536)
                return status;
            var value = await reader.LineAsync(length, ct).ConfigureAwait(false);
            if (value == null || Encoding.UTF8.GetByteCount(value) != length ||
                await reader.LineAsync(0, ct).ConfigureAwait(false) != "")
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
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidDataException or DecoderFallbackException or UnauthorizedAccessException)
        {
            // An absent, stalled, or closed pipe means the backend is unavailable.
        }
        return status;
    }

    public async Task<List<ConnectedClient>> GetClientsAsync()
    {
        var clients = new List<ConnectedClient>();

        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync())
            {
                throw new IOException(_lastError);
            }

            try
            {
                var (status, data) = await SendCommandAsync("GET_CLIENTS_DETAILS");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await SendCommandAsync("GET_REGISTERED_USERS");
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

        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync())
            {
                return pending;
            }

            try
            {
                var (status, data) = await SendCommandAsync("GET_PENDING", "identity-details");
                if (status == "OK" && data.FirstOrDefault() is ("registration-ids" or "identity-details"))
                {
                    int fields = data[0] == "identity-details" ? 6 : 4;
                    if ((data.Count - 1) % fields != 0) throw new InvalidDataException("Incomplete registration details");
                    for (int i = 1; i < data.Count; i += fields)
                    {
                        pending.Add(new PendingRegistration
                        {
                            Name = data[i], Address = data[i + 1],
                            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(data[i + 2])).LocalDateTime,
                            RegistrationId = data[i + 3],
                            ObservedAddress = fields == 6 ? data[i + 4] : "",
                            KeyFingerprint = fields == 6 ? data[i + 5] : ""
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("APPROVE", registrationId == null ? [name] : [name, registrationId]);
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

    public async Task<(string Address, string Fingerprint, string Revision)> GetReplacementTargetAsync(string name)
    {
        var fields = await PolicyCommandAsync("GET_REPLACEMENT_TARGET", name);
        if (fields.Count != 4 || fields[0] != name || fields[3].Length != 64 || !fields[3].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Сервер не подтвердил сведения о зарегистрированном устройстве.");
        return (fields[1], fields[2], fields[3]);
    }

    public Task ReplaceRegistrationAsync(string name, string registrationId, string revision) =>
        PolicyCommandAsync("REPLACE_REGISTRATION", name, registrationId, revision);

    public async Task<string> GetUserTokenAsync(string name)
    {
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = await SendCommandAsync("GET_USER_TOKEN", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = await SendCommandAsync("REGENERATE_TOKEN", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("REJECT", registrationId == null ? [name] : [name, registrationId]);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("DISCONNECT", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, _) = await SendCommandAsync("SET_CLIENT_IPV6_BLOCK", name, enabled ? "1" : "0");
                if (status != "OK") throw new IOException(string.IsNullOrEmpty(_lastError)
                    ? "Не удалось изменить блокировку IPv6" : _lastError);
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<List<WhitelistInfo>> GetWhitelistsAsync()
    {
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync())
            {
                throw new IOException(_lastError);
            }

            try
            {
                var (status, data) = await SendCommandAsync("GET_WHITELISTS_DETAILS");
                if (status != "OK" || data.Count != 1) throw new IOException("Не удалось загрузить белые списки");
                var rows = JsonSerializer.Deserialize<List<WhitelistInfo>>(data[0],
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                foreach (var row in rows)
                {
                    row.UpdateTimer(row.Temporary, row.IsActive);
                    if (row.HasEntryCount) continue;
                    var (entriesStatus, entries) = await SendCommandAsync("GET_WHITELIST", row.Name);
                    if (entriesStatus != "OK") throw new IOException($"Не удалось загрузить записи списка «{row.Name}»");
                    row.EntryCount = WhitelistRules.Analyze(string.Join("\n", entries)).Rules.Count;
                }
                return rows;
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await SendCommandAsync(command, args);
                if (status != "OK") throw new IOException(string.IsNullOrEmpty(_lastError) ? "Не удалось выполнить команду сервера" : _lastError);
                return data;
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<List<string>> TemporaryWhitelistCommandAsync(string command, params string[] args)
    {
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await SendCommandAsync(command, args);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await SendCommandAsync("GET_COMPOSED_WHITELIST_DETAILS");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("CREATE_WHITELIST", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("DELETE_WHITELIST", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SYNC_WHITELISTS");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SET_WHITELISTS_ACTIVE",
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SAVE_WHITELIST", args.ToArray());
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("RENAME_WHITELIST", oldName, newName);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException("Нет соединения с сервером.");
            try
            {
                var (status, data) = metadata == null
                    ? await SendCommandAsync("GET_CLIENT_UPDATE")
                    : await SendCommandAsync(bundle ? "SET_CLIENT_UPDATE_BUNDLE" : "SET_CLIENT_UPDATE", metadata);
                if (status != "OK") throw new IOException(data.FirstOrDefault() ?? "Не удалось изменить обновление клиентов.");
                return data.FirstOrDefault() ?? "";
            }
            finally { Disconnect(); }
        }
        finally { _connectionLock.Release(); }
    }

    public async Task<string> GetServerPortAsync()
    {
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = await SendCommandAsync("GET_SERVER_PORT");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SET_SERVER_PORT", port);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) throw new IOException(_lastError);
            try
            {
                var (status, data) = await SendCommandAsync("GET_WHITELIST_CONFLICTS");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = await SendCommandAsync("GET_SERVER_NAME");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SET_SERVER_NAME", name);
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return "";
            try
            {
                var (status, data) = await SendCommandAsync("GET_LOG_PATH");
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

    public Task<bool> GetPublicationVerificationAsync() => ReadPolicySwitchAsync("GET_PUBLICATION_VERIFICATION");
    public Task SetPublicationVerificationAsync(bool enabled) =>
        PolicyCommandAsync("SET_PUBLICATION_VERIFICATION", enabled ? "1" : "0");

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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return null;
            try
            {
                var (status, data) = await SendCommandAsync("GET_FIREWALL_PUBLIC");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SET_FIREWALL_PUBLIC", enabled ? "1" : "0");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return null;
            try
            {
                var (status, data) = await SendCommandAsync("GET_WINDOWS_NOTIFICATIONS");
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
        await _connectionLock.WaitAsync(_closed);
        try
        {
            if (!await ConnectAsync()) return false;
            try
            {
                var (status, _) = await SendCommandAsync("SET_WINDOWS_NOTIFICATIONS", enabled ? "1" : "0");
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
            using var pipe = CreatePipe();
            await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            var reader = new FrameReader(pipe);
            await writer.WriteAsync("GET_CERTIFICATE_FINGERPRINT\n\n".AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            if (await reader.LineAsync(16, ct).ConfigureAwait(false) != "OK" ||
                await reader.LineAsync(2, ct).ConfigureAwait(false) != "64") return "";
            var fingerprint = await reader.LineAsync(64, ct).ConfigureAwait(false);
            return fingerprint?.Length == 64 && fingerprint.All(char.IsAsciiHexDigit) &&
                await reader.LineAsync(0, ct).ConfigureAwait(false) == ""
                ? fingerprint.ToUpperInvariant() : "";
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidDataException or DecoderFallbackException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public void Dispose()
    {
        if (_closed.IsCancellationRequested) return;
        _lifetime.Cancel();
        Disconnect();
        StopEventSubscription();
        _lifetime.Dispose();
    }
}
