using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// Snapshot of <c>/skServer/loginStatus</c>: whether the server has security
/// enabled at all, and whether this session is logged in. Used by the
/// not-logged-in banner so the helm sees a warning BEFORE they try to save a
/// route and lose work to a 401.
///
/// <para>The answer's <c>readOnlyAccess</c> is left out: it is the server's
/// configuration, true even for a logged-in admin, and says nothing about
/// this session.</para>
/// </summary>
public sealed class LoginStatus
{
    /// <summary>"loggedIn" or "notLoggedIn". Anything else is also
    /// treated as "not logged in" by the helm-side classifier -
    /// servers under development have shipped other strings here.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>Logged-in user's name. Null when not logged in;
    /// present in the banner so the helm sees who's signed in
    /// during a quick "is this account right?" check.</summary>
    [JsonPropertyName("username")]
    public string? Username { get; set; }

    /// <summary>True when SK has security enabled. False on a
    /// no-auth dev / homelab server, in which case the banner
    /// stays hidden - there's nothing to log into.</summary>
    [JsonPropertyName("authenticationRequired")]
    public bool AuthenticationRequired { get; set; }

    /// <summary>The banner shows when security is on and the session is not
    /// logged in.</summary>
    [JsonIgnore]
    public bool ShouldShowLoginWarning =>
        AuthenticationRequired
        && !string.Equals(Status, "loggedIn", System.StringComparison.OrdinalIgnoreCase);
}
