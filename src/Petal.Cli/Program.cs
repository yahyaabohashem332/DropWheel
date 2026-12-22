using System.Globalization;
using System.Text;

namespace Petal.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        // Output is meant for scripts as much as people: the same numbers whatever the PC's region.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C stops the work cleanly; partial results are removed by the engines.
            e.Cancel = true;
            cancel.Cancel();
        };
        bool allowed = await StoreLicence.AllowsAsync();
        // An assistant runs "petal mcp" for its tools: it always starts, and says in each answer if the trial is over.
        if (args.Length > 0 && args[0].Equals("mcp", StringComparison.OrdinalIgnoreCase))
            return await McpHost.RunAsync(allowed, cancel.Token);
        if (!allowed)
        {
            Console.Error.WriteLine("DropWheel's trial is over. Buy DropWheel in the Microsoft Store to keep using it, the command line included.");
            return Cli.TrialOver;
        }
        var cli = new Cli(Console.Out, Console.Error, showProgress: !Console.IsErrorRedirected);
        return await cli.RunAsync(args, cancel.Token);
    }
}
