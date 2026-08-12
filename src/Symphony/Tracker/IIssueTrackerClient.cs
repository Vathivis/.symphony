using Symphony.Configuration;
using Symphony.Domain;

namespace Symphony.Tracker;

public interface IIssueTrackerClient {
	string Kind { get; }

	Task<IReadOnlyList<Issue>> FetchIssuesByStatesAsync(
		TrackerConfig config,
		IReadOnlyCollection<string> stateNames,
		CancellationToken cancellationToken);

	Task<IReadOnlyList<Issue>> FetchIssuesByIdsAsync(
		TrackerConfig config,
		IReadOnlyCollection<string> issueIds,
		CancellationToken cancellationToken);
}

public interface IIssueTrackerClientRegistry {
	bool TryGet(string kind, out IIssueTrackerClient client);
}

public sealed class IssueTrackerClientRegistry(IEnumerable<IIssueTrackerClient> clients)
	: IIssueTrackerClientRegistry {
	private readonly Dictionary<string, IIssueTrackerClient> _clients = clients
		.GroupBy(static client => client.Kind, StringComparer.OrdinalIgnoreCase)
		.ToDictionary(static group => group.Key, static group => group.Single(), StringComparer.OrdinalIgnoreCase);

	public bool TryGet(string kind, out IIssueTrackerClient client) =>
		_clients.TryGetValue(kind, out client!);
}
