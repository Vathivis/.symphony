using Symphony.Workspace;

namespace Symphony.Tests.Workspace;

public sealed class WorkspaceKeyTests {
	[Fact]
	public void UnchangedIdentifierStaysStable() {
		Assert.Equal("ABC-123_test.one", WorkspaceKey.FromIdentifier("ABC-123_test.one"));
	}

	[Fact]
	public void ChangedIdentifierGetsStableSixtyFourBitHashSuffix() {
		var first = WorkspaceKey.FromIdentifier("ABC/123");
		var second = WorkspaceKey.FromIdentifier("ABC/123");

		Assert.Equal(first, second);
		Assert.Matches("^ABC_123-[0-9a-f]{16}$", first);
	}

	[Fact]
	public void IdentifiersWithSameSanitizedTextDoNotCollide() {
		Assert.NotEqual(
			WorkspaceKey.FromIdentifier("ABC/123"),
			WorkspaceKey.FromIdentifier("ABC?123"));
	}

	[Theory]
	[InlineData(".")]
	[InlineData("..")]
	public void DotSegmentsAreMadeSafe(string identifier) {
		Assert.Matches("^_-[0-9a-f]{16}$", WorkspaceKey.FromIdentifier(identifier));
	}
}
