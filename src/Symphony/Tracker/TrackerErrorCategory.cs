namespace Symphony.Tracker;

public static class TrackerErrorCategory {
	public const string UnsupportedTrackerKind = "unsupported_tracker_kind";
	public const string InvalidTrackerConfig = "invalid_tracker_config";
	public const string MissingTrackerSecret = "missing_tracker_secret";
	public const string TrackerRequest = "tracker_request";
	public const string TrackerStatus = "tracker_status";
	public const string TrackerResponse = "tracker_response";
	public const string TrackerPagination = "tracker_pagination";
	public const string TrackerRateLimited = "tracker_rate_limited";
}
