// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PushRelay.Client;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>Values and checks the Live Activity tests share: a relay.v1 activity token, the app's
/// relay profile (read from the submodule, so the test follows the profile the relay deploys) and
/// the library's own signature verifier.</summary>
internal static class RelayLiveActivityTestValues
{
    /// <summary>An activity token of the contract's shape: hex of 32 bytes.</summary>
    public static string NewActivityToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public delegate bool Ed25519Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message);

    /// <summary>The Ed25519 verifier the client library ships (internal there).</summary>
    public static readonly Ed25519Verify LibraryVerify = typeof(RelayClient).Assembly
        .GetType("PushRelay.Client.Core.Ed25519Primitive", throwOnError: true)!
        .GetMethod("Verify")!
        .CreateDelegate<Ed25519Verify>();

    private static readonly Lazy<JsonElement> ProfileDocument = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "external", "push-relay", "profiles", "studyatrium.json")))
            dir = dir.Parent;
        var path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Submodule not found."),
            "external", "push-relay", "profiles", "studyatrium.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    });

    public static JsonElement LiveActivityProfile => ProfileDocument.Value.GetProperty("liveactivity");

    /// <summary>relay.v1 section 6.4 against the app's profile: no member the field list does not
    /// name, every required one present, and each with its JSON kind and bounds. Integers must be
    /// written as integers (no fraction, no exponent).</summary>
    public static void AssertStateFitsTheProfile(JsonElement state)
    {
        var fields = LiveActivityProfile.GetProperty("state").EnumerateArray().ToList();
        var names = fields.Select(f => f.GetProperty("name").GetString()!).ToList();
        Assert.All(state.EnumerateObject(), member => Assert.Contains(member.Name, names));
        foreach (var field in fields)
        {
            var name = field.GetProperty("name").GetString()!;
            if (!state.TryGetProperty(name, out var value))
            {
                Assert.False(field.GetProperty("required").GetBoolean(), $"{name} is required");
                continue;
            }
            switch (field.GetProperty("kind").GetString())
            {
                case "integer":
                    Assert.Equal(JsonValueKind.Number, value.ValueKind);
                    Assert.Matches(new Regex("^(0|-?[1-9][0-9]*)$"), value.GetRawText());
                    Assert.InRange(value.GetInt64(), field.GetProperty("min").GetInt64(), field.GetProperty("max").GetInt64());
                    break;
                case "number":
                    Assert.Equal(JsonValueKind.Number, value.ValueKind);
                    if (field.TryGetProperty("min", out var min)) Assert.True(value.GetDouble() >= min.GetDouble(), $"{name} below min");
                    break;
                case "boolean":
                    Assert.Contains(value.ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });
                    break;
                default:
                    Assert.Fail($"{name}: kind not expected in this profile");
                    break;
            }
        }
    }

    /// <summary>The alert key is one the profile lists, with exactly its number of arguments.</summary>
    public static void AssertAlertFitsTheProfile(JsonElement alert)
    {
        var key = alert.GetProperty("key").GetString()!;
        Assert.True(LiveActivityProfile.GetProperty("alert_keys").TryGetProperty(key, out var count), $"{key} is not in the profile");
        Assert.Equal(count.GetInt32(), alert.GetProperty("args").GetArrayLength());
    }

    /// <summary>Section 6.1: Ed25519 over "relay.v1\n" || host || "\n" || the exact body bytes.</summary>
    public static void AssertSignedByTheServer(RelayPushHarness harness, SignedEnvelope envelope)
    {
        byte[] signed = [.. Encoding.ASCII.GetBytes("relay.v1\n" + harness.Transport.Host + "\n"), .. envelope.Body.ToArray()];
        Assert.True(LibraryVerify(Base64Url.DecodeFromChars(envelope.Signature), harness.Identity.PublicKey.Span, signed));
    }
}

/// <summary>
/// The relay adapter for Live Activity pushes: what is sent (a signed <c>liveactivity</c>
/// envelope whose state and alert the app's relay profile accepts) and what every answer of
/// relay.v1 section 7 means. Through the library's transport seam, so everything above it is the
/// real library.
/// </summary>
public class RelayLiveActivityPushTests
{
    /// <summary>Classic 25/5 in round 3 of 4: focus begins, 25 minutes.</summary>
    private static (LiveActivityState State, DateTimeOffset StaleAt) FocusPhase(RelayPushHarness harness)
    {
        var endsAt = harness.Time.GetUtcNow().AddMinutes(25);
        return (new LiveActivityState(endsAt, IsBreak: false, SecondsLeft: 1500, PhaseTotalSeconds: 1500, Round: 3, TotalRounds: 4),
            LiveActivityTiming.StaleAt(endsAt));
    }

    private static RelayActivityTarget Target(RelayPushHarness harness, string? token = null) =>
        new(harness.Ticket, token ?? RelayLiveActivityTestValues.NewActivityToken());

    private static JsonElement Envelope(RelayPushHarness harness) =>
        RelayPushHarness.Body(Assert.Single(harness.Transport.Sent));

    [Fact]
    public async Task AFocusUpdate_IsASignedLiveActivityEnvelope_WithTheStateTheProfileAccepts_AndTheFocusKey()
    {
        using var harness = new RelayPushHarness();
        var (state, staleAt) = FocusPhase(harness);
        var target = Target(harness);

        var outcome = await harness.Push.UpdateLiveActivityAsync(target, state, staleAt,
            new PhaseAnnouncement(TimerPhase.Focus, Round: 3, TotalRounds: 4, Minutes: 25), CancellationToken.None);

        Assert.Equal(DeliveryOutcome.Delivered, outcome);
        var envelope = Assert.Single(harness.Transport.Sent);
        RelayLiveActivityTestValues.AssertSignedByTheServer(harness, envelope);
        var json = RelayPushHarness.Body(envelope);
        Assert.Equal("liveactivity", json.GetProperty("type").GetString());
        Assert.Equal(harness.Ticket, json.GetProperty("ticket").GetString());

        // A phase change: delivered at once (time_sensitive), kept until the card goes stale.
        var delivery = json.GetProperty("delivery");
        Assert.Equal("time_sensitive", delivery.GetProperty("urgency").GetString());
        Assert.Equal((long)(staleAt - harness.Time.GetUtcNow()).TotalSeconds, delivery.GetProperty("ttl").GetInt64());
        Assert.False(delivery.TryGetProperty("collapse", out _));

        var body = json.GetProperty("body");
        Assert.Equal(["alert", "event", "stale_at", "state", "token"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("update", body.GetProperty("event").GetString());
        Assert.Equal(target.ActivityToken, body.GetProperty("token").GetString());
        Assert.Equal(staleAt.ToUnixTimeSeconds(), body.GetProperty("stale_at").GetInt64());

        // Exactly the content state the direct way sends, member for member and type for type.
        var stateJson = body.GetProperty("state");
        Assert.Equal(
            $"{{\"endsAt\":{state.EndsAt.ToUnixTimeSeconds()},\"isBreak\":false,\"isPaused\":false,\"secondsLeft\":1500,\"phaseTotalSeconds\":1500,\"round\":3,\"totalRounds\":4}}",
            stateJson.GetRawText());
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(stateJson);

        // The announcement by key, with round, total rounds and minutes - no text, no mode name.
        var alert = body.GetProperty("alert");
        Assert.Equal("phase.focus", alert.GetProperty("key").GetString());
        Assert.Equal("[3,4,25]", alert.GetProperty("args").GetRawText());
        RelayLiveActivityTestValues.AssertAlertFitsTheProfile(alert);
    }

    [Fact]
    public async Task ABreakUpdate_NamesTheRoundJustFinished_AndTheBreakMinutes()
    {
        using var harness = new RelayPushHarness();
        var endsAt = harness.Time.GetUtcNow().AddMinutes(5);
        // Round 2 of 4 is done, a 5-minute break begins: the round stays 2 during the break.
        var state = new LiveActivityState(endsAt, IsBreak: true, SecondsLeft: 300, PhaseTotalSeconds: 300, Round: 2, TotalRounds: 4);

        await harness.Push.UpdateLiveActivityAsync(Target(harness), state, LiveActivityTiming.StaleAt(endsAt),
            new PhaseAnnouncement(TimerPhase.Break, Round: 2, TotalRounds: 4, Minutes: 5), CancellationToken.None);

        var body = Envelope(harness).GetProperty("body");
        Assert.Equal("phase.break", body.GetProperty("alert").GetProperty("key").GetString());
        Assert.Equal("[2,4,5]", body.GetProperty("alert").GetProperty("args").GetRawText());
        Assert.True(body.GetProperty("state").GetProperty("isBreak").GetBoolean());
        RelayLiveActivityTestValues.AssertAlertFitsTheProfile(body.GetProperty("alert"));
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(body.GetProperty("state"));
    }

    [Fact]
    public async Task ASilentUpdate_CarriesNoAlert_AndMayWaitForTheDevice()
    {
        using var harness = new RelayPushHarness();
        var (state, staleAt) = FocusPhase(harness);

        await harness.Push.UpdateLiveActivityAsync(Target(harness), state, staleAt, announcement: null, CancellationToken.None);

        var json = Envelope(harness);
        Assert.Equal("normal", json.GetProperty("delivery").GetProperty("urgency").GetString());
        Assert.False(json.GetProperty("body").TryGetProperty("alert", out _));
    }

    [Fact]
    public async Task AnEnd_DismissesAtOnce_WithTheLastState_AndNoStaleInstant()
    {
        using var harness = new RelayPushHarness();
        var endsAt = harness.Time.GetUtcNow().AddSeconds(-20);
        var state = new LiveActivityState(endsAt, IsBreak: true, SecondsLeft: 0, PhaseTotalSeconds: 0, Round: 4, TotalRounds: 4);

        var outcome = await harness.Push.EndLiveActivityAsync(Target(harness), state, CancellationToken.None);

        Assert.Equal(DeliveryOutcome.Delivered, outcome);
        var envelope = Assert.Single(harness.Transport.Sent);
        RelayLiveActivityTestValues.AssertSignedByTheServer(harness, envelope);
        var json = RelayPushHarness.Body(envelope);
        Assert.Equal("time_sensitive", json.GetProperty("delivery").GetProperty("urgency").GetString());
        Assert.Equal(RelayDevicePush.LiveActivityEndTtlSeconds, json.GetProperty("delivery").GetProperty("ttl").GetInt32());
        var body = json.GetProperty("body");
        Assert.Equal(["dismiss_at", "event", "state", "token"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("end", body.GetProperty("event").GetString());
        Assert.Equal(harness.Time.GetUtcNow().ToUnixTimeSeconds(), body.GetProperty("dismiss_at").GetInt64());
        RelayLiveActivityTestValues.AssertStateFitsTheProfile(body.GetProperty("state"));
    }

    [Theory]
    // relay.v1, section 7: for a Live Activity push token_invalid names the ACTIVITY token.
    [InlineData("{\"result\":\"accepted\"}", 200, DeliveryOutcome.Delivered)]
    [InlineData("{\"result\":\"token_invalid\"}", 200, DeliveryOutcome.TargetGone)]
    [InlineData("{\"result\":\"ticket_invalid\"}", 200, DeliveryOutcome.RegistrationInvalid)]
    [InlineData("{\"result\":\"ticket_expired\"}", 200, DeliveryOutcome.TargetExpired)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"bad_state\"}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"urgency_not_allowed\"}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 429, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 503, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 200, DeliveryOutcome.Failed)]
    [InlineData("", 429, DeliveryOutcome.Failed)]
    [InlineData("", 502, DeliveryOutcome.Failed)]
    [InlineData("not json", 200, DeliveryOutcome.Failed)]
    public async Task EveryAnswer_MapsToItsOutcomeClass_AndThePushIsSentOnce(string answer, int status, DeliveryOutcome expected)
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer(answer, status);
        var (state, staleAt) = FocusPhase(harness);

        var outcome = await harness.Push.UpdateLiveActivityAsync(Target(harness), state, staleAt,
            new PhaseAnnouncement(TimerPhase.Focus, 3, 4, 25), CancellationToken.None);

        Assert.Equal(expected, outcome);
        Assert.Single(harness.Transport.Sent);
    }

    [Fact]
    public async Task ClockSkew_IsCorrectedOnce_WithTheSameEnvelopeId()
    {
        using var harness = new RelayPushHarness();
        var relayTime = harness.Time.GetUtcNow().ToUnixTimeSeconds() + 600;
        harness.Transport.Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{relayTime}}}").Answer("{\"result\":\"accepted\"}");
        var (state, _) = FocusPhase(harness);

        Assert.Equal(DeliveryOutcome.Delivered,
            await harness.Push.EndLiveActivityAsync(Target(harness), state, CancellationToken.None));

        Assert.Equal(2, harness.Transport.Sent.Count);
        var first = RelayPushHarness.Body(harness.Transport.Sent[0]);
        var second = RelayPushHarness.Body(harness.Transport.Sent[1]);
        Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        Assert.Equal(first.GetProperty("body").GetRawText(), second.GetProperty("body").GetRawText());
        Assert.Equal(relayTime, second.GetProperty("ts").GetInt64());
    }

    public static TheoryData<string> StatesOutsideTheProfile => new()
    {
        "endsAt before 1970",
        "secondsLeft over a day",
        "phaseTotalSeconds over a day",
        "round over 1000",
        "totalRounds over 1000",
        "negative secondsLeft",
    };

    private static LiveActivityState OutOfBounds(string name)
    {
        var ok = new LiveActivityState(DateTimeOffset.UtcNow.AddMinutes(5), false, 300, 300, 1, 4);
        return name switch
        {
            "endsAt before 1970" => ok with { EndsAt = new DateTimeOffset(2, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            "secondsLeft over a day" => ok with { SecondsLeft = 86401 },
            "phaseTotalSeconds over a day" => ok with { PhaseTotalSeconds = 86401 },
            "round over 1000" => ok with { Round = 1001 },
            "totalRounds over 1000" => ok with { TotalRounds = 1001 },
            "negative secondsLeft" => ok with { SecondsLeft = -1 },
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    /// <summary>A state the relay would refuse with bad_state is never built, and the caller is told
    /// so with its own outcome: the content can never be sent, on no way (the worker then ends the
    /// timer, owner decision 2026-12-01, and logs which one). Not another way's business, so it
    /// does not allow the fallback; nothing is logged here.</summary>
    [Theory]
    [MemberData(nameof(StatesOutsideTheProfile))]
    public async Task AStateOutsideTheProfile_IsNotSent_AndReportedAsRefusedContent(string which)
    {
        using var harness = new RelayPushHarness();
        var state = OutOfBounds(which);

        var first = await harness.Push.EndLiveActivityAsync(Target(harness), state, CancellationToken.None);
        var second = await harness.Push.UpdateLiveActivityAsync(Target(harness), state, DateTimeOffset.UtcNow.AddMinutes(5), null, CancellationToken.None);

        Assert.Equal(DeliveryOutcome.ContentRefused, first);
        Assert.Equal(DeliveryOutcome.ContentRefused, second);
        Assert.False(first.AllowsAnotherWay());
        Assert.False(first.RemovesRegistration());
        Assert.Empty(harness.Transport.Sent);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public void TheStateBounds_AreTheProfiles()
    {
        var fields = RelayLiveActivityTestValues.LiveActivityProfile.GetProperty("state").EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal(RelayLiveActivityContent.MaxSeconds, fields["secondsLeft"].GetProperty("max").GetInt32());
        Assert.Equal(RelayLiveActivityContent.MaxSeconds, fields["phaseTotalSeconds"].GetProperty("max").GetInt32());
        Assert.Equal(RelayLiveActivityContent.MaxRounds, fields["round"].GetProperty("max").GetInt32());
        Assert.Equal(RelayLiveActivityContent.MaxRounds, fields["totalRounds"].GetProperty("max").GetInt32());
        Assert.Equal(0, fields["endsAt"].GetProperty("min").GetInt32());
        var keys = RelayLiveActivityTestValues.LiveActivityProfile.GetProperty("alert_keys");
        Assert.Equal(3, keys.GetProperty(RelayLiveActivityContent.FocusKey).GetInt32());
        Assert.Equal(3, keys.GetProperty(RelayLiveActivityContent.BreakKey).GetInt32());
        Assert.False(RelayLiveActivityTestValues.LiveActivityProfile.GetProperty("push_to_start").GetBoolean());
    }

    /// <summary>The timer the server runs cannot reach the bounds today: custom modes are clamped
    /// to 180 focus minutes, 60 break minutes and 10 rounds, and a phase is pushed when it begins.</summary>
    [Fact]
    public void TheLongestTimerModes_StayInsideTheProfile()
    {
        Assert.True(StudyLife.Shared.TimerModeCatalog.MaxFocusMinutes * 60 <= RelayLiveActivityContent.MaxSeconds);
        Assert.True(StudyLife.Shared.TimerModeCatalog.MaxBreakMinutes * 60 <= RelayLiveActivityContent.MaxSeconds);
        Assert.True(StudyLife.Shared.TimerModeCatalog.MaxRounds <= RelayLiveActivityContent.MaxRounds);
        Assert.True(StudyLife.Server.Services.TimerStateLimits.MaxRound <= RelayLiveActivityContent.MaxRounds);
    }

    [Theory]
    [InlineData("tok-phone-aaaa")]                           // the direct way's alphabet, not hex
    [InlineData("abcdef0123456789abcdef0123456789abc")]      // odd length
    [InlineData("abcdef0123456789abcdef012345678")]          // 31 characters
    public async Task AnActivityTokenTheContractDoesNotAccept_IsNotSent_AndIsNotDelivered(string token)
    {
        using var harness = new RelayPushHarness();
        var (state, staleAt) = FocusPhase(harness);

        var outcome = await harness.Push.UpdateLiveActivityAsync(Target(harness, token), state, staleAt, null, CancellationToken.None);

        Assert.Equal(DeliveryOutcome.NotDelivered, outcome);
        Assert.Empty(harness.Transport.Sent);
    }

    [Fact]
    public async Task ADamagedTicket_IsReportedAsAnInvalidRegistration_AndNothingIsSent()
    {
        using var harness = new RelayPushHarness();
        var (state, _) = FocusPhase(harness);

        var outcome = await harness.Push.EndLiveActivityAsync(
            new RelayActivityTarget("not-a-ticket", RelayLiveActivityTestValues.NewActivityToken()), state, CancellationToken.None);

        Assert.Equal(DeliveryOutcome.RegistrationInvalid, outcome);
        Assert.Empty(harness.Transport.Sent);
    }

    [Fact]
    public async Task WithTheIntegrationOff_NothingIsSent()
    {
        using var harness = new RelayPushHarness(integrationOn: false);
        var (state, staleAt) = FocusPhase(harness);

        Assert.Equal(DeliveryOutcome.Failed,
            await harness.Push.UpdateLiveActivityAsync(Target(harness), state, staleAt, null, CancellationToken.None));
        Assert.Equal(DeliveryOutcome.Failed, await harness.Push.EndLiveActivityAsync(Target(harness), state, CancellationToken.None));
        Assert.Empty(harness.Transport.Sent);
    }

    /// <summary>One pause for the whole relay way: a rate_limited Live Activity push holds back
    /// alerts as well, and the other way round (owner decision 2026-12-01).</summary>
    [Fact]
    public async Task ARateLimitedLiveActivityPush_PausesAlertsToo_AndViceVersa()
    {
        using var harness = new RelayPushHarness();
        var (state, staleAt) = FocusPhase(harness);
        harness.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}");

        Assert.Equal(DeliveryOutcome.NotDelivered,
            await harness.Push.UpdateLiveActivityAsync(Target(harness), state, staleAt, null, CancellationToken.None));
        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        Assert.Single(harness.Transport.Sent);

        harness.Time.Advance(TimeSpan.FromSeconds(20));
        harness.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}", status: 429);
        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        Assert.Equal(DeliveryOutcome.NotDelivered,
            await harness.Push.EndLiveActivityAsync(Target(harness), state, CancellationToken.None));
        Assert.Equal(2, harness.Transport.Sent.Count);
        Assert.Equal(2, harness.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("rate_limited")));
    }

    [Fact]
    public async Task NoLogEntry_ContainsTheTicketTheActivityTokenOrTheState_WhateverTheRelayAnswers()
    {
        using var harness = new RelayPushHarness(sendTimeout: TimeSpan.FromMilliseconds(200));
        var now = harness.Time.GetUtcNow().ToUnixTimeSeconds();
        harness.Transport
            .Answer("{\"result\":\"accepted\"}")
            .Answer("{\"result\":\"token_invalid\"}")
            .Answer("{\"result\":\"ticket_invalid\"}")
            .Answer("{\"result\":\"ticket_expired\"}")
            .Answer("{\"result\":\"rejected\",\"reason\":\"bad_state\"}")
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 500}}}").Answer("{\"result\":\"accepted\"}")
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 999999}}}")
            .Answer("{\"result\":\"rate_limited\",\"retry_after\":5}", status: 429)
            .Answer("{\"result\":\"unavailable\",\"handed_off\":false}", status: 503)
            .Answer("{\"result\":\"unavailable\",\"handed_off\":true}")
            .Answer("oops", status: 502)
            .Fail()
            .Hang();
        const int sends = 13;
        var token = RelayLiveActivityTestValues.NewActivityToken();
        var endsAt = DateTimeOffset.FromUnixTimeSeconds(now + 4321);
        var state = new LiveActivityState(endsAt, IsBreak: false, SecondsLeft: 4321, PhaseTotalSeconds: 7777, Round: 7, TotalRounds: 9);

        for (var i = 0; i < sends; i++)
        {
            await harness.Push.UpdateLiveActivityAsync(new RelayActivityTarget(harness.Ticket, token), state,
                LiveActivityTiming.StaleAt(endsAt), new PhaseAnnouncement(TimerPhase.Focus, 7, 9, 129), CancellationToken.None);
            harness.Time.Advance(TimeSpan.FromMinutes(1)); // past any retry_after pause, so every answer is heard
        }
        // And the paths that never reach the relay.
        await harness.Push.EndLiveActivityAsync(new RelayActivityTarget("damaged-" + harness.Ticket, token), state, CancellationToken.None);
        await harness.Push.EndLiveActivityAsync(new RelayActivityTarget(harness.Ticket, token), state with { Round = 5000 }, CancellationToken.None);

        Assert.Equal(sends + 1, harness.Transport.Sent.Count); // one of them corrected once
        Assert.NotEmpty(harness.Log.Entries);
        var forbidden = new List<string> { harness.Ticket, harness.Ticket.Split('.')[2], token, "4321", "7777", endsAt.ToUnixTimeSeconds().ToString(), "phase.focus" };
        foreach (var envelope in harness.Transport.Sent)
        {
            var json = RelayPushHarness.Body(envelope);
            forbidden.Add(json.GetProperty("id").GetString()!);
            forbidden.Add(json.GetProperty("body").GetProperty("state").GetRawText());
            forbidden.Add(envelope.Signature);
        }
        foreach (var entry in harness.Log.Entries)
            foreach (var needle in forbidden)
                Assert.DoesNotContain(needle, entry.Everything, StringComparison.OrdinalIgnoreCase);

        var shown = $"{new RelayActivityTarget(harness.Ticket, token)} {harness.Push}";
        Assert.DoesNotContain(harness.Ticket, shown);
        Assert.DoesNotContain(token, shown);
    }
}
