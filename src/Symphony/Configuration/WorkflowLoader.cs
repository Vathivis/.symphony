using System.Globalization;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Symphony.Configuration;

public static class WorkflowLoader {
	public static string SelectPath(string? explicitPath, string currentDirectory) {
		ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);

		var selected = string.IsNullOrWhiteSpace(explicitPath)
			? System.IO.Path.Combine(currentDirectory, "WORKFLOW.md")
			: explicitPath;

		return System.IO.Path.GetFullPath(selected, currentDirectory);
	}

	public static async Task<WorkflowDocument> LoadAsync(
		string? explicitPath,
		string currentDirectory,
		CancellationToken cancellationToken = default) {
		var path = SelectPath(explicitPath, currentDirectory);
		string content;

		try {
			content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new WorkflowException(
				WorkflowErrorCode.MissingWorkflowFile,
				$"Cannot read workflow file '{path}'.",
				path,
				exception);
		}

		var (config, prompt) = Parse(content, path);
		var info = new FileInfo(path);

		return new WorkflowDocument(
			path,
			config,
			prompt,
			info.LastWriteTimeUtc,
			info.Length);
	}

	public static WorkflowDocument ParseDocument(string content, string path) {
		var fullPath = System.IO.Path.GetFullPath(path);
		var (config, prompt) = Parse(content, fullPath);
		return new WorkflowDocument(fullPath, config, prompt, DateTimeOffset.MinValue, content.Length);
	}

	private static (JsonObject Config, string Prompt) Parse(string content, string path) {
		var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
		var lines = normalized.Split('\n');

		if (lines.Length == 0 || !string.Equals(lines[0], "---", StringComparison.Ordinal)) {
			return ([], normalized.Trim());
		}

		var closingIndex = lines.Length > 1
			? Array.FindIndex(lines, 1, static line => string.Equals(line, "---", StringComparison.Ordinal))
			: -1;
		if (closingIndex < 0) {
			throw new WorkflowException(
				WorkflowErrorCode.WorkflowParseError,
				"Workflow front matter has no closing '---' delimiter.",
				path);
		}

		var yaml = string.Join('\n', lines[1..closingIndex]);
		var prompt = string.Join('\n', lines[(closingIndex + 1)..]).Trim();

		try {
			var stream = new YamlStream();
			using var reader = new StringReader(yaml);
			stream.Load(reader);

			if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is null) {
				return ([], prompt);
			}

			if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode mapping) {
				throw new WorkflowException(
					WorkflowErrorCode.WorkflowFrontMatterNotAMap,
					"Workflow front matter must be one YAML map.",
					path);
			}

			return (ConvertMapping(mapping, path), prompt);
		}
		catch (WorkflowException) {
			throw;
		}
		catch (Exception exception) when (exception is YamlException or InvalidOperationException or FormatException) {
			throw new WorkflowException(
				WorkflowErrorCode.WorkflowParseError,
				$"Workflow front matter is invalid YAML: {exception.Message}",
				path,
				exception);
		}
	}

	private static JsonObject ConvertMapping(YamlMappingNode mapping, string path) {
		var result = new JsonObject();
		foreach (var pair in mapping.Children) {
			if (pair.Key is not YamlScalarNode { Value: not null } key) {
				throw new WorkflowException(
					WorkflowErrorCode.WorkflowParseError,
					"Workflow maps must use scalar string keys.",
					path);
			}

			result[key.Value] = ConvertNode(pair.Value, path);
		}

		return result;
	}

	private static JsonNode? ConvertNode(YamlNode node, string path) => node switch {
		YamlMappingNode mapping => ConvertMapping(mapping, path),
		YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(child => ConvertNode(child, path)).ToArray()),
		YamlScalarNode scalar => ConvertScalar(scalar),
		_ => throw new WorkflowException(
			WorkflowErrorCode.WorkflowParseError,
			$"Unsupported YAML node type '{node.NodeType}'.",
			path)
	};

	private static JsonValue? ConvertScalar(YamlScalarNode scalar) {
		if (scalar.Value is null) {
			return null;
		}

		if (scalar.Style is not ScalarStyle.Plain) {
			return JsonValue.Create(scalar.Value);
		}

		if (string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase) || scalar.Value == "~") {
			return null;
		}

		if (bool.TryParse(scalar.Value, out var boolean)) {
			return JsonValue.Create(boolean);
		}

		if (long.TryParse(scalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) {
			return JsonValue.Create(integer);
		}

		if (double.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) {
			return JsonValue.Create(number);
		}

		return JsonValue.Create(scalar.Value);
	}
}
