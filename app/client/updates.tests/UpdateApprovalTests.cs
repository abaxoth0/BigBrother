using System.Net;
using System.Text.Json;
using BigBrother.Security;
using frontend.Services;
using frontend.ViewModels;

internal static class UpdateApprovalTests
{
    private sealed class Endpoint(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond());
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (IOException) { return; }
        throw new Exception("Expected GitHub verification to block the update.");
    }

    private static void RejectReview(Action validate)
    {
        try { validate(); }
        catch (IOException) { return; }
        throw new Exception("Accepted a missing or stale verification decision.");
    }

    internal static async Task Run()
    {
        const string file = "BigBrother-3.0.6-Client-Update.exe";
        var package = new ClientUpdate("3.0.6", file, @"\\files\updates\" + file, 3000, new string('a', 64),
            new ReleaseNotes("3.0.6", [new("added", ["Notes"])]), "test-signature");
        string entry = package.Sha256 + "  " + package.File;
        int requests = 0, prompts = 0;
        bool Accept() { prompts++; return true; }
        Task<ReleaseChecksums> Fetch(string version)
        {
            Assert(version == package.Version, "Unexpected GitHub version.");
            requests++;
            return Task.FromResult(new ReleaseChecksums(entry));
        }

        var disabled = await UpdateApproval.ReviewAsync(package, false, Fetch, Accept);
        Assert(requests == 0 && prompts == 0 && disabled.GitHub == null, "Disabled verification contacted GitHub.");
        GitHubReview.RequireMatch(null, package, false, false);
        RejectReview(() => GitHubReview.RequireMatch(null, package, true, false));

        var approval = await UpdateApproval.ReviewAsync(package, true, Fetch, Accept);
        var copy = JsonSerializer.Deserialize<UpdateApproval>(JsonSerializer.Serialize(approval))!;
        Assert(requests == 1 && prompts == 0 && copy.GitHub is { Skipped: false } &&
            copy.Package.SamePackage(package), "Local approval did not round-trip.");
        GitHubReview.RequireMatch(copy.GitHub, package, true, true);
        RejectReview(() => GitHubReview.RequireMatch(copy.GitHub, package with { Sha256 = new string('b', 64) }, true, false));

        foreach (var error in new Exception[] {
            new HttpRequestException(HttpRequestError.NameResolutionError),
            new HttpRequestException(HttpRequestError.ConnectionError),
            new HttpRequestException(HttpRequestError.ProxyTunnelError),
            new TaskCanceledException()
        })
        {
            using var http = new HttpClient(new Endpoint(() => throw error));
            Task<ReleaseChecksums> Offline(string version) => ReleaseChecksums.FetchAsync(version, http);
            var before = prompts;
            var allowed = await UpdateApproval.ReviewAsync(package, true, Offline, Accept);
            Assert(prompts == before + 1 && allowed.GitHub is { Skipped: true }, "Missing offline decision.");
            GitHubReview.RequireMatch(allowed.GitHub, package, true, false);
            RejectReview(() => GitHubReview.RequireMatch(allowed.GitHub, package, true, true));
            await Reject(() => UpdateApproval.ReviewAsync(package, true, Offline));
        }

        using var blocked = new HttpClient(new Endpoint(() => new(HttpStatusCode.Forbidden)));
        int starts = 0;
        var vm = new UpdatesViewModel("3.0.5", () => Task.FromResult<ClientUpdate?>(package), async candidate =>
        {
            await UpdateApproval.ReviewAsync(candidate, true, v => ReleaseChecksums.FetchAsync(v, blocked),
                () => { prompts++; return false; });
            starts++;
        });
        await vm.CheckAsync();
        int initial = prompts;
        await vm.InstallAsync();
        await vm.InstallAsync();
        Assert(prompts == initial + 2 && starts == 0 && vm.CanInstall && vm.Status.Contains("отменено"),
            "Cancelling started installation, prevented retry or reused a previous decision.");

        initial = prompts;
        foreach (var text in new[] { entry.Replace('a', 'b'), entry + "\n" + entry,
            "invalid", "", new string('b', 64) + "  " + file })
        {
            await Reject(() => UpdateApproval.ReviewAsync(package, true,
                _ => Task.FromResult(new ReleaseChecksums(text)), Accept));
        }
        using var missing = new HttpClient(new Endpoint(() => new(HttpStatusCode.NotFound)));
        using var tls = new HttpClient(new Endpoint(() => throw new HttpRequestException(HttpRequestError.SecureConnectionError)));
        foreach (var http in new[] { missing, tls })
            await Reject(() => UpdateApproval.ReviewAsync(package, true, v => ReleaseChecksums.FetchAsync(v, http), Accept));
        Assert(prompts == initial, "An integrity or trust failure offered an offline exception.");
        Console.WriteLine("PASS: client preflight, one-time offline choice, cancellation, strict automatic and integrity checks.");
    }
}
