using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Orchestration;
using Symphony.Status;
using Symphony.Tracker;
using Symphony.Workspace;

namespace Symphony.Hosting;

public static class SymphonyServiceCollectionExtensions {
	public static IServiceCollection AddSymphony(
		this IServiceCollection services,
		SymphonyHostOptions hostOptions) {
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(hostOptions);

		services.AddSingleton(hostOptions);
		services.AddSingleton(TimeProvider.System);
		services.AddSingleton<IEnvironmentVariables, SystemEnvironmentVariables>();
		services.AddSingleton<ITrackerAdapterProfile, LinearTrackerProfile>();
		services.AddSingleton<ITrackerAdapterRegistry, TrackerAdapterRegistry>();
		services.AddSingleton<ServiceConfigParser>();
		services.AddSingleton<WorkflowRuntimeProvider>();

		services.AddHttpClient<LinearIssueTrackerClient>(client =>
			client.Timeout = Timeout.InfiniteTimeSpan);
		services.AddSingleton<IIssueTrackerClient>(provider =>
			provider.GetRequiredService<LinearIssueTrackerClient>());
		services.AddSingleton<IIssueTrackerClientRegistry, IssueTrackerClientRegistry>();

		services.AddSingleton<WorkspaceHookRunner>();
		services.AddSingleton<WorkspaceManager>();
		services.AddSingleton<IAppServerProcessFactory, AppServerProcessFactory>();
		services.AddSingleton<ICodexAppServerClient, CodexAppServerClient>();
		services.AddSingleton<IAgentWorkerRunner, AgentWorkerRunner>();

		services.AddSingleton<SymphonyOrchestrator>();
		services.AddSingleton<IRuntimeStateView>(provider =>
			provider.GetRequiredService<SymphonyOrchestrator>());
		services.AddSingleton<IHostedService>(provider =>
			provider.GetRequiredService<SymphonyOrchestrator>());
		services.AddHostedService<StatusServerHostedService>();
		return services;
	}
}
