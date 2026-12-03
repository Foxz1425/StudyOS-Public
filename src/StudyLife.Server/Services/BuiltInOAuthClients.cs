// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using StudyLife.Server.Auth;
using StudyLife.Server.Configuration;

namespace StudyLife.Server.Services;

/// <summary>How the connect flow treats a user's earlier keys for a client when it issues a new one.</summary>
public enum ClientKeyIssuance
{
    /// <summary>One live key per (user, client): a new key replaces the previous one. The rule of every
    /// registered client (AuthController.Connect).</summary>
    Supersede,

    /// <summary>Every connect adds a key and revokes nothing: one key per link, each revocable on its own
    /// (voice-bridge ADR 0001, section 14).</summary>
    Additive,
}

/// <summary>
/// An OAuth client that ships with the server, like the push relay address: code, not configuration
/// and not a database row. It is approved by definition, its redirect URIs and scopes cannot be
/// edited, and the operator's switch for it (<see cref="BuiltInOAuthClientRegistry"/>) decides whether it exists on a server at all.
/// </summary>
public sealed record BuiltInOAuthClient(
    string ClientId,
    string Name,
    string Description,
    IReadOnlyList<string> RedirectUris,
    IReadOnlySet<ApiKeyScopes.Endpoint> Scopes,
    ClientKeyIssuance KeyIssuance)
{
    /// <summary>The serialized scope set, in the storage format of <see cref="Data.OAuthClientEntity.RequestedScopes"/>.</summary>
    public string SerializedScopes => ApiKeyScopes.Serialize(Scopes.OrderBy(s => s.Controller, StringComparer.Ordinal).ThenBy(s => s.Action, StringComparer.Ordinal));

    /// <summary>Stand-in for the registrant on the consent screen: the client is not registered by a user
    /// of this server but ships with it.</summary>
    public const string Publisher = "StudyAtrium";
}

/// <summary>The built-in clients. Adding one is one entry here and one switch in its options class.</summary>
public static class BuiltInOAuthClients
{
    /// <summary>The Alexa skill's client (voice-bridge ADR 0001, decision Q6: not <c>studylife-alexa</c>, so it
    /// cannot collide with keys of the old skill). Its callback lives on the bridge's link host
    /// (decision Q1); the scopes are those of the skill's intents (ADR section 9.1). <c>Auth.Whoami</c> is
    /// granted to every client without being listed.</summary>
    public static readonly BuiltInOAuthClient Alexa = new(
        ClientId: "studyatrium-alexa",
        Name: "StudyAtrium for Alexa",
        Description: "Ask Alexa about your courses, study time and goals, and dictate notes. Each Alexa account you link gets its own key, which you can revoke at any time.",
        RedirectUris: ["https://voice.studyatrium.app/oauth/callback"],
        Scopes: new HashSet<ApiKeyScopes.Endpoint>
        {
            new("Courses", "GetAll"),        // CoursesIntent, ProgramProgressIntent
            new("TimerState", "Get"),        // TimerStatusIntent (read only)
            new("Sessions", "GetHistory"),   // StudyTimeIntent, RecentSessionsIntent
            new("Sessions", "GetAll"),       // NextSessionIntent
            new("CourseGoals", "GetAll"),    // CourseGoalsIntent, ProgramProgressIntent
            new("StudyPrograms", "GetAll"),  // StudyProgramsIntent, ProgramProgressIntent
            new("StudyPrograms", "Get"),     // ProgramProgressIntent
            new("Metrics", "GetSummary"),    // ProgramProgressIntent
            new("Notes", "Search"),          // SearchNotesIntent
            new("Notes", "GetAll"),          // NotesOverviewIntent
            new("Notes", "Create"),          // CreateNoteIntent, the only write
        },
        KeyIssuance: ClientKeyIssuance.Additive);

    public static readonly IReadOnlyList<BuiltInOAuthClient> All = [Alexa];

    public static BuiltInOAuthClient? Find(string? clientId) =>
        All.FirstOrDefault(c => string.Equals(c.ClientId, clientId, StringComparison.Ordinal));

    /// <summary>True for an id a developer must not register: a database row under it would only be shadowed.</summary>
    public static bool IsReserved(string? clientId) => Find(clientId) is not null;
}

/// <summary>
/// What the connect flow and the authentication handler ask about built-in clients. The only
/// piece that depends on the operator's switches; <see cref="BuiltInOAuthClients"/> stays pure data.
/// </summary>
public interface IBuiltInOAuthClientRegistry
{
    /// <summary>The client when <paramref name="clientId"/> names a built-in one that is switched on, else
    /// null. Both "not a built-in client" and "switched off" are null: use
    /// <see cref="BuiltInOAuthClients.IsReserved"/> to tell them apart.</summary>
    BuiltInOAuthClient? FindActive(string clientId);

    /// <summary>True for a key of a built-in client that is switched off: the key must not authenticate
    /// (decision Q12). False for every other client, built-in and switched on or registered.</summary>
    bool IsRefused(string clientId);
}

public sealed class BuiltInOAuthClientRegistry : IBuiltInOAuthClientRegistry
{
    // One switch per built-in client, read on every call so a configuration reload takes effect. A
    // built-in client without a switch here counts as off: a new client is dark until it is wired.
    private readonly IReadOnlyDictionary<string, Func<bool>> _switches;

    public BuiltInOAuthClientRegistry(IOptionsMonitor<AlexaOptions> alexa)
    {
        _switches = new Dictionary<string, Func<bool>>(StringComparer.Ordinal)
        {
            [BuiltInOAuthClients.Alexa.ClientId] = () => alexa.CurrentValue.Enabled,
        };
    }

    public BuiltInOAuthClient? FindActive(string clientId) =>
        BuiltInOAuthClients.Find(clientId) is { } client && IsOn(client) ? client : null;

    public bool IsRefused(string clientId) =>
        BuiltInOAuthClients.Find(clientId) is { } client && !IsOn(client);

    // Fail closed: if the switch cannot be read (a configuration reload that no longer binds), the client
    // counts as off - it is refused, never a 500 on every request that carries one of its keys.
    private bool IsOn(BuiltInOAuthClient client)
    {
        if (!_switches.TryGetValue(client.ClientId, out var on)) return false;
        try { return on(); }
        catch (Exception ex) when (ex is InvalidOperationException or OptionsValidationException) { return false; }
    }
}
