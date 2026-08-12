using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Symphony.Configuration;
using Symphony.Orchestration;

namespace Symphony.Status;

public sealed partial class StatusServerHostedService(
	WorkflowRuntimeProvider workflowProvider,
	IRuntimeStateView stateView,
	SymphonyHostOptions hostOptions,
	TimeProvider timeProvider,
	ILogger<StatusServerHostedService> logger) : IHostedService, IAsyncDisposable {
	private WebApplication? _application;

	public string? BoundAddress { get; private set; }

	public async Task StartAsync(CancellationToken cancellationToken) {
		var port = hostOptions.PortOverride ?? workflowProvider.Current.Config.Server.Port;
		if (port is null) {
			return;
		}

		var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions {
			Args = [],
			ApplicationName = typeof(StatusServerHostedService).Assembly.GetName().Name,
			ContentRootPath = hostOptions.CurrentDirectory
		});
		builder.Logging.ClearProviders();
		builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port.Value));
		builder.Services.ConfigureHttpJsonOptions(options => {
			options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
			options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
		});

		var application = builder.Build();
		MapEndpoints(application);
		try {
			await application.StartAsync(cancellationToken).ConfigureAwait(false);
		}
		catch {
			await application.DisposeAsync().ConfigureAwait(false);
			throw;
		}

		_application = application;
		BoundAddress = application.Services
			.GetRequiredService<IServer>()
			.Features
			.Get<IServerAddressesFeature>()?
			.Addresses
			.SingleOrDefault();
		BoundAddress ??= $"http://127.0.0.1:{port.Value}";
		if (logger.IsEnabled(LogLevel.Information)) {
			LogStatusServerStarted(logger, BoundAddress);
		}
	}

	public async Task StopAsync(CancellationToken cancellationToken) {
		if (_application is not null) {
			await _application.StopAsync(cancellationToken).ConfigureAwait(false);
		}
	}

	public async ValueTask DisposeAsync() {
		if (_application is not null) {
			await _application.DisposeAsync().ConfigureAwait(false);
			_application = null;
		}
	}

	private void MapEndpoints(WebApplication application) {
		application.MapGet("/", () => Results.Content(
			RenderDashboard(stateView.GetSnapshot()),
			"text/html; charset=utf-8"));
		application.MapGet("/api/v1/state", () => {
			var snapshot = stateView.GetSnapshot();
			return Results.Ok(new StateResponse(
				snapshot.GeneratedAt,
				new StateCounts(snapshot.Running.Count, snapshot.Retrying.Count),
				snapshot.PollIntervalMs,
				snapshot.MaxConcurrentAgents,
				snapshot.WorkflowError,
				snapshot.Running,
				snapshot.Retrying,
				snapshot.CodexTotals,
				snapshot.RateLimits));
		});
		application.MapGet("/api/v1/{issueIdentifier}", (string issueIdentifier) => {
			var issue = stateView.FindIssue(issueIdentifier);
			return issue is null
				? Results.NotFound(new ErrorEnvelope(new ApiError(
					"issue_not_found",
					$"Issue '{issueIdentifier}' is not known to this process.")))
				: Results.Ok(new IssueResponse(
					issue.IssueIdentifier,
					issue.IssueId,
					issue.IssueUrl,
					issue.State,
					issue.Status,
					new WorkspaceResponse(issue.WorkspacePath),
					issue.Running,
					issue.Retry));
		});
		application.MapPost("/api/v1/refresh", () => Results.Json(
			new RefreshResponse(
				stateView.RequestRefresh(),
				Coalesced: false,
				timeProvider.GetUtcNow(),
				["poll", "reconcile"]),
			statusCode: StatusCodes.Status202Accepted));
		application.MapMethods(
			"/api/v1/refresh",
			[
				HttpMethods.Get,
				HttpMethods.Put,
				HttpMethods.Delete,
				HttpMethods.Patch,
				HttpMethods.Head,
				HttpMethods.Options
			],
			static () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
	}

	private static string RenderDashboard(OrchestratorSnapshot snapshot) {
		var html = new StringBuilder("""
			<!doctype html>
			<html lang="en">
			<head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>.symphony</title></head>
			<body><main><h1>.symphony</h1>
			""");
		html.Append("<p>Running: ").Append(snapshot.Running.Count)
			.Append(" · Retrying: ").Append(snapshot.Retrying.Count)
			.Append(" · Tokens: ").Append(snapshot.CodexTotals.TotalTokens).Append("</p>");
		if (snapshot.WorkflowError is not null) {
			html.Append("<p>Workflow error: ")
				.Append(WebUtility.HtmlEncode(snapshot.WorkflowError))
				.Append("</p>");
		}

		html.Append("<h2>Running</h2><ul>");
		foreach (var row in snapshot.Running) {
			html.Append("<li>")
				.Append(WebUtility.HtmlEncode(row.IssueIdentifier))
				.Append(" — ")
				.Append(WebUtility.HtmlEncode(row.State))
				.Append("</li>");
		}

		html.Append("</ul><h2>Retrying</h2><ul>");
		foreach (var row in snapshot.Retrying) {
			html.Append("<li>")
				.Append(WebUtility.HtmlEncode(row.IssueIdentifier))
				.Append(" — attempt ")
				.Append(row.Attempt)
				.Append("</li>");
		}

		return html.Append("</ul></main></body></html>").ToString();
	}

	private sealed record StateCounts(int Running, int Retrying);

	private sealed record StateResponse(
		DateTimeOffset GeneratedAt,
		StateCounts Counts,
		int PollIntervalMs,
		int MaxConcurrentAgents,
		string? WorkflowError,
		IReadOnlyList<RunningSnapshot> Running,
		IReadOnlyList<RetrySnapshot> Retrying,
		CodexTotalsSnapshot CodexTotals,
		System.Text.Json.Nodes.JsonObject? RateLimits);

	private sealed record WorkspaceResponse(string? Path);

	private sealed record IssueResponse(
		string IssueIdentifier,
		string IssueId,
		string? IssueUrl,
		string State,
		string Status,
		WorkspaceResponse Workspace,
		RunningSnapshot? Running,
		RetrySnapshot? Retry);

	private sealed record RefreshResponse(
		bool Queued,
		bool Coalesced,
		DateTimeOffset RequestedAt,
		IReadOnlyList<string> Operations);

	private sealed record ErrorEnvelope(ApiError Error);
	private sealed record ApiError(string Code, string Message);

	[LoggerMessage(
		EventId = 6001,
		Level = LogLevel.Information,
		Message = "event=status_server_started address={Address}")]
	private static partial void LogStatusServerStarted(ILogger logger, string address);
}
