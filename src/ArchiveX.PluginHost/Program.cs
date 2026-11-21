using ArchiveX.PluginHost;

// ArchiveX starts this process itself (AppContainer, job object, pipes as standard handles). Started any other way it does nothing.
if (args.Length != 1 || args[0] != "--archivex-plugin-host")
{
    return 2;
}

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();

// Plugin code must not write into the protocol stream by accident: Console output goes nowhere from here on.
Console.SetOut(TextWriter.Null);
Console.SetError(TextWriter.Null);
Console.SetIn(TextReader.Null);

return await new PluginHostServer(input, output).RunAsync().ConfigureAwait(false);
