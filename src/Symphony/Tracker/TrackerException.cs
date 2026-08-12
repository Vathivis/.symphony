namespace Symphony.Tracker;

public sealed class TrackerException : Exception {
	public TrackerException(string category, string message, Exception? innerException = null)
		: base(message, innerException) {
		Category = category;
	}

	public string Category { get; }
}
