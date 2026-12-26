namespace frontend.Services;

internal static class EngineOutput
{
    // Installed v1 launchers keep only the last stdout line on failure.
    internal static void WriteFailure(TextWriter output, Exception error) =>
        output.WriteLine(error.Message.ReplaceLineEndings(" "));
}
