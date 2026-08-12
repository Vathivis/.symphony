using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Symphony.Configuration;

public sealed record WorkflowRefreshResult(
	WorkflowRuntime Runtime,
	bool Changed,
	Exception? ReloadError);

public sealed partial class WorkflowRuntimeProvider(
	ServiceConfigParser parser,
	ILogger<WorkflowRuntimeProvider> logger) : IDisposable {
	private readonly SemaphoreSlim _reloadLock = new(1, 1);
	private WorkflowRuntime? _current;
	private string? _fingerprint;
	private string? _explicitPath;
	private string? _currentDirectory;

	public WorkflowRuntime Current => _current
		?? throw new InvalidOperationException("The workflow runtime has not been initialized.");

	public Exception? LastReloadError { get; private set; }

	public void Dispose() {
		_reloadLock.Dispose();
		GC.SuppressFinalize(this);
	}

	public async Task<WorkflowRuntime> InitializeAsync(
		string? explicitPath,
		string currentDirectory,
		CancellationToken cancellationToken) {
		await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			_explicitPath = explicitPath;
			_currentDirectory = currentDirectory;
			var document = await WorkflowLoader.LoadAsync(
				explicitPath,
				currentDirectory,
				cancellationToken).ConfigureAwait(false);
			var runtime = parser.Parse(document);
			_current = runtime;
			_fingerprint = ComputeFingerprint(document);
			LastReloadError = null;
			LogWorkflowLoaded(logger, document.Path);
			return runtime;
		}
		finally {
			_reloadLock.Release();
		}
	}

	public async Task<WorkflowRefreshResult> RefreshAsync(CancellationToken cancellationToken) {
		await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			if (_current is null || _currentDirectory is null) {
				throw new InvalidOperationException("The workflow runtime has not been initialized.");
			}

			try {
				var document = await WorkflowLoader.LoadAsync(
					_explicitPath,
					_currentDirectory,
					cancellationToken).ConfigureAwait(false);
				var fingerprint = ComputeFingerprint(document);
				var runtime = parser.Parse(document);
				var changed = !string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal);
				_current = runtime;
				_fingerprint = fingerprint;
				LastReloadError = null;
				if (changed) {
					LogWorkflowReloaded(logger, document.Path);
				}

				return new WorkflowRefreshResult(runtime, changed, ReloadError: null);
			}
			catch (Exception exception) when (exception is WorkflowException or Tracker.TrackerException) {
				LastReloadError = exception;
				LogWorkflowReloadFailed(logger, _current.Document.Path, exception.Message, exception);
				return new WorkflowRefreshResult(_current, Changed: false, ReloadError: exception);
			}
		}
		finally {
			_reloadLock.Release();
		}
	}

	private static string ComputeFingerprint(WorkflowDocument document) {
		var content = string.Concat(
			document.Config.ToJsonString(),
			"\0",
			document.PromptTemplate);
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
	}

	[LoggerMessage(
		EventId = 1201,
		Level = LogLevel.Information,
		Message = "event=workflow_loaded workflow_path={WorkflowPath}")]
	private static partial void LogWorkflowLoaded(ILogger logger, string workflowPath);

	[LoggerMessage(
		EventId = 1202,
		Level = LogLevel.Information,
		Message = "event=workflow_reloaded workflow_path={WorkflowPath}")]
	private static partial void LogWorkflowReloaded(ILogger logger, string workflowPath);

	[LoggerMessage(
		EventId = 1203,
		Level = LogLevel.Error,
		Message = "event=workflow_reload_failed workflow_path={WorkflowPath} error={Error}")]
	private static partial void LogWorkflowReloadFailed(
		ILogger logger,
		string workflowPath,
		string error,
		Exception exception);
}
