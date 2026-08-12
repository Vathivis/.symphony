using System.Security.Cryptography;
using System.Text;

namespace Symphony.Workspace;

public static class WorkspaceKey {
	public static string FromIdentifier(string identifier) {
		if (string.IsNullOrWhiteSpace(identifier)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.InvalidIdentifier,
				"An issue identifier is required for a workspace.");
		}

		var builder = new StringBuilder(identifier.Length);
		var changed = false;
		foreach (var character in identifier) {
			if (IsAllowed(character)) {
				builder.Append(character);
			}
			else {
				builder.Append('_');
				changed = true;
			}
		}

		var sanitized = builder.ToString();
		if (sanitized is "." or "..") {
			sanitized = "_";
			changed = true;
		}

		if (!changed) {
			return sanitized;
		}

		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identifier));
		return $"{sanitized}-{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}";
	}

	private static bool IsAllowed(char character) =>
		character is >= 'A' and <= 'Z'
		or >= 'a' and <= 'z'
		or >= '0' and <= '9'
		or '.' or '_' or '-';
}
