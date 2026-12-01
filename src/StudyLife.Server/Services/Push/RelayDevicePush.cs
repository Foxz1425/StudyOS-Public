// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using Microsoft.Extensions.Options;
using PushRelay.Client;
using PushRelay.Client.Adapters;
using StudyLife.Server.Configuration;
using StudyLife.Server.Services.Outbound;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Delivers alerts and Live Activity pushes through the push relay with the relay's client
/// library (git submodule external/push-relay): the only class of the server that uses the
/// library for sending. The library encrypts an alert's text for the device and signs the
/// envelope; this class decides what is sent (urgency, lifetime, the text that fits, the Live
/// Activity state the profile accepts), sends it once, and turns every answer of the contract
/// (relay.v1, section 7, 7.2 and 7.3) into what the caller does with the stored row.
/// <para>
/// One push is at most one request: an attempt whose fate is unknown (no answer, a timeout,
/// <c>unavailable</c> with <c>handed_off: true</c>) is never repeated here. The only second request
/// this class ever makes is the one the contract allows after <c>clock_skew</c>, which the relay
/// provably refused before handing anything on. (A Live Activity push is idempotent; its caller
/// repeats it on its own schedule, see <see cref="IRelayDevicePush.UpdateLiveActivityAsync"/>.)
/// </para>
/// <para>
/// Nothing a log entry, an exception or <c>ToString()</c> of this class shows contains a ticket,
/// a content key, an activity token, a title, a body, a Live Activity state or an envelope: log
/// lines carry fixed words of the contract (result, reason, cause), numbers and durations only.
/// </para>
/// </summary>
public sealed class RelayDevicePush : IRelayDevicePush, IDisposable
{
    /// <summary>Whole send of one push, the clock-skew correction included. Half of
    /// <see cref="WebPushDelivery.RequestTimeout"/>: the deliveries of one alert run side by
    /// side, so the caller (a user's web request for the new-record push, the worker's per-user
    /// budget otherwise) waits for the slowest one, and the relay must never be that one - a
    /// request already waits up to the Web Push timeout today.</summary>
    public static readonly TimeSpan SendTimeout = WebPushDelivery.RequestTimeout / 2;

    /// <summary>Name resolution, TCP connect and TLS of one connection to the relay.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long the push provider keeps an alert for a device that is offline: one day.
    /// A reminder or a report that could not be delivered within a day is no longer worth showing.</summary>
    internal const int AlertTtlSeconds = 86400;

    /// <summary>How long the push provider keeps the end of a Live Activity for a device that is
    /// offline: 12 hours, the longest an activity can be on screen (8 hours active, then up to 4
    /// on the lock screen). Later there is nothing left to end.</summary>
    internal const int LiveActivityEndTtlSeconds = 43200;

    /// <summary>relay.v1, section 6: the longest lifetime a push may ask for.</summary>
    private const int MaxTtlSeconds = 604800;

    /// <summary>relay.v1, section 9: a content key is 32 bytes.</summary>
    private const int ContentKeyBytes = 32;

    private static readonly TimeSpan NoticeInterval = TimeSpan.FromMinutes(1);

    /// <summary>The words a log line uses for one kind of push: fixed text, never a value.</summary>
    private sealed record PushKind(string One, string Counted)
    {
        public static readonly PushKind Alert = new("an alert", "alert(s)");
        public static readonly PushKind LiveActivity = new("a Live Activity push", "Live Activity push(es)");
    }

    private readonly Func<ServerIdentity?> _identity;
    private readonly Func<ServerIdentity, RelayClient> _createClient;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _sendTimeout;
    private readonly ThrottledNotice _rateLimited;
    private readonly ThrottledNotice _rateLimitedLiveActivity;
    private readonly ThrottledNotice _clockSkew;
    private readonly ThrottledNotice _stateOutOfBounds;
    private readonly Lock _clientGate = new();
    private RelayClient? _client;
    private HttpClient? _http;

    /// <summary>The production adapter: the server's relay identity and the configured relay.
    /// Nothing is built - no HttpClient, no client - until the first push is sent, and nothing
    /// ever while the integration is off.</summary>
    public RelayDevicePush(PushRelayIdentityProvider identity, IOptions<PushRelayOptions> options,
        ILogger<RelayDevicePush> logger, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        // Read once, like the identity: the integration is settled at startup.
        var relay = options.Value;
        _identity = () => identity.Identity;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _sendTimeout = SendTimeout;
        (_rateLimited, _rateLimitedLiveActivity, _clockSkew, _stateOutOfBounds) = Notices(_time);
        _createClient = serverIdentity =>
        {
            // PushRelay:BaseUrl is operator configuration (validated at startup: https, a host and
            // nothing else). The client reaches that one host and the library's transport posts
            // to its /v1/push only, reading at most its response cap.
            _http = new HttpClient(OperatorHostHttp.CreateHandler(ConnectTimeout), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan, // the transport bounds every request itself
            };
            var transport = new HttpRelayTransport(_http, new Uri(relay.BaseUrl!),
                new HttpRelayTransportOptions { Timeout = SendTimeout });
            return new RelayClient(serverIdentity, relay.AppId!, transport, new Clock(_time), new SystemRandomSource());
        };
    }

    /// <summary>For tests: any identity source, transport, clock and random source.</summary>
    internal RelayDevicePush(Func<ServerIdentity?> identity, string appId, IRelayTransport transport,
        IRandomSource random, ILogger logger, TimeProvider timeProvider, TimeSpan? sendTimeout = null)
    {
        _identity = identity;
        _logger = logger;
        _time = timeProvider;
        _sendTimeout = sendTimeout ?? SendTimeout;
        (_rateLimited, _rateLimitedLiveActivity, _clockSkew, _stateOutOfBounds) = Notices(_time);
        _createClient = serverIdentity => new RelayClient(serverIdentity, appId, transport, new Clock(_time), random);
    }

    private static (ThrottledNotice, ThrottledNotice, ThrottledNotice, ThrottledNotice) Notices(TimeProvider time) =>
        (new(time, NoticeInterval), new(time, NoticeInterval), new(time, NoticeInterval), new(time, NoticeInterval));

    public bool IsAvailable => _identity() is not null;

    public async Task<DeliveryOutcome> SendAlertAsync(RelayDeviceTarget target, PushAlert alert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(alert);
        if (Client() is not { } client) return DeliveryOutcome.Failed;

        try
        {
            // A stored value the library does not accept can never be sent: the registration is
            // unusable, exactly as if the relay had refused it. (The hand-over validates the same
            // syntax, so this is a damaged row.)
            if (!Ticket.TryParse(target.Ticket, out var ticket)
                || target.ContentKey.Length != ContentKeyBytes
                || !RelayContractSyntax.IsContentKeyId(target.ContentKeyId))
            {
                _logger.LogWarning("A stored push relay registration is not usable (ticket, content key or key id has the wrong shape); nothing was sent and it is removed.");
                return DeliveryOutcome.RegistrationInvalid;
            }

            PushRequest request;
            try
            {
                using var contentKey = ContentKey.Create(target.ContentKeyId, target.ContentKey.Span);
                var (title, body) = RelayAlertText.Fit(alert);
                request = client.CreateAlert(ticket, contentKey, new AlertContent(title, body),
                    new Delivery(Urgency.Normal, AlertTtlSeconds));
            }
            catch (ArgumentException ex)
            {
                // The library names the rule and never the value (clients/BEHAVIOUR.md, 3 and 7);
                // only the parameter is logged anyway. Text that does not fit is a bug of
                // RelayAlertText, a refused key id a damaged row.
                _logger.LogError("An alert could not be built for the push relay (refused: {Parameter}); it was not sent.", ex.ParamName);
                return DeliveryOutcome.NotDelivered;
            }

            return await SendOnceAsync(client, request, PushKind.Alert, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never the exception itself: only its type reaches the log.
            _logger.LogError("Sending {Push} through the push relay failed unexpectedly ({ExceptionType}); it is not sent again.", PushKind.Alert.One, ex.GetType().Name);
            return DeliveryOutcome.Failed;
        }
    }

    public Task<DeliveryOutcome> UpdateLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        DateTimeOffset staleAt, PhaseAnnouncement? announcement, CancellationToken cancellationToken)
    {
        // The provider keeps the update until the card goes stale and drops it afterwards, the
        // same instant the direct way sends as apns-expiration.
        var ttl = (int)Math.Clamp((long)(staleAt - _time.GetUtcNow()).TotalSeconds, 0, MaxTtlSeconds);
        // A phase change must arrive at once (owner decision 2026-11-30: time_sensitive becomes the
        // provider's immediate priority); a silent update may wait for the device's power budget.
        var urgency = announcement is null ? Urgency.Normal : Urgency.TimeSensitive;
        return SendLiveActivityAsync(target, state, announcement, new Delivery(urgency, ttl),
            (token, stateJson, alert) => LiveActivityPush.Update(token, stateJson, staleAt.ToUnixTimeSeconds(), alert: alert),
            cancellationToken);
    }

    public Task<DeliveryOutcome> EndLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        CancellationToken cancellationToken)
    {
        // Dismissed at once, as on the direct way. Sent with the update's urgency: the end is the
        // timer's last phase change, and the direct way sends it with immediate priority too.
        var dismissAt = _time.GetUtcNow().ToUnixTimeSeconds();
        return SendLiveActivityAsync(target, state, null, new Delivery(Urgency.TimeSensitive, LiveActivityEndTtlSeconds),
            (token, stateJson, _) => LiveActivityPush.End(token, stateJson, dismissAt: dismissAt),
            cancellationToken);
    }

    private async Task<DeliveryOutcome> SendLiveActivityAsync(RelayActivityTarget target, LiveActivityState state,
        PhaseAnnouncement? announcement, Delivery delivery, Func<string, string, LiveActivityAlert?, LiveActivityPush> build,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(state);
        if (Client() is not { } client) return DeliveryOutcome.Failed;

        try
        {
            // The ticket is the device's relay registration: a damaged one never works again.
            if (!Ticket.TryParse(target.Ticket, out var ticket))
            {
                _logger.LogWarning("A stored push relay registration is not usable (the ticket has the wrong shape); nothing was sent and it is removed.");
                return DeliveryOutcome.RegistrationInvalid;
            }

            // The activity token is fine for the direct way (which accepts a wider alphabet) and
            // stays; this way cannot carry it.
            if (!RelayLiveActivityContent.IsActivityToken(target.ActivityToken))
            {
                _logger.LogWarning("A Live Activity token does not have the shape the push relay accepts (hex, 32 to 256 characters); nothing was sent through the relay.");
                return DeliveryOutcome.NotDelivered;
            }

            if (!RelayLiveActivityContent.TryWriteState(state, out var stateJson))
            {
                if (_stateOutOfBounds.Record(out var count))
                    _logger.LogError(
                        "A Live Activity state lies outside the bounds the push relay's profile accepts ({Count} push(es) since the last notice); it was not sent through the relay.",
                        count);
                return DeliveryOutcome.NotDelivered;
            }

            PushRequest request;
            try
            {
                LiveActivityAlert? alert = null;
                if (announcement is not null)
                {
                    var (key, args) = RelayLiveActivityContent.Alert(announcement);
                    alert = new LiveActivityAlert(key, args);
                }
                request = client.CreateLiveActivity(ticket, build(target.ActivityToken, stateJson, alert), delivery);
            }
            catch (ArgumentException ex)
            {
                _logger.LogError("A Live Activity push could not be built for the push relay (refused: {Parameter}); it was not sent.", ex.ParamName);
                return DeliveryOutcome.NotDelivered;
            }

            return await SendOnceAsync(client, request, PushKind.LiveActivity, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Sending {Push} through the push relay failed unexpectedly ({ExceptionType}); it is not sent again.", PushKind.LiveActivity.One, ex.GetType().Name);
            return DeliveryOutcome.Failed;
        }
    }

    /// <summary>Signs and sends one request within <see cref="_sendTimeout"/>, with the one
    /// correction the contract allows after <c>clock_skew</c>, and maps the answer.</summary>
    private async Task<DeliveryOutcome> SendOnceAsync(RelayClient client, PushRequest request, PushKind kind,
        CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_sendTimeout);

            var outcome = await client.SendAsync(client.Sign(request), deadline.Token);
            if (outcome is PushOutcome.ClockSkew skew)
                outcome = await RetryOnceWithRelayTimeAsync(client, request, skew, kind, deadline.Token);
            return Map(outcome, kind);
        }
        catch (OperationCanceledException)
        {
            // The caller's budget ran out, or this class's own deadline did. Either way the push
            // may be on its way and is not sent again. A used-up budget is the caller's to report.
            if (!cancellationToken.IsCancellationRequested)
                _logger.LogWarning("The push relay did not answer within {Timeout}; {Push} is not sent again.", _sendTimeout, kind.One);
            return DeliveryOutcome.Failed;
        }
    }

    /// <summary>The one-shot correction of relay.v1, section 7: the same request (same id, same
    /// ciphertext) signed again with the relay's time as the reference, sent once. No offset is
    /// kept: the next push is signed with the server's own clock again. Whether the relay's time
    /// may be used at all is the library's rule (<see cref="ClockCorrection.IsUsable"/>); the time
    /// waited is measured on the monotonic clock.</summary>
    private async Task<PushOutcome> RetryOnceWithRelayTimeAsync(
        RelayClient client, PushRequest request, PushOutcome.ClockSkew skew, PushKind kind, CancellationToken cancellationToken)
    {
        var answeredAt = _time.GetTimestamp();
        var own = _time.GetUtcNow().ToUnixTimeSeconds();
        if (!ClockCorrection.IsUsable(skew.RelayTime, own))
        {
            _logger.LogError("The push relay refused {Push} for its timestamp and named a time more than a day from this server's clock; no correction is made and it was not delivered. Check the server clock.", kind.One);
            return skew;
        }

        if (_clockSkew.Record(out var count))
            _logger.LogWarning(
                "This server's clock differs from the push relay's by about {Seconds} seconds ({Count} push(es) since the last notice were refused for it and sent again once with the relay's time). Fix the server clock (NTP).",
                skew.RelayTime - own, count);

        var waited = (long)_time.GetElapsedTime(answeredAt).TotalSeconds;
        var second = await client.SendAsync(client.Sign(request, skew.RelayTime + waited), cancellationToken);
        if (second is PushOutcome.ClockSkew)
            _logger.LogError("The push relay refused {Push} for its timestamp a second time, after the one allowed correction; it was not delivered.", kind.One);
        return second;
    }

    /// <summary>relay.v1, section 7, 7.2 and 7.3. The same classes for both kinds; what a class
    /// means for which stored row is the caller's (for a Live Activity push
    /// <see cref="DeliveryOutcome.TargetGone"/> names the activity token, see
    /// <see cref="LiveActivityDispatcher"/>).</summary>
    private DeliveryOutcome Map(PushOutcome outcome, PushKind kind)
    {
        switch (outcome)
        {
            case PushOutcome.Accepted:
                return DeliveryOutcome.Delivered;

            // The provider no longer knows the token in the request: for an alert the device's
            // token behind the ticket, for a Live Activity push the activity token in the body.
            // That target will never work again, and neither would the same push another way.
            case PushOutcome.TokenInvalid:
                return DeliveryOutcome.TargetGone;

            // The ticket is not, or no longer, this server's: the registration will never work
            // again, but the device may well exist. Refused before anything was handed on.
            case PushOutcome.TicketInvalid:
                _logger.LogWarning("The push relay refused {Push}: ticket_invalid. The registration is removed; the device registers again.", kind.One);
                return DeliveryOutcome.RegistrationInvalid;

            case PushOutcome.TicketExpired:
                _logger.LogWarning("The push relay refused {Push}: ticket_expired. Nothing more is sent to the registration until the device has renewed its ticket.", kind.One);
                return DeliveryOutcome.TargetExpired;

            case PushOutcome.Rejected rejected:
                // A defect of this server's request or configuration, never of the device.
                _logger.LogError(
                    "The push relay rejected {Push}: {Reason}. This is a defect of this server's request or its PushRelay configuration; it was not delivered through the relay.",
                    kind.One, WireName(rejected.Reason));
                return DeliveryOutcome.NotDelivered;

            // Only the two dead ends arrive here (a relay time out of bounds, a second
            // clock_skew): refused at the timestamp check, before anything was handed on.
            case PushOutcome.ClockSkew:
                return DeliveryOutcome.NotDelivered; // reported where it was decided

            // From the relay with HTTP 200, or from its edge with HTTP 429 and a typed body
            // (section 7.3, rule 2): the library reads both as this result. An edge limit
            // provably did not reach the provider.
            case PushOutcome.RateLimited:
                var notice = kind == PushKind.Alert ? _rateLimited : _rateLimitedLiveActivity;
                if (notice.Record(out var count))
                    _logger.LogWarning(
                        "The push relay answered rate_limited: {Count} {Pushes} since the last notice were not delivered through the relay.",
                        count, kind.Counted);
                return DeliveryOutcome.NotDelivered;

            // handed_off: false is the relay's word that the push did not reach the provider;
            // with handed_off: true it may be on its way. An edge's HTTP 503 with a typed body
            // is read the same way (section 7.3, rule 2).
            case PushOutcome.Unavailable unavailable:
                _logger.LogWarning("The push relay could not take {Push} (unavailable, handed_off: {HandedOff}); it is not sent through the relay again.", kind.One, unavailable.HandedOff);
                return unavailable.HandedOff ? DeliveryOutcome.Failed : DeliveryOutcome.NotDelivered;

            // Every other status, a 429 or 503 without its typed body, an unreadable body, a
            // transport failure: nobody knows whether the push is on its way.
            case PushOutcome.NoAnswer noAnswer:
                _logger.LogWarning("The push relay gave no usable answer for {Push} ({Cause}, HTTP status {Status}); it may be on its way and is not sent again.",
                    kind.One, noAnswer.Cause, noAnswer.HttpStatus);
                return DeliveryOutcome.Failed;

            default:
                _logger.LogError("The push relay client reported an outcome this server does not know ({Outcome}).", outcome.GetType().Name);
                return DeliveryOutcome.Failed;
        }
    }

    /// <summary>The reason as the contract spells it (section 7.1): <c>urgency_not_allowed</c>.</summary>
    internal static string WireName(RejectReason reason)
    {
        var name = reason.ToString();
        var wire = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (char.IsUpper(c) && wire.Length > 0) wire.Append('_');
            wire.Append(char.ToLowerInvariant(c));
        }
        return wire.ToString();
    }

    private RelayClient? Client()
    {
        if (_client is { } ready) return ready;
        if (_identity() is not { } identity) return null;
        lock (_clientGate)
            return _client ??= _createClient(identity);
    }

    public void Dispose() => _http?.Dispose();

    /// <summary>Redacted by construction: nothing but whether the way is available.</summary>
    public override string ToString() => IsAvailable ? "RelayDevicePush { on }" : "RelayDevicePush { off }";

    /// <summary>The client library's clock port over the server's <see cref="TimeProvider"/>.</summary>
    private sealed class Clock(TimeProvider time) : IClock
    {
        public long UnixSeconds() => time.GetUtcNow().ToUnixTimeSeconds();
    }
}
