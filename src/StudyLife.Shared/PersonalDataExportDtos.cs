// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared;

/// <summary>
/// GET /api/backup/export: the importable content of <see cref="BackupExportDto"/> plus the two
/// blocks the data subject is owed under GDPR Art. 15 (2026-11-17 audit F-9) - everything else
/// the server stores about the account (<see cref="Account"/>) and how it is processed
/// (<see cref="About"/>). Both are for reading only: POST /api/backup/import-json binds the same
/// file to <see cref="BackupExportDto"/>, which has neither property, so they are ignored there
/// and an import can never plant sign-in methods, sessions or consents.
/// Nothing in here is a secret: no password or key hashes, no tokens, no push endpoints or keys.
/// </summary>
public class PersonalDataExportDto : BackupExportDto
{
    public AccountExportDto Account { get; set; } = new();
    public ExportAboutDto About { get; set; } = new();
}

/// <summary>The account itself and everything attached to it besides study content.</summary>
public class AccountExportDto
{
    public string DisplayName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>The owner of the installation (may download the whole database).</summary>
    public bool IsOwner { get; set; }
    /// <summary>When the invite this account registered with was used; null without one.</summary>
    public DateTime? RegisteredWithInviteAt { get; set; }
    /// <summary>Null when the account has no password sign-in.</summary>
    public PasswordSignInExportDto? Password { get; set; }
    public List<PasskeyExportDto> Passkeys { get; set; } = new();
    public List<SignInSessionExportDto> SignInSessions { get; set; } = new();
    public RecoveryCodesExportDto RecoveryCodes { get; set; } = new();
    public List<PushDeviceExportDto> PushDevices { get; set; } = new();
    /// <summary>Devices with a running focus-timer Live Activity on the lock screen, as a count: the
    /// activity's push token is a credential and is never exported.</summary>
    public int LiveActivityDevices { get; set; }
    public AiConsentExportDto AiConsent { get; set; } = new();
    public TelemetryConsentExportDto TelemetryConsent { get; set; } = new();
    /// <summary>Access keys that currently exist (one per add-on slot, plus the calendar feed
    /// link). Which keys exist and since when - never the key.</summary>
    public List<AccessKeyExportDto> AccessKeys { get; set; } = new();
    public List<WebhookKeyExportDto> WebhookKeys { get; set; } = new();
    /// <summary>Apps the user granted access to through the connect flow.</summary>
    public List<ConnectedAppExportDto> ConnectedApps { get; set; } = new();
    /// <summary>Apps the user registered as a developer.</summary>
    public List<RegisteredAppExportDto> RegisteredApps { get; set; } = new();
    /// <summary>Invites the user created (owner only); who used one is another person's data
    /// and is left out.</summary>
    public List<InviteExportDto> InvitesCreated { get; set; } = new();
    /// <summary>Last focus-timer state of each device (one entry per signed-in device that ran
    /// the timer, plus at most one written by an add-on); empty when none. Was a single
    /// <c>timerState</c> object while the server kept one timer per user.</summary>
    public List<TimerStateExportDto> TimerStates { get; set; } = new();
    /// <summary>Notifications already sent, kept so none is sent twice.</summary>
    public List<SentNotificationExportDto> SentNotifications { get; set; } = new();
    /// <summary>The AI 学习教练 provider configuration without the API key; null when never set up.</summary>
    public AiProviderExportDto? AiProvider { get; set; }
    /// <summary>D6 core-only feedback records and their idempotency receipts. They contain only
    /// the user's own feedback and archived lesson facts, never credentials.</summary>
    public CoreOnlyFeedbackExportDto CoreOnlyFeedback { get; set; } = new();
}

public class CoreOnlyFeedbackExportDto
{
    public List<CoreOnlyFeedbackRecordExportDto> Records { get; set; } = [];
    public List<CoreOnlyFeedbackSubmissionExportDto> Submissions { get; set; } = [];
}

public class CoreOnlyFeedbackRecordExportDto
{
    public string LessonId { get; set; } = "";
    public string PlanVersion { get; set; } = "";
    public DateTime LessonStartsAtUtc { get; set; }
    public DateTime LessonEndsAtUtc { get; set; }
    public string SubjectId { get; set; } = "";
    public string? Teacher { get; set; }
    public string Topic { get; set; } = "";
    public int? RegistrationKind { get; set; }
    public int? ActualMinutes { get; set; }
    public bool Completed { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string SelfFeedback { get; set; } = "";
    public string? SelfNote { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    public long Revision { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public string? LastSubmissionId { get; set; }
}

public class CoreOnlyFeedbackSubmissionExportDto
{
    public string SubmissionId { get; set; } = "";
    public string LessonId { get; set; } = "";
    public long RecordRevision { get; set; }
    public DateTime RecordedAtUtc { get; set; }
}

/// <summary>
/// The per-user OpenAI-compatible endpoint as far as it is safe to export: provider, model,
/// timeout, consent state and token counters. The API key itself is only stored AES-GCM-encrypted
/// (<c>SecretBox</c>) and is deliberately never exported - not even the masked hint (the hint is
/// shown in the app, but an export file is a different, downloadable artifact). HasApiKey tells
/// the data subject that one exists.
/// </summary>
public class AiProviderExportDto
{
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public bool HasApiKey { get; set; }
    public bool Enabled { get; set; }
    public int TimeoutSeconds { get; set; }
    public DateTime? ConsentGivenAt { get; set; }
    public DateTime? LastTestAt { get; set; }
    public string? LastTestStatus { get; set; }
    public string? LastTestMessage { get; set; }
    public long TotalPromptTokens { get; set; }
    public long TotalCompletionTokens { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class PasswordSignInExportDto
{
    public string Username { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public int FailedAttemptCount { get; set; }
    public DateTime? LockedUntil { get; set; }
}

public class PasskeyExportDto
{
    public string? Label { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    /// <summary>Null = still waiting for approval from a signed-in device.</summary>
    public DateTime? ApprovedAt { get; set; }
}

public class SignInSessionExportDto
{
    public DateTime IssuedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime HardExpiresAt { get; set; }
}

public class RecoveryCodesExportDto
{
    public int Remaining { get; set; }
}

public class PushDeviceExportDto
{
    public const string ChannelWebPush = "webpush";
    public const string ChannelRelay = "relay";

    /// <summary>"webpush" (a browser) or "relay" (a native app, reached through the push relay).</summary>
    public string Channel { get; set; } = "";
    /// <summary>Browser user agent (Web Push) or device name (relay) as reported at registration.</summary>
    public string? Device { get; set; }
    public DateTime? CreatedAt { get; set; }
    /// <summary>Relay only: the last hand-over (registration, renewal or a new content key).</summary>
    public DateTime? UpdatedAt { get; set; }
    /// <summary>Relay only: when the relay's ticket for this device expires (UTC).</summary>
    public DateTime? TicketExpiresAt { get; set; }
    /// <summary>Relay only: the id of the device's content key. It is sent in the clear with every encrypted
    /// notification, so it is not a credential; the key itself is never exported.</summary>
    public string? KeyId { get; set; }
    /// <summary>Relay only: the relay's reference for this server and device (not the ticket).</summary>
    public string? DeviceRef { get; set; }
}

public class AiConsentExportDto
{
    public DateTime? GrantedAt { get; set; }
    /// <summary>Fingerprint of the AI provider description the consent was given for.</summary>
    public string? ProviderFingerprint { get; set; }
}

public class TelemetryConsentExportDto
{
    /// <summary>true = agreed, false = declined or withdrawn, null = never asked.</summary>
    public bool? Value { get; set; }
    /// <summary>When the answer was given; null for answers older than this record.</summary>
    public DateTime? AnsweredAt { get; set; }
    /// <summary>Version of the consent text answered.</summary>
    public int? TextVersion { get; set; }
    /// <summary>Every answer ever given, oldest first (the append-only consent log). Answers
    /// given before the log existed were copied into it by its migration.</summary>
    public List<TelemetryConsentLogEntryExportDto> History { get; set; } = [];
}

public class TelemetryConsentLogEntryExportDto
{
    /// <summary>true = agreed, false = declined or withdrawn.</summary>
    public bool Answer { get; set; }
    public DateTime AnsweredAt { get; set; }
    /// <summary>Version of the consent text answered.</summary>
    public int TextVersion { get; set; }
}

public class AccessKeyExportDto
{
    /// <summary>What the key is for: the API key slot ("ha", "ai", "mcp", "capture",
    /// "focusguard", "focustunes", "tray", "developer") or "calendar" for the calendar feed link.</summary>
    public string Purpose { get; set; } = "";
    public DateTime? CreatedAt { get; set; }
}

public class WebhookKeyExportDto
{
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public class ConnectedAppExportDto
{
    public string ClientId { get; set; } = "";
    /// <summary>Null when the app's registration no longer exists.</summary>
    public string? Name { get; set; }
    public List<string> GrantedScopes { get; set; } = new();
    public DateTime CreatedAt { get; set; }
}

public class RegisteredAppExportDto
{
    public string ClientId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> RedirectUris { get; set; } = new();
    public List<string> RequestedScopes { get; set; } = new();
    /// <summary>"pending", "approved" or "rejected".</summary>
    public string Approval { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public class InviteExportDto
{
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
}

public class TimerStateExportDto
{
    /// <summary>True for the timer of a signed-in device (listed in signInSessions), false for the
    /// one written by an add-on or kept from before the per-device timers.</summary>
    public bool SignedInDevice { get; set; }
    public int? SessionId { get; set; }
    public bool IsRunning { get; set; }
    public bool IsBreak { get; set; }
    public int CurrentRound { get; set; }
    public int TimerModeId { get; set; }
    public DateTime? PhaseEndsAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class SentNotificationExportDto
{
    public string Key { get; set; } = "";
    public DateTime SentAt { get; set; }
}

/// <summary>
/// The information GDPR Art. 15(1)(a)-(h) adds to the copy of the data: purposes, categories,
/// recipients, retention, rights, complaint, source and automated decisions. Built from what the
/// server knows about its own configuration; it makes no claim about who operates it.
/// </summary>
public class ExportAboutDto
{
    public List<string> Purposes { get; set; } = new();
    public string Categories { get; set; } = "";
    /// <summary>Data the add-ons of this installation hold about the account, which is NOT in this
    /// file, and where to get it (2026-11-19 audit S2). Only add-ons that are configured or in use.</summary>
    public List<string> AddonData { get; set; } = new();
    public List<ExportRecipientDto> Recipients { get; set; } = new();
    public List<string> Retention { get; set; } = new();
    public List<string> Rights { get; set; } = new();
    public string Complaint { get; set; } = "";
    public string Source { get; set; } = "";
    public string AutomatedDecisions { get; set; } = "";
}

public class ExportRecipientDto
{
    public string Name { get; set; } = "";
    public string Receives { get; set; } = "";
}
