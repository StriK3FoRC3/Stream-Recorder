using System.Globalization;

namespace StreamRecorder.Repeats.Cli;

internal interface ICommand
{
    string Name { get; }
    string Usage { get; }
    Task<int> RunAsync(string[] args, CancellationToken cancellationToken);
}

internal sealed class UsageException(string message) : Exception(message);

/// <summary>Positional arguments, "--name value" options and "--name" flags.</summary>
internal sealed class Arguments
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public List<string> Positional { get; } = [];

    public static Arguments Parse(string[] args, string[] options, string[]? flags = null)
    {
        var result = new Arguments();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
                throw new UsageException("An argument is empty.");
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                result.Positional.Add(arg);
            else if (flags?.Contains(arg) == true)
                result._values[arg] = "";
            else if (!options.Contains(arg))
                throw new UsageException($"Unknown option: {arg}");
            else if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new UsageException($"{arg} needs a value.");
            else
                result._values[arg] = args[++i];
        }
        return result;
    }

    public string? Value(string name) => _values.GetValueOrDefault(name);

    public bool Flag(string name) => _values.ContainsKey(name);

    public int Number(string name, int fallback, int min)
    {
        string? text = Value(name);
        if (text is null) return fallback;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min
            ? value
            : throw new UsageException($"{name} needs a whole number, {min} or more.");
    }
}
