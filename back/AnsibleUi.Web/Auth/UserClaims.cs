using System.Security.Claims;

namespace AnsibleUi.Web.Auth;

public static class UserClaims
{
	public static string? Subject(ClaimsPrincipal user) =>
		user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;

	public static string Name(ClaimsPrincipal user) =>
		user.FindFirst("name")?.Value ?? user.Identity?.Name ?? user.FindFirst("preferred_username")?.Value ?? "unknown";
}
