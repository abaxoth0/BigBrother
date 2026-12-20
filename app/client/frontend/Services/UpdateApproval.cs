using BigBrother.Security;
using System.IO;

namespace frontend.Services;

// This receipt travels only through the local approval pipe and the protected journal.
public sealed record GitHubReview(string Version, string File, string Sha256, bool Skipped)
{
    internal static void RequireMatch(GitHubReview? review, ClientUpdate update, bool enabled, bool managed)
    {
        if (review == null && !enabled) return;
        if (review == null || review.Version != update.Version || review.File != update.File ||
            review.Sha256 != update.Sha256 || (managed && review.Skipped))
            throw new IOException("Проверка GitHub не соответствует обновлению. Проверьте обновления ещё раз.");
    }
}

internal sealed record UpdateApproval(ClientUpdate Package, GitHubReview? GitHub)
{
    internal static async Task<UpdateApproval> ReviewAsync(ClientUpdate update, bool enabled,
        Func<string, Task<ReleaseChecksums>> fetch, Func<bool>? confirmOffline = null)
    {
        update.Validate();
        var package = update with { ReleaseNotes = null };
        if (!enabled) return new(package, null);

        bool skipped = false;
        try
        {
            var sums = await fetch(update.Version);
            sums.Verify(update.File, update.Sha256);
        }
        catch (ReleaseUnavailableException) when (confirmOffline != null)
        {
            if (!confirmOffline()) throw new OperationCanceledException();
            skipped = true;
        }
        return new(package, new GitHubReview(update.Version, update.File, update.Sha256, skipped));
    }
}
