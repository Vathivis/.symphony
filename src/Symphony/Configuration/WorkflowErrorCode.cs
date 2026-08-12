namespace Symphony.Configuration;

public static class WorkflowErrorCode {
	public const string MissingWorkflowFile = "missing_workflow_file";
	public const string WorkflowParseError = "workflow_parse_error";
	public const string WorkflowFrontMatterNotAMap = "workflow_front_matter_not_a_map";
	public const string TemplateParseError = "template_parse_error";
	public const string TemplateRenderError = "template_render_error";
	public const string InvalidConfiguration = "invalid_configuration";
}
