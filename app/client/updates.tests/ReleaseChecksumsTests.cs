using System.Net;
using BigBrother.Security;

internal static class ReleaseChecksumsTests
{
    private sealed class Releases(params (HttpStatusCode Code, string Body)[] responses) : HttpMessageHandler
    {
        internal readonly List<string> Urls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var (status, text) = responses[Urls.Count];
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(text) });
        }
    }

    internal static async Task Run()
    {
        const string name = "BigBrother-3.0.5-Client-Update.exe";
        const string url = "https://github.com/abaxoth0/BigBrother/releases/download/v3.0.5";
        var digest = new string('a', 64);
        var data = digest + "  " + name + "\r\n";
        var handler = new Releases((HttpStatusCode.NotFound, ""), (HttpStatusCode.OK, data));
        using var client = new HttpClient(handler);
        var checksums = await ReleaseChecksums.FetchAsync("3.0.5", client);
        checksums.Verify(name, digest.ToUpperInvariant());
        if (!handler.Urls.SequenceEqual([url + "/SHA256SUMS", url + "-beta/SHA256SUMS"]))
            throw new Exception("Incorrect GitHub release lookup.");
        foreach (string bad in new[] { "", data + data, data.Replace('a', 'x'), data.Replace("  ", " "),
            data.Replace(name, name + ".other"), data.Replace(digest, new string('b', 64)), data + new string('x', 65536) })
        {
            using var http = new HttpClient(new Releases((HttpStatusCode.OK, bad)));
            try { (await ReleaseChecksums.FetchAsync("3.0.5", http)).Verify(name, digest); }
            catch (IOException) { continue; }
            throw new Exception("Accepted invalid GitHub SHA256SUMS.");
        }
        foreach (var response in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError })
        {
            using var http = new HttpClient(new Releases((response, ""), (HttpStatusCode.NotFound, "")));
            try { await ReleaseChecksums.FetchAsync("3.0.5", http); }
            catch (IOException) { continue; }
            throw new Exception("GitHub lookup failed open.");
        }
        using var unused = new HttpClient(new Releases());
        try { await ReleaseChecksums.FetchAsync("../latest", unused); throw new Exception("Accepted invalid version."); }
        catch (IOException) { }
        Console.WriteLine("PASS: GitHub version selection, hash comparison, missing and malformed release assets.");
    }
}
