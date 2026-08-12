using System.Text.Json.Nodes;

namespace Symphony.Configuration;

public sealed record WorkflowDocument(
	string Path,
	JsonObject Config,
	string PromptTemplate,
	DateTimeOffset LastWriteTimeUtc,
	long Length);
