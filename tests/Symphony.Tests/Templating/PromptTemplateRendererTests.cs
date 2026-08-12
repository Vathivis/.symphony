using System.Text.Json.Nodes;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Templating;

namespace Symphony.Tests.Templating;

public sealed class PromptTemplateRendererTests {
	[Fact]
	public async Task RendersEveryNormalizedIssueFieldAndAttempt() {
		const string source = """
			{{ issue.id }}|{{ issue.native_ref.ticket_id }}|{{ issue.identifier }}|{{ issue.title }}|
			{{ issue.description }}|{{ issue.priority }}|{{ issue.state }}|{{ issue.branch_name }}|
			{{ issue.url }}|{{ issue.assignee_id }}|{{ issue.labels | join: "," }}|
			{{ issue.blocked_by[0].identifier }}|{{ issue.dispatchable }}|{{ attempt }}
			""";

		var result = await PromptTemplateRenderer.RenderAsync(source, CreateIssue(), attempt: 3);

		Assert.Contains("opaque-id|native-ticket|ABC-123|Fix it", result, StringComparison.Ordinal);
		Assert.Contains("one,two", result, StringComparison.Ordinal);
		Assert.Contains("ABC-1|true|3", result, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public async Task FirstAttemptIsDefinedAsNull() {
		const string source = "{% if attempt %}retry{% else %}first{% endif %}";

		var result = await PromptTemplateRenderer.RenderAsync(source, CreateIssue(), attempt: null);

		Assert.Equal("first", result);
	}

	[Fact]
	public async Task UnknownVariableFailsWithTypedError() {
		var exception = await Assert.ThrowsAsync<WorkflowException>(
			() => PromptTemplateRenderer.RenderAsync("{{ missing.value }}", CreateIssue(), null));

		Assert.Equal(WorkflowErrorCode.TemplateRenderError, exception.Code);
	}

	[Fact]
	public async Task UnknownFilterFailsWithTypedError() {
		var exception = await Assert.ThrowsAsync<WorkflowException>(
			() => PromptTemplateRenderer.RenderAsync("{{ issue.title | not_a_filter }}", CreateIssue(), null));

		Assert.Equal(WorkflowErrorCode.TemplateRenderError, exception.Code);
	}

	[Fact]
	public async Task BlankTemplateUsesMinimalFallback() {
		var result = await PromptTemplateRenderer.RenderAsync("  ", CreateIssue(), null);

		Assert.Contains("ABC-123", result, StringComparison.Ordinal);
		Assert.Contains("Fix it", result, StringComparison.Ordinal);
	}

	private static Issue CreateIssue() => new() {
		Id = "opaque-id",
		NativeRef = new JsonObject { ["ticket_id"] = "native-ticket" },
		Identifier = "ABC-123",
		Title = "Fix it",
		Description = "Description",
		Priority = 1,
		State = "In Progress",
		BranchName = "feature/abc-123",
		Url = "https://linear.app/example/ABC-123",
		AssigneeId = "user-1",
		Labels = ["one", "two"],
		BlockedBy = [new IssueBlocker("blocker-id", "ABC-1", "Done")],
		Dispatchable = true,
		CreatedAt = new DateTimeOffset(2026, 8, 11, 12, 0, 0, TimeSpan.Zero),
		UpdatedAt = new DateTimeOffset(2026, 8, 11, 13, 0, 0, TimeSpan.Zero)
	};
}
