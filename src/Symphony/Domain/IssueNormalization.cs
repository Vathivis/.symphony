namespace Symphony.Domain;

public static class IssueNormalization {
	public static string NormalizeState(string? state) =>
		(state ?? string.Empty).Trim().ToLowerInvariant();

	public static IReadOnlyList<string> NormalizeLabels(IEnumerable<string?> labels) => labels
		.Where(static label => !string.IsNullOrWhiteSpace(label))
		.Select(static label => label!.Trim().ToLowerInvariant())
		.Distinct(StringComparer.Ordinal)
		.ToArray();

	public static bool HasRequiredFields(Issue issue) =>
		!string.IsNullOrWhiteSpace(issue.Id)
		&& !string.IsNullOrWhiteSpace(issue.Identifier)
		&& !string.IsNullOrWhiteSpace(issue.Title)
		&& !string.IsNullOrWhiteSpace(issue.State);
}
