namespace Symphony.Configuration;

public sealed class WorkflowException : Exception {
	public WorkflowException(string code, string message, string? workflowPath = null, Exception? innerException = null)
		: base(message, innerException) {
		Code = code;
		WorkflowPath = workflowPath;
	}

	public string Code { get; }
	public string? WorkflowPath { get; }
}
