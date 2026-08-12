using System.Text.Json;
using System.Text.Json.Nodes;
using Scriban;
using Scriban.Runtime;
using Symphony.Configuration;
using Symphony.Domain;

namespace Symphony.Templating;

public static class PromptTemplateRenderer {
	private const string FallbackTemplate = """
		Work on issue {{ issue.identifier }}: {{ issue.title }}

		{{ issue.description }}
		""";

	public static async Task<string> RenderAsync(
		string templateText,
		Issue issue,
		int? attempt,
		CancellationToken cancellationToken = default) {
		var source = string.IsNullOrWhiteSpace(templateText) ? FallbackTemplate : templateText;
		var template = Template.ParseLiquid(source);
		if (template.HasErrors) {
			var details = string.Join("; ", template.Messages.Select(static message => message.Message));
			throw new WorkflowException(
				WorkflowErrorCode.TemplateParseError,
				$"Prompt template is invalid: {details}");
		}

		var globals = new ScriptObject {
			["issue"] = ToTemplateIssue(issue),
			["attempt"] = attempt
		};
		var context = new LiquidTemplateContext {
			StrictVariables = true,
			LoopLimit = 10_000,
			RecursiveLimit = 100,
			LimitToString = 10 * 1024 * 1024,
			CancellationToken = cancellationToken
		};
		context.PushGlobal(globals);

		try {
			return (await template.RenderAsync(context).ConfigureAwait(false)).Trim();
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		}
		catch (Exception exception) {
			throw new WorkflowException(
				WorkflowErrorCode.TemplateRenderError,
				$"Prompt template rendering failed: {exception.Message}",
				innerException: exception);
		}
	}

	private static ScriptObject ToTemplateIssue(Issue issue) => new() {
		["id"] = issue.Id,
		["native_ref"] = ToTemplateValue(issue.NativeRef),
		["identifier"] = issue.Identifier,
		["title"] = issue.Title,
		["description"] = issue.Description,
		["priority"] = issue.Priority,
		["state"] = issue.State,
		["branch_name"] = issue.BranchName,
		["url"] = issue.Url,
		["assignee_id"] = issue.AssigneeId,
		["labels"] = new ScriptArray(issue.Labels),
		["blocked_by"] = new ScriptArray(issue.BlockedBy.Select(static blocker => new ScriptObject {
			["id"] = blocker.Id,
			["identifier"] = blocker.Identifier,
			["state"] = blocker.State
		})),
		["dispatchable"] = issue.Dispatchable,
		["created_at"] = issue.CreatedAt?.ToString("O"),
		["updated_at"] = issue.UpdatedAt?.ToString("O")
	};

	private static object? ToTemplateValue(JsonNode? node) => node switch {
		null => null,
		JsonObject value => ToTemplateObject(value),
		JsonArray value => new ScriptArray(value.Select(ToTemplateValue)),
		JsonValue value => ToTemplateScalar(value),
		_ => throw new InvalidOperationException($"Unsupported JSON node type '{node.GetType().Name}'.")
	};

	private static ScriptObject ToTemplateObject(JsonObject value) {
		var result = new ScriptObject();
		foreach (var pair in value) {
			result[pair.Key] = ToTemplateValue(pair.Value);
		}

		return result;
	}

	private static object? ToTemplateScalar(JsonValue value) => value.GetValueKind() switch {
		JsonValueKind.String => value.GetValue<string>(),
		JsonValueKind.Number when value.TryGetValue<long>(out var integer) => integer,
		JsonValueKind.Number => value.GetValue<double>(),
		JsonValueKind.True => true,
		JsonValueKind.False => false,
		JsonValueKind.Null => null,
		_ => JsonSerializer.Deserialize<object>(value.ToJsonString())
	};
}
