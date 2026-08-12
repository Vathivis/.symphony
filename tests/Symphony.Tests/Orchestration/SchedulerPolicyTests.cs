using System.Text.Json.Nodes;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Orchestration;

namespace Symphony.Tests.Orchestration;

public sealed class SchedulerPolicyTests {
	[Fact]
	public void OrdersPriorityThenCreationThenIdentifier() {
		var oldest = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
		var newest = oldest.AddDays(1);
		var ordered = SchedulerPolicy.OrderCandidates(
		[
			CreateIssue("Z", priority: null, createdAt: null),
			CreateIssue("B", priority: 1, createdAt: newest),
			CreateIssue("A", priority: 1, createdAt: newest),
			CreateIssue("C", priority: 2, createdAt: oldest),
			CreateIssue("D", priority: 0, createdAt: oldest)
		]);

		Assert.Equal(["A", "B", "C", "D", "Z"], ordered.Select(static issue => issue.Identifier));
	}

	[Fact]
	public void RoutabilityRequiresDispatchableAndEveryLabelWhileEligibilityAlsoRequiresState() {
		var tracker = CreateTracker(requiredLabels: [" symphony ", "BUG"]);
		var issue = CreateIssue("ABC-1") with { Labels = ["Bug", "SYMPHONY"] };

		Assert.True(SchedulerPolicy.IsRoutable(issue, tracker));
		Assert.False(SchedulerPolicy.IsRoutable(issue with { Dispatchable = false }, tracker));
		Assert.True(SchedulerPolicy.IsRoutable(issue with { State = "Backlog" }, tracker));
		Assert.False(SchedulerPolicy.IsDispatchEligible(issue with { State = "Backlog" }, tracker));
		Assert.False(SchedulerPolicy.IsRoutable(issue with { Labels = ["bug"] }, tracker));
		Assert.False(SchedulerPolicy.IsRoutable(issue, tracker with { RequiredLabels = [""] }));
	}

	[Fact]
	public void SlotCheckAppliesGlobalAndNormalizedStateLimits() {
		var config = new AgentConfig(
			3,
			20,
			300_000,
			new Dictionary<string, int> { ["in progress"] = 1 });
		var candidate = CreateIssue("C") with { State = " In Progress " };

		Assert.False(SchedulerPolicy.HasAvailableSlot(
			candidate,
			config,
			[CreateIssue("A") with { State = "in progress" }]));
		Assert.True(SchedulerPolicy.HasAvailableSlot(
			CreateIssue("Todo"),
			config,
			[CreateIssue("A") with { State = "in progress" }]));
		Assert.False(SchedulerPolicy.HasAvailableSlot(
			CreateIssue("Todo"),
			config,
			[CreateIssue("A"), CreateIssue("B"), CreateIssue("D")]));
	}

	[Fact]
	public void RetryBackoffStartsAtTenSecondsAndCaps() {
		Assert.Equal(TimeSpan.FromSeconds(1), SchedulerPolicy.ContinuationRetryDelay);
		Assert.Equal(TimeSpan.FromSeconds(10), SchedulerPolicy.FailureRetryDelay(1, 300_000));
		Assert.Equal(TimeSpan.FromSeconds(20), SchedulerPolicy.FailureRetryDelay(2, 300_000));
		Assert.Equal(TimeSpan.FromMinutes(5), SchedulerPolicy.FailureRetryDelay(20, 300_000));
	}

	private static TrackerConfig CreateTracker(IReadOnlyList<string>? requiredLabels = null) => new(
		"linear",
		new JsonObject(),
		requiredLabels ?? [],
		["Todo", "In Progress"],
		["Done", "Closed"],
		new HashSet<string>(StringComparer.OrdinalIgnoreCase));

	private static Issue CreateIssue(
		string identifier,
		int? priority = 1,
		DateTimeOffset? createdAt = null) => new() {
			Id = $"id-{identifier}",
			Identifier = identifier,
			Title = $"Issue {identifier}",
			Priority = priority,
			State = "Todo",
			Dispatchable = true,
			CreatedAt = createdAt
		};
}
