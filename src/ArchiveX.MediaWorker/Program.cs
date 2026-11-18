using ArchiveX.Preview.Isolation;

namespace ArchiveX.MediaWorker;

/// <summary>
/// Entry point of the decoder worker. Talks only over its standard input and output, which ArchiveX connects to private anonymous
/// pipes; it refuses to run interactively so it cannot be mistaken for a tool. Exits when ArchiveX closes the pipe or ends.
/// </summary>
public static class Program
{
    [MTAThread]
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args is not ["--archivex-media-worker"] || !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            return 2;
        }

        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        return await MediaWorkerServer.RunAsync(input, output).ConfigureAwait(false);
    }
}
