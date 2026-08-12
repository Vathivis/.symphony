using Symphony.Hosting;

namespace Symphony.Tests.Hosting;

public sealed class CommandLineOptionsTests {
	[Fact]
	public void UsesDefaultWorkflowWhenNoPathIsGiven() {
		var options = CommandLineOptions.Parse([]);

		Assert.Null(options.WorkflowPath);
		Assert.Null(options.Port);
		Assert.False(options.ShowHelp);
		Assert.False(options.ShowVersion);
	}

	[Fact]
	public void AcceptsWorkflowPathAndPortInEitherForm() {
		var separate = CommandLineOptions.Parse(["workflow.md", "--port", "4321"]);
		var attached = CommandLineOptions.Parse(["--port=0", "workflow.md"]);

		Assert.Equal("workflow.md", separate.WorkflowPath);
		Assert.Equal(4321, separate.Port);
		Assert.Equal("workflow.md", attached.WorkflowPath);
		Assert.Equal(0, attached.Port);
	}

	[Fact]
	public void TerminatorAllowsPathThatStartsWithDash() {
		var options = CommandLineOptions.Parse(["--", "-workflow.md"]);

		Assert.Equal("-workflow.md", options.WorkflowPath);
	}

	[Theory]
	[InlineData("--unknown")]
	[InlineData("--port")]
	[InlineData("--port=-1")]
	[InlineData("--port=65536")]
	public void RejectsInvalidOptions(string argument) {
		Assert.Throws<CommandLineException>(() => CommandLineOptions.Parse([argument]));
	}

	[Fact]
	public void RejectsExtraPathsAndDuplicatePorts() {
		Assert.Throws<CommandLineException>(() => CommandLineOptions.Parse(["one.md", "two.md"]));
		Assert.Throws<CommandLineException>(() => CommandLineOptions.Parse(["--port=1", "--port=2"]));
	}
}
