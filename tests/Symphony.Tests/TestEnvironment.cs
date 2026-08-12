using Symphony.Configuration;

namespace Symphony.Tests;

internal sealed class TestEnvironment(
	IReadOnlyDictionary<string, string>? values = null,
	string? homeDirectory = null) : IEnvironmentVariables {
	private readonly IReadOnlyDictionary<string, string> _values = values
		?? new Dictionary<string, string>(StringComparer.Ordinal);

	public string HomeDirectory { get; } = homeDirectory ?? Path.GetTempPath();

	public string? GetValue(string name) => _values.TryGetValue(name, out var value) ? value : null;
}

internal sealed class TemporaryDirectory : IDisposable {
	public TemporaryDirectory() {
		Path = System.IO.Path.Combine(
			System.IO.Path.GetTempPath(),
			$"symphony-tests-{Guid.NewGuid():N}");
		Directory.CreateDirectory(Path);
	}

	public string Path { get; }

	public void Dispose() {
		if (Directory.Exists(Path)) {
			Directory.Delete(Path, recursive: true);
		}
	}
}
