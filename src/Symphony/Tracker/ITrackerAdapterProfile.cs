using System.Text.Json.Nodes;
using Symphony.Configuration;

namespace Symphony.Tracker;

public sealed record TrackerProviderResolution(
	JsonObject Provider,
	IReadOnlySet<string> SecretEnvironmentNames);

public interface ITrackerAdapterProfile {
	string Kind { get; }
	IReadOnlyList<string>? DefaultActiveStates { get; }
	IReadOnlyList<string>? DefaultTerminalStates { get; }

	TrackerProviderResolution ResolveAndValidateProvider(
		JsonObject provider,
		IEnvironmentVariables environment);
}

public interface ITrackerAdapterRegistry {
	bool TryGet(string kind, out ITrackerAdapterProfile profile);
}

public sealed class TrackerAdapterRegistry(IEnumerable<ITrackerAdapterProfile> profiles) : ITrackerAdapterRegistry {
	private readonly Dictionary<string, ITrackerAdapterProfile> _profiles = profiles
		.GroupBy(static profile => profile.Kind, StringComparer.OrdinalIgnoreCase)
		.ToDictionary(static group => group.Key, static group => group.Single(), StringComparer.OrdinalIgnoreCase);

	public bool TryGet(string kind, out ITrackerAdapterProfile profile) =>
		_profiles.TryGetValue(kind, out profile!);
}
