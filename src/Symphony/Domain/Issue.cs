using System.Text.Json.Nodes;

namespace Symphony.Domain;

public sealed record IssueBlocker(
	string? Id,
	string? Identifier,
	string? State);

public sealed record Issue {
	public required string Id { get; init; }
	public JsonObject? NativeRef { get; init; }
	public required string Identifier { get; init; }
	public required string Title { get; init; }
	public string? Description { get; init; }
	public int? Priority { get; init; }
	public required string State { get; init; }
	public string? BranchName { get; init; }
	public string? Url { get; init; }
	public string? AssigneeId { get; init; }
	public IReadOnlyList<string> Labels { get; init; } = [];
	public IReadOnlyList<IssueBlocker> BlockedBy { get; init; } = [];
	public required bool Dispatchable { get; init; }
	public DateTimeOffset? CreatedAt { get; init; }
	public DateTimeOffset? UpdatedAt { get; init; }

	public Issue Snapshot() => this with {
		NativeRef = NativeRef?.DeepClone().AsObject(),
		Labels = [.. Labels],
		BlockedBy = [.. BlockedBy]
	};
}
