using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Symphony.Configuration;
using Symphony.Orchestration;
using Symphony.Tracker;

namespace Symphony.Hosting;

public static class SymphonyApplication {
	public static async Task<int> RunAsync(
		IReadOnlyList<string> arguments,
		TextWriter? output = null,
		TextWriter? error = null,
		CancellationToken cancellationToken = default) => await RunAsync(
		arguments,
		Directory.GetCurrentDirectory(),
		output,
		error,
		cancellationToken).ConfigureAwait(false);

	public static async Task<int> RunAsync(
		IReadOnlyList<string> arguments,
		string currentDirectory,
		TextWriter? output = null,
		TextWriter? error = null,
		CancellationToken cancellationToken = default) {
		ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);
		output ??= Console.Out;
		error ??= Console.Error;

		CommandLineOptions options;
		try {
			options = CommandLineOptions.Parse(arguments);
		}
		catch (CommandLineException exception) {
			await error.WriteLineAsync($"error: {exception.Message}").ConfigureAwait(false);
			await error.WriteLineAsync("Use --help for usage.").ConfigureAwait(false);
			return 2;
		}

		if (options.ShowHelp) {
			await output.WriteLineAsync(HelpText).ConfigureAwait(false);
			return 0;
		}

		if (options.ShowVersion) {
			await output.WriteLineAsync(GetVersion()).ConfigureAwait(false);
			return 0;
		}

		try {
			var builder = Host.CreateApplicationBuilder([]);
			builder.Logging.ClearProviders();
			builder.Logging.AddSimpleConsole(console => {
				console.SingleLine = true;
				console.IncludeScopes = true;
				console.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffK ";
			});
			builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);
			builder.Services.Configure<HostOptions>(host =>
				host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);
			builder.Services.AddSymphony(new SymphonyHostOptions(
				options.WorkflowPath,
				Path.GetFullPath(currentDirectory),
				options.Port));

			using var host = builder.Build();
			var orchestrator = host.Services.GetRequiredService<SymphonyOrchestrator>();
			await host.RunAsync(cancellationToken).ConfigureAwait(false);
			if (orchestrator.FatalException is not null) {
				await WriteFailureAsync(error, orchestrator.FatalException).ConfigureAwait(false);
				return 1;
			}

			return 0;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			return 0;
		}
		catch (Exception exception) when (exception is WorkflowException
			or TrackerException
			or IOException
			or UnauthorizedAccessException
			or InvalidOperationException) {
			await WriteFailureAsync(error, exception).ConfigureAwait(false);
			return 1;
		}
		catch (Exception exception) {
			await WriteFailureAsync(error, exception).ConfigureAwait(false);
			return 1;
		}
	}

	private static Task WriteFailureAsync(TextWriter error, Exception exception) {
		var category = exception switch {
			WorkflowException workflow => workflow.Code,
			TrackerException tracker => tracker.Category,
			_ => "host_failure"
		};
		return error.WriteLineAsync($"error: {category}: {exception.Message}");
	}

	private static string GetVersion() {
		var assembly = typeof(SymphonyApplication).Assembly;
		return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
			?? assembly.GetName().Version?.ToString()
			?? "unknown";
	}

	private const string HelpText = """
		.symphony - run OpenAI Symphony workflows with .NET

		Usage:
		  Symphony [path-to-WORKFLOW.md] [--port <0-65535>]

		Arguments:
		  path-to-WORKFLOW.md  Workflow file. Default: ./WORKFLOW.md

		Options:
		  --port <port>         Enable the loopback status server. CLI overrides server.port.
		  -h, --help            Show this help.
		  -v, --version         Show the version.
		""";
}
