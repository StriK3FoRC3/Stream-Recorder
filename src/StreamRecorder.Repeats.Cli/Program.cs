using System.ComponentModel;
using System.Text;
using StreamRecorder.Repeats.Cli;
using StreamRecorder.Repeats.Cli.Commands;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

// Add new commands here.
ICommand[] commands = [new ScanCommand(), new CompareCommand(), new EvalCommand(), new ReportCommand()];

ICommand? command = args.Length == 0 ? null : commands.FirstOrDefault(c => c.Name == args[0]);
if (command is null)
{
    Console.Error.WriteLine("Usage:");
    foreach (ICommand c in commands)
        Console.Error.WriteLine("  " + c.Usage);
    return 2;
}

try
{
    return await command.RunAsync(args[1..], cancel.Token);
}
catch (UsageException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Usage: " + command.Usage);
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Stopped.");
    return 130;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception
                              or StreamRecorder.Repeats.FingerprintException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}
