// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using StudyLife.Server.Data;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>
/// The relay's <c>rate_limited</c> with <c>retry_after</c> (relay.v1 section 7.2), honoured as the
/// owner decided on 2026-12-01: one process-local pause for the whole relay way, bounded at an hour,
/// during which nothing reaches the relay and every push is treated as one the relay provably did
/// not deliver. All on a hand-moved clock.
/// </summary>
public class RelayPauseTests
{
    private const string RateLimited30 = "{\"result\":\"rate_limited\",\"retry_after\":30}";
    private const int Session = 7;

    private static RelayPause NewPause(out RelayTestClock time, out CapturingLogger<RelayPause> log)
    {
        time = new RelayTestClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        log = new CapturingLogger<RelayPause>();
        return new RelayPause(log, time);
    }

    [Fact]
    public void APause_LastsExactlyRetryAfter()
    {
        var pause = NewPause(out var time, out _);
        Assert.False(pause.IsActive);

        pause.Start(30);
        Assert.True(pause.IsActive);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.True(pause.IsActive);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pause.IsActive);
    }

    [Fact]
    public void ASecondRateLimited_ExtendsThePause_AndAShorterOneNeverShortensIt()
    {
        var pause = NewPause(out var time, out _);

        pause.Start(10);
        time.Advance(TimeSpan.FromSeconds(5));
        pause.Start(30); // now runs until 35 s
        pause.Start(1);  // shorter: no effect
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.True(pause.IsActive);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pause.IsActive);
    }

    [Fact]
    public void AnAbsurdRetryAfter_IsCappedAtOneHour()
    {
        var pause = NewPause(out var time, out var log);

        pause.Start(10_000_000);

        Assert.Equal(TimeSpan.FromHours(1), RelayPause.MaxPause);
        time.Advance(RelayPause.MaxPause - TimeSpan.FromSeconds(1));
        Assert.True(pause.IsActive);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pause.IsActive);
        var warning = Assert.Single(log.Entries);
        Assert.Contains("10000000", warning.Message);
        Assert.Contains("3600 s", warning.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NoPositiveRetryAfter_AsksForNoPause(long seconds)
    {
        var pause = NewPause(out _, out var log);

        pause.Start(seconds);

        Assert.False(pause.IsActive);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void TheStart_IsLoggedOnceAtWarningWithTheSeconds_AnExtensionOnlyAtInformation()
    {
        var pause = NewPause(out var time, out var log);

        pause.Start(30);
        pause.Start(45);
        time.Advance(TimeSpan.FromSeconds(45));
        pause.Start(20); // a new pause after the first one ran out

        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("30 s", warnings[0].Message);
        Assert.Contains("20 s", warnings[1].Message);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Information);
        Assert.Equal("RelayPause { active }", pause.ToString());
    }

    [Theory]
    [InlineData(200)]
    [InlineData(429)] // the edge's typed 429 (relay.v1 section 7.3, rule 2)
    public async Task RateLimited_StartsThePause_AndPushesDuringItNeverReachTheRelay(int status)
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer(RateLimited30, status);

        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        Assert.True(harness.Pause.IsActive);
        for (var i = 0; i < 3; i++)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(9));
            Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        }

        Assert.Single(harness.Transport.Sent);
        var warning = Assert.Single(harness.Log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("30 s", warning.Message);
    }

    [Fact]
    public async Task ThePause_EndsOnTime_AndTheNextPushGoesThroughTheRelayAgain()
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer(RateLimited30);
        await harness.SendAsync();

        harness.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(DeliveryOutcome.Delivered, await harness.SendAsync());

        Assert.Equal(2, harness.Transport.Sent.Count);
    }

    /// <summary>Two pushes under way at once, both answered rate_limited: the longer wait wins.</summary>
    [Fact]
    public async Task ASecondRateLimitedAnswer_ExtendsThePause()
    {
        using var harness = new RelayPushHarness();
        var gate = new TaskCompletionSource();
        harness.Transport
            .AnswerAfter(gate.Task, "{\"result\":\"rate_limited\",\"retry_after\":10}")
            .AnswerAfter(gate.Task, "{\"result\":\"rate_limited\",\"retry_after\":60}", status: 429);

        var first = harness.SendAsync();
        var second = harness.SendAsync();
        gate.SetResult();
        Assert.Equal([DeliveryOutcome.NotDelivered, DeliveryOutcome.NotDelivered], await Task.WhenAll(first, second));

        harness.Time.Advance(TimeSpan.FromSeconds(59));
        await harness.SendAsync();
        Assert.Equal(2, harness.Transport.Sent.Count);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(DeliveryOutcome.Delivered, await harness.SendAsync());
        Assert.Equal(3, harness.Transport.Sent.Count);
    }

    [Fact]
    public async Task AnAbsurdRetryAfterFromTheRelay_PausesForOneHourOnly()
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":31536000}");
        await harness.SendAsync();

        harness.Time.Advance(RelayPause.MaxPause);

        Assert.Equal(DeliveryOutcome.Delivered, await harness.SendAsync());
    }

    /// <summary>During the pause an alert takes the device's direct row, exactly as after a
    /// rate_limited answer, without any relay request.</summary>
    [Fact]
    public async Task DuringThePause_AnAlertTakesTheDirectRow_WithoutARelayRequest()
    {
        using var harness = new RelayPushHarness();
        harness.Pause.Start(30);
        var direct = new RecordingApplePush();
        using var web = FanOutRows.KeylessWebPush();

        var dispatch = await new PushDispatcher(direct, harness.Push).SendToUserAsync(
            [FanOutRows.Apns("token-a", Session)], [Registration(harness)], FanOutRows.Payload, web, CancellationToken.None);

        Assert.Empty(harness.Transport.Sent);
        Assert.Equal("token-a", Assert.Single(direct.Alerts).Token);
        Assert.Equal(DeliveryOutcome.NotDelivered, Assert.Single(dispatch.RelayRegistrations).Outcome);
    }

    /// <summary>During the pause a Live Activity push takes the direct way when there is one, and
    /// without one it is not delivered (the worker's next tick tries again).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuringThePause_ALiveActivityPushTakesTheDirectWay_OrIsNotDelivered(bool directWay)
    {
        using var harness = new RelayPushHarness();
        harness.Pause.Start(30);
        var apple = new RecordingApplePush(available: directWay);
        var endsAt = harness.Time.GetUtcNow().AddMinutes(5);
        var state = new LiveActivityState(endsAt, IsBreak: true, SecondsLeft: 300, PhaseTotalSeconds: 300, Round: 1, TotalRounds: 4);
        var update = new LiveActivityUpdate(state, LiveActivityTiming.StaleAt(endsAt),
            new PhaseAnnouncement(TimerPhase.Break, 1, 4, 5), new PushAlert("Break", "Round 1 of 4 done"));

        var delivery = await new LiveActivityDispatcher(apple, harness.Push).UpdateAsync(
            new LiveActivityTarget(RelayLiveActivityTestValues.NewActivityToken()), Registration(harness), update);

        Assert.Empty(harness.Transport.Sent);
        Assert.Equal(DeliveryOutcome.NotDelivered, delivery.Relay!.Value.Outcome);
        Assert.Equal(directWay ? DeliveryOutcome.Delivered : DeliveryOutcome.NotDelivered, delivery.Activity);
        Assert.Equal(directWay ? 1 : 0, apple.LiveActivities.Count);
    }

    private static RelayRegistrationEntity Registration(RelayPushHarness harness) => new()
    {
        AuthUserId = 1,
        AuthSessionId = Session,
        Ticket = harness.Ticket,
        TicketExpiresAt = DateTime.UtcNow.AddDays(20),
        ContentKey = harness.Key,
        ContentKeyId = RelayPushHarness.KeyId,
    };
}
