using System;
using System.Security.Claims;

namespace NotifySync
{
    /// <summary>
    /// Outcome of <see cref="AccessRules.CheckUserAccess"/>.
    /// </summary>
    internal enum UserAccess
    {
        /// <summary>The caller asks for its own data, or is an administrator.</summary>
        Allowed,

        /// <summary>The request carries no account id.</summary>
        NoIdentity,

        /// <summary>The caller asks for another account's data.</summary>
        Denied,
    }

    /// <summary>
    /// Who may read or change whose bell. Kept free of Jellyfin types so the tests can run
    /// without a server.
    /// </summary>
    internal static class AccessRules
    {
        /// <summary>
        /// True for a Jellyfin administrator. An API key also carries the Administrator role
        /// and its own claim, so it passes the admin-only routes.
        /// </summary>
        /// <param name="user">The request principal.</param>
        /// <returns><c>true</c> when the caller may use the admin routes.</returns>
        internal static bool IsAdministrator(ClaimsPrincipal user)
            => user.IsInRole("Administrator")
                || string.Equals(user.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether the caller may read or change the bell of <paramref name="requestedUserId"/>:
        /// its own, or any as an administrator. The caller is known by the account id Jellyfin
        /// sets on the request, never by its name, which a user can choose. An API key, whose
        /// id is empty, is refused before the admin check: API keys are not supported on these
        /// routes.
        /// </summary>
        /// <param name="user">The request principal.</param>
        /// <param name="requestedUserId">The account whose bell is asked for.</param>
        /// <param name="currentUserId">The caller's id, for the log.</param>
        /// <returns>The decision.</returns>
        internal static UserAccess CheckUserAccess(
            ClaimsPrincipal user,
            string requestedUserId,
            out string currentUserId)
        {
            if (!Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var callerId) || callerId == Guid.Empty)
            {
                currentUserId = string.Empty;
                return UserAccess.NoIdentity;
            }

            currentUserId = callerId.ToString("N");
            if (IdHelper.NormalizeId(currentUserId) == IdHelper.NormalizeId(requestedUserId))
            {
                return UserAccess.Allowed;
            }

            return IsAdministrator(user) ? UserAccess.Allowed : UserAccess.Denied;
        }
    }
}
