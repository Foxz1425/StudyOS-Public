// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// The pause the push relay asks for with <c>rate_limited</c> and its <c>retry_after</c> (relay.v1,
/// section 7.2: "retry no earlier than <c>retry_after</c> seconds after the answer"). Owner decision
/// 2026-12-01: while it lasts nothing is sent through the relay at all, and every push that would
/// have gone that way is treated as one the relay provably did not deliver (the direct fallback of
/// the transition applies; a Live Activity push is not adopted and the worker's next tick tries
/// again).
/// <para>
/// One pause for the whole relay way of this server, alerts and Live Activity pushes alike: the
/// relay limits a server identity, and its answer does not say which of its budgets ran out.
/// Process-local: nothing is stored in the database or shared between processes, so the web pod
/// and the worker (and every replica) each learn about a limit from their own first
/// <c>rate_limited</c>. Measured on the monotonic clock of <see cref="TimeProvider"/>, bounded by
/// <see cref="MaxPause"/>. Thread-safe; the relay adapter (<see cref="RelayDevicePush"/>) is its
/// only user and the only place that consults or extends it.
/// </para>
/// </summary>
public sealed class RelayPause
{
    /// <summary>The longest pause one answer can cause. A <c>retry_after</c> beyond it (a
    /// misconfigured edge, a damaged answer) would silence the relay way for hours or days; an hour
    /// is far above the relay's per-minute budgets and still short enough to recover on its own.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private long _until;
    private bool _active;

    public RelayPause(ILogger<RelayPause> logger, TimeProvider? timeProvider = null)
        : this((ILogger)logger, timeProvider ?? TimeProvider.System)
    {
    }

    /// <summary>For tests: any logger and any clock.</summary>
    internal RelayPause(ILogger logger, TimeProvider timeProvider)
    {
        _logger = logger;
        _time = timeProvider;
    }

    /// <summary>True while a pause asked for by the relay has not run out yet: nothing may be
    /// sent through the relay now.</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate) return ActiveNow();
        }
    }

    /// <summary>
    /// Records a <c>rate_limited</c> answer: no push goes through the relay for
    /// <paramref name="retryAfterSeconds"/> from now, capped at <see cref="MaxPause"/>. A pause that
    /// already runs longer is kept as it is; a shorter one is extended. Zero or less asks for no
    /// pause. The start of a pause is logged once, at Warning, with its length in seconds.
    /// </summary>
    public void Start(long retryAfterSeconds)
    {
        if (retryAfterSeconds <= 0) return;
        var seconds = Math.Min(retryAfterSeconds, (long)MaxPause.TotalSeconds);
        var capped = seconds < retryAfterSeconds;
        lock (_gate)
        {
            var wasActive = ActiveNow();
            var until = _time.GetTimestamp() + seconds * _time.TimestampFrequency;
            if (wasActive && until <= _until) return;
            _until = until;
            _active = true;
            if (wasActive)
            {
                _logger.LogInformation("The push relay answered rate_limited again; the pause is extended to {Seconds} s from now.", seconds);
                return;
            }
        }

        if (capped)
            _logger.LogWarning(
                "The push relay answered rate_limited and asked for a pause of {RetryAfter} s; nothing is sent through the relay for {Seconds} s (the longest pause this server accepts). Until then a push takes the direct way where the device has one.",
                retryAfterSeconds, seconds);
        else
            _logger.LogWarning(
                "The push relay answered rate_limited; nothing is sent through the relay for {Seconds} s. Until then a push takes the direct way where the device has one.",
                seconds);
    }

    private bool ActiveNow()
    {
        if (!_active) return false;
        if (_time.GetTimestamp() < _until) return true;
        _active = false;
        return false;
    }

    /// <summary>Whether a pause is running; nothing about any push.</summary>
    public override string ToString() => IsActive ? "RelayPause { active }" : "RelayPause { none }";
}
