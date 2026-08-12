namespace Symphony.Codex;

public interface IAppServerProcess : IAsyncDisposable {
	int ProcessId { get; }
	string AgentWorkingDirectory { get; }
	TextWriter StandardInput { get; }
	TextReader StandardOutput { get; }
	TextReader StandardError { get; }

	Task<int> WaitForExitAsync(CancellationToken cancellationToken);
	void Kill();
}

public interface IAppServerProcessFactory {
	IAppServerProcess Start(CodexProcessLaunch launch);
}
