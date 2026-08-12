using Symphony.Configuration;

namespace Symphony.Tests.Configuration;

public sealed class WorkflowLoaderTests {
	[Fact]
	public async Task SelectsExplicitPathBeforeCurrentDirectoryDefault() {
		using var directory = new TemporaryDirectory();
		var defaultPath = Path.Combine(directory.Path, "WORKFLOW.md");
		var explicitPath = Path.Combine(directory.Path, "custom.md");
		await File.WriteAllTextAsync(defaultPath, "default");
		await File.WriteAllTextAsync(explicitPath, "explicit");

		var defaultDocument = await WorkflowLoader.LoadAsync(null, directory.Path);
		var explicitDocument = await WorkflowLoader.LoadAsync(explicitPath, directory.Path);

		Assert.Equal("default", defaultDocument.PromptTemplate);
		Assert.Equal("explicit", explicitDocument.PromptTemplate);
		Assert.Equal(Path.GetFullPath(explicitPath), explicitDocument.Path);
	}

	[Fact]
	public async Task MissingFileUsesTypedError() {
		using var directory = new TemporaryDirectory();

		var exception = await Assert.ThrowsAsync<WorkflowException>(
			() => WorkflowLoader.LoadAsync(null, directory.Path));

		Assert.Equal(WorkflowErrorCode.MissingWorkflowFile, exception.Code);
	}

	[Fact]
	public void InvalidYamlUsesTypedError() {
		const string source = """
			---
			tracker: [
			---
			prompt
			""";

		var exception = Assert.Throws<WorkflowException>(
			() => WorkflowLoader.ParseDocument(source, "WORKFLOW.md"));

		Assert.Equal(WorkflowErrorCode.WorkflowParseError, exception.Code);
	}

	[Fact]
	public void NonMapFrontMatterUsesTypedError() {
		const string source = """
			---
			- one
			- two
			---
			prompt
			""";

		var exception = Assert.Throws<WorkflowException>(
			() => WorkflowLoader.ParseDocument(source, "WORKFLOW.md"));

		Assert.Equal(WorkflowErrorCode.WorkflowFrontMatterNotAMap, exception.Code);
	}

	[Fact]
	public void FrontMatterIsOptionalAndPromptIsTrimmed() {
		var document = WorkflowLoader.ParseDocument("\n  prompt body  \n", "WORKFLOW.md");

		Assert.Empty(document.Config);
		Assert.Equal("prompt body", document.PromptTemplate);
	}
}
