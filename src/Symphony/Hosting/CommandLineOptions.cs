using System.Globalization;

namespace Symphony.Hosting;

public sealed record CommandLineOptions(
	string? WorkflowPath,
	int? Port,
	bool ShowHelp,
	bool ShowVersion) {
	public static CommandLineOptions Parse(IReadOnlyList<string> arguments) {
		ArgumentNullException.ThrowIfNull(arguments);
		string? workflowPath = null;
		int? port = null;
		var showHelp = false;
		var showVersion = false;
		var positionalOnly = false;

		for (var index = 0; index < arguments.Count; index++) {
			var argument = arguments[index];
			if (!positionalOnly && argument == "--") {
				positionalOnly = true;
				continue;
			}

			if (!positionalOnly && argument is "-h" or "--help") {
				showHelp = true;
				continue;
			}

			if (!positionalOnly && argument is "-v" or "--version") {
				showVersion = true;
				continue;
			}

			if (!positionalOnly && argument == "--port") {
				if (index + 1 >= arguments.Count) {
					throw new CommandLineException("--port requires an integer value.");
				}

				port = ParsePort(arguments[++index], port);
				continue;
			}

			if (!positionalOnly && argument.StartsWith("--port=", StringComparison.Ordinal)) {
				port = ParsePort(argument[7..], port);
				continue;
			}

			if (!positionalOnly && argument.StartsWith('-')) {
				throw new CommandLineException($"Unknown option '{argument}'.");
			}

			if (workflowPath is not null) {
				throw new CommandLineException("Only one workflow path can be specified.");
			}

			workflowPath = argument;
		}

		return new CommandLineOptions(workflowPath, port, showHelp, showVersion);
	}

	private static int ParsePort(string value, int? currentPort) {
		if (currentPort is not null) {
			throw new CommandLineException("--port can be specified only once.");
		}

		if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
			|| port is < 0 or > 65_535) {
			throw new CommandLineException("--port must be an integer from 0 through 65535.");
		}

		return port;
	}
}

public sealed class CommandLineException(string message) : Exception(message);
