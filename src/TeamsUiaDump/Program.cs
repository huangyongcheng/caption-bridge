using System.Text;
using FlaUI.UIA3;
using TeamsUiaDump;

Console.OutputEncoding = Encoding.UTF8;

Options options;
try
{
    options = Options.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Options.Usage);
    return 2;
}

if (options.Help)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // let the current pass finish and the log flush
    cts.Cancel();
};

try
{
    using var automation = new UIA3Automation();
    return options.Mode switch
    {
        Mode.List => Commands.List(automation, options),
        Mode.Find => Commands.Find(automation, options, cts.Token),
        Mode.Watch => new Watcher(automation, options).Run(cts.Token),
        _ => Commands.Dump(automation, options, cts.Token),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex}");
    return 1;
}
