namespace Symphony.Configuration;

public interface IEnvironmentVariables {
	string? GetValue(string name);
	string HomeDirectory { get; }
}

public sealed class SystemEnvironmentVariables : IEnvironmentVariables {
	public string? GetValue(string name) => Environment.GetEnvironmentVariable(name);

	public string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
