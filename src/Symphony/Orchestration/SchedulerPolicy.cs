using Symphony.Configuration;
using Symphony.Domain;

namespace Symphony.Orchestration;

public static class SchedulerPolicy {
	public static IReadOnlyList<Issue> OrderCandidates(IEnumerable<Issue> issues) => issues
		.OrderBy(static issue => issue.Priority is >= 1 and <= 4 ? 0 : 1)
		.ThenBy(static issue => issue.Priority is >= 1 and <= 4 ? issue.Priority : null)
		.ThenBy(static issue => issue.CreatedAt.HasValue ? 0 : 1)
		.ThenBy(static issue => issue.CreatedAt)
		.ThenBy(static issue => issue.Identifier, StringComparer.Ordinal)
		.ToArray();

	public static bool IsTerminal(Issue issue, TrackerConfig config) =>
		ContainsState(config.TerminalStates, issue.State);

	public static bool IsActive(Issue issue, TrackerConfig config) =>
		ContainsState(config.ActiveStates, issue.State);

	public static bool IsRoutable(Issue issue, TrackerConfig config) {
		if (!issue.Dispatchable) {
			return false;
		}

		var labels = new HashSet<string>(
			IssueNormalization.NormalizeLabels(issue.Labels),
			StringComparer.Ordinal);
		return config.RequiredLabels.All(requiredLabel =>
			requiredLabel.Length > 0 && labels.Contains(requiredLabel.Trim().ToLowerInvariant()));
	}

	public static bool IsDispatchEligible(Issue issue, TrackerConfig config) =>
		IssueNormalization.HasRequiredFields(issue)
		&& IsActive(issue, config)
		&& !IsTerminal(issue, config)
		&& IsRoutable(issue, config);

	public static bool HasAvailableSlot(
		Issue issue,
		AgentConfig config,
		IEnumerable<Issue> runningIssues) {
		var running = runningIssues.ToArray();
		var globalAvailable = Math.Max(config.MaxConcurrentAgents - running.Length, 0);
		if (globalAvailable == 0) {
			return false;
		}

		var state = IssueNormalization.NormalizeState(issue.State);
		var stateLimit = config.MaxConcurrentAgentsByState.TryGetValue(state, out var configuredLimit)
			? configuredLimit
			: config.MaxConcurrentAgents;
		var stateRunning = running.Count(runningIssue =>
			IssueNormalization.NormalizeState(runningIssue.State) == state);
		return Math.Max(stateLimit - stateRunning, 0) > 0;
	}

	public static TimeSpan FailureRetryDelay(int attempt, int maximumBackoffMs) {
		ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
		var cap = Math.Max(maximumBackoffMs, 0);
		if (cap == 0) {
			return TimeSpan.Zero;
		}

		var exponent = Math.Min(attempt - 1, 30);
		var calculated = 10_000L * (1L << exponent);
		return TimeSpan.FromMilliseconds(Math.Min(calculated, cap));
	}

	public static TimeSpan ContinuationRetryDelay => TimeSpan.FromSeconds(1);

	private static bool ContainsState(IEnumerable<string> states, string state) {
		var normalized = IssueNormalization.NormalizeState(state);
		return states.Any(candidate => IssueNormalization.NormalizeState(candidate) == normalized);
	}
}
