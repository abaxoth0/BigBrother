using Microsoft.Win32;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace BigBrother.Security;

public sealed class ReleaseUnavailableException(string version, Exception cause)
    : IOException($"Нет доступа к SHA256SUMS версии {version} на GitHub.", cause);

public sealed class ReleaseChecksums
{
    private const string Releases = "https://github.com/abaxoth0/BigBrother/releases/download/";
    private const string Settings = @"SOFTWARE\BigBrother\Updates";
    private const int MaxBytes = 65536;
    private static readonly HttpClient Client = new(new HttpClientHandler {
        UseCookies = false, MaxAutomaticRedirections = 5
    }) {
        MaxResponseContentBufferSize = MaxBytes, Timeout = TimeSpan.FromSeconds(20)
    };
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

    public static bool Enabled(bool server)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.LocalMachine.OpenSubKey(Settings);
        return key?.GetValue(server ? "VerifyServerPublication" : "VerifyClientUpdate") is 1;
    }

    public static void Enable(bool server, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var key = Registry.LocalMachine.CreateSubKey(Settings);
        key.SetValue(server ? "VerifyServerPublication" : "VerifyClientUpdate", enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal ReleaseChecksums(string text)
    {
        if (text.Length > MaxBytes) throw new IOException("Файл SHA256SUMS слишком большой.");
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (line == "") continue;
            if (line.Length < 67 || line[64..66] != "  " || !line[..64].All(char.IsAsciiHexDigit) ||
                !_hashes.TryAdd(line[66..], line[..64]))
                throw new IOException("Ошибочный формат или повторяющаяся запись в SHA256SUMS.");
        }
    }

    public void Verify(string file, string actual)
    {
        if (!_hashes.TryGetValue(file, out var expected))
            throw new IOException($"В релизе GitHub нет контрольной суммы для {file}.");
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"SHA-256 файла {file} не совпадает с релизом GitHub.");
    }

    public static Task<ReleaseChecksums> FetchAsync(string version) => FetchAsync(version, Client);

    internal static async Task<ReleaseChecksums> FetchAsync(string version, HttpClient http)
    {
        if (!Regex.IsMatch(version, @"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z"))
            throw new IOException("Недопустимая версия релиза GitHub.");
        try
        {
            foreach (var tag in new[] { "v" + version, "v" + version + "-beta" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Releases + tag + "/SHA256SUMS");
                request.Headers.UserAgent.ParseAdd("BigBrother/" + version);
                using var response = await http.SendAsync(request).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) continue;
                response.EnsureSuccessStatusCode();
                return new ReleaseChecksums(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
        }
        catch (TaskCanceledException ex)
        {
            throw new ReleaseUnavailableException(version, ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError or HttpRequestError.ResponseEnded ||
            (int?)ex.StatusCode is 403 or 407 or 408 or 429 or 451 or >= 500 and <= 599)
        {
            throw new ReleaseUnavailableException(version, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Не удалось получить SHA256SUMS для версии {version} с GitHub: {ex.Message}", ex);
        }
        throw new IOException($"В GitHub Releases не найден SHA256SUMS для версии {version}.");
    }
}
