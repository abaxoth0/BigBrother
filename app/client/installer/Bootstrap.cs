using BigBrother.Security;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace frontend.Services;

public static partial class ClientUpdates
{
    private static string EnginePath(string work) => UpdateSnapshot.SafePath(work, "payload/" + InstallerPath);

    private static FileStream CheckPackage(UpdateTransaction transaction, string work)
    {
        if (DriverUpdate.Pending) throw new IOException(RestartMessage);
        var versionFile = UpdateSnapshot.SafePath(transaction.Install, "client-version.txt");
        var sourceVersion = File.ReadAllText(versionFile).Trim();
        if (transaction.Managed) ManagedUpdates.RequireApprovedLocation(transaction.Update);
        if (sourceVersion != transaction.SourceVersion ||
            !transaction.Update.IsNewerThan(sourceVersion))
            throw new IOException("The installation changed after this update was prepared.");
        var package = Path.Combine(work, "package.exe");
        RequireLocal(package);
        VerifyRelease(transaction.Update, transaction.Install);
        AssertPrivate(package, false);
        GitHubReview.RequireMatch(transaction.GitHub, transaction.Update,
            ReleaseChecksums.Enabled(server: false), transaction.Managed);
        var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length != transaction.Update.Size ||
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)) != transaction.Update.Sha256)
                throw new IOException("Update package verification failed.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static async Task ExtractAsync(string work, UpdateTransaction transaction, Action<string> progress)
    {
        using var verified = CheckPackage(transaction, work);
        var package = verified.Name;
        var payload = Path.Combine(work, "payload");
        if (Directory.Exists(payload)) throw new IOException("Expected a fresh extraction directory.");
        PrivateDirectory(payload);
        var temporary = Path.Combine(work, "temp");
        PrivateDirectory(temporary);
        progress("Подготовка обновления…");
        using (var extraction = Process.Start(new ProcessStartInfo(package) {
            UseShellExecute = false, WorkingDirectory = work,
            Environment = { ["TEMP"] = temporary, ["TMP"] = temporary },
            Arguments = $"/EXTRACTONLY=1 /PAYLOADFORMAT=2 /DIR=\"{payload}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=\"{Path.Combine(work, "extract.log")}\""
        }) ?? throw new IOException("Could not extract the update."))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try { await extraction.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { extraction.Kill(true); extraction.WaitForExit(); throw new IOException("Update extraction timed out."); }
            if (extraction.ExitCode != 0) throw new IOException("Update extraction failed: " + extraction.ExitCode);
        }
        var engine = EnginePath(work);
        AssertPrivate(engine, false, false);
        transaction.EngineHash = UpdateSnapshot.Hash(engine);
        UpdateSnapshot.WriteJson(Journal(work), transaction, CreatePrivateFile);
    }

    internal static async Task<bool> BootstrapAsync(string work, Action<string> progress)
    {
        string engine;
        string install;
        using (LockUpdates())
        {
            var transaction = ReadTransaction(work);
            install = transaction.Install;
            engine = EnginePath(work);
            if (transaction.Phase == "downloaded" && transaction.EngineHash == null)
                await ExtractAsync(work, transaction, progress);
            AssertPrivate(engine, false, false);
            if (UpdateSnapshot.Hash(engine) != transaction.EngineHash)
                throw new IOException("The staged update engine changed.");
        }

        var start = new ProcessStartInfo(engine) {
            UseShellExecute = false, WorkingDirectory = work, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "--execute-v1", work }
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not launch the release installer.");
        string? last = null;
        while (await process.StandardOutput.ReadLineAsync() is string line)
            progress(last = line);
        await process.WaitForExitAsync();
        ReclaimFinishedUpdates(install);
        return process.ExitCode switch {
            0 => false,
            3010 => true,
            _ => throw new IOException(last ?? $"Installer exited with code {process.ExitCode}.")
        };
    }

    internal static bool NeedsRestart(string work) => DriverUpdate.Waiting(work) &&
        ReadTransaction(work).Phase == "awaiting-reboot";
}
