// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PushRelay.Client;
using PushRelay.Client.Adapters;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Outbound;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>A relay that answers what the test scripted and records what it was sent. The seam
/// is the client library's own transport port, so everything above it is the real library.</summary>
internal sealed class FakeRelayTransport(string host = "push.example.test") : IRelayTransport
{
    private readonly Queue<Func<CancellationToken, Task<TransportResponse>>> _answers = new();

    public string Host { get; } = host;
    public List<SignedEnvelope> Sent { get; } = [];

    /// <summary>A typed result (or any other body) with an HTTP status.</summary>
    public FakeRelayTransport Answer(string body, int status = 200)
    {
        _answers.Enqueue(_ => Task.FromResult(new TransportResponse(status, Encoding.UTF8.GetBytes(body))));
        return this;
    }

    /// <summary>Connection failure, TLS failure or the transport's own timeout.</summary>
    public FakeRelayTransport Fail()
    {
        _answers.Enqueue(_ => Task.FromException<TransportResponse>(new RelayTransportException("fake")));
        return this;
    }

    /// <summary>A relay that takes the request and never answers.</summary>
    public FakeRelayTransport Hang()
    {
        _answers.Enqueue(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new UnreachableException();
        });
        return this;
    }

    public Task<TransportResponse> SendAsync(SignedEnvelope envelope, CancellationToken cancellationToken)
    {
        lock (Sent) Sent.Add(envelope);
        Func<CancellationToken, Task<TransportResponse>> next;
        lock (_answers)
            next = _answers.Count > 0 ? _answers.Dequeue() : _ => Task.FromResult(Accepted);
        return next(cancellationToken);
    }

    private static TransportResponse Accepted => new(200, "{\"result\":\"accepted\"}"u8.ToArray());
}

/// <summary>A clock a test moves by hand, for the wall clock and for elapsed time alike.</summary>
internal sealed class RelayTestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>One relay adapter over a fake relay, with everything a test wants to look at.</summary>
internal sealed class RelayPushHarness : IDisposable
{
    public const string AppId = "example-app";
    public const string KeyId = "key-1";

    public ServerIdentity Identity { get; } = ServerIdentity.Generate(new SystemRandomSource());
    public FakeRelayTransport Transport { get; } = new();
    public CapturingLogger<RelayDevicePush> Log { get; } = new();
    public RelayTestClock Time { get; } = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    public string Ticket { get; } = RelayTestValues.NewTicket();
    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
    public RelayDevicePush Push { get; }

    public RelayPushHarness(TimeSpan? sendTimeout = null, bool integrationOn = true)
    {
        Push = new RelayDevicePush(() => integrationOn ? Identity : null, AppId, Transport,
            new SystemRandomSource(), Log, Time, sendTimeout);
    }

    public RelayDeviceTarget Target => new(Ticket, Key, KeyId);

    public Task<DeliveryOutcome> SendAsync(string title = "Session starts in 5 minutes", string body = "Linear Algebra, 14:00",
        CancellationToken cancellationToken = default)
        => Push.SendAlertAsync(Target, new PushAlert(title, body), cancellationToken);

    /// <summary>The envelope as the relay would read it.</summary>
    public static JsonElement Body(SignedEnvelope envelope) => JsonDocument.Parse(envelope.Body).RootElement;

    /// <summary>Decrypts the content the way the device does, with the library's own reader.</summary>
    public DecryptedAlert? Decrypt(SignedEnvelope envelope)
    {
        using var key = ContentKey.Create(KeyId, Key);
        return AlertContentCipher.TryDecrypt(key, AppId, PushType.Alert,
            Body(envelope).GetProperty("body").GetProperty("e").GetString()!);
    }

    public void Dispose()
    {
        Push.Dispose();
        Identity.Dispose();
    }
}

/// <summary>
/// The relay adapter: what is sent (a signed envelope the relay accepts, with content only the
/// device can read), and what every answer of relay.v1 section 7 means for the stored
/// registration. An alert is never sent twice, whatever the answer; the one exception the
/// contract allows is the corrected request after clock_skew.
/// </summary>
public class RelayDevicePushTests
{
    private const string Accepted = "{\"result\":\"accepted\"}";

    private delegate bool Ed25519Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message);

    /// <summary>The Ed25519 verifier of the client library (internal there: the library only
    /// signs, its own tests verify with this), so the test checks the signature with the very
    /// implementation the library ships instead of a second one.</summary>
    private static readonly Ed25519Verify LibraryVerify = typeof(RelayClient).Assembly
        .GetType("PushRelay.Client.Core.Ed25519Primitive", throwOnError: true)!
        .GetMethod("Verify")!
        .CreateDelegate<Ed25519Verify>();

    [Theory]
    // relay.v1, section 7: result -> what the caller does with the registration.
    [InlineData("{\"result\":\"accepted\"}", 200, DeliveryOutcome.Delivered)]
    [InlineData("{\"result\":\"token_invalid\"}", 200, DeliveryOutcome.TargetGone)]
    [InlineData("{\"result\":\"ticket_invalid\"}", 200, DeliveryOutcome.RegistrationInvalid)]
    [InlineData("{\"result\":\"ticket_expired\"}", 200, DeliveryOutcome.TargetExpired)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"urgency_not_allowed\"}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 200, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 200, DeliveryOutcome.Failed)]
    // Section 7.3, rule 2: the edge's 429 and 503 with the typed body of their kind are that result.
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 429, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 503, DeliveryOutcome.NotDelivered)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 503, DeliveryOutcome.Failed)]
    // Section 7.3, rules 2 and 3: a 429 or 503 without its typed body, and every other status, is "no answer".
    [InlineData("", 429, DeliveryOutcome.Failed)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 429, DeliveryOutcome.Failed)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 503, DeliveryOutcome.Failed)]
    [InlineData("", 503, DeliveryOutcome.Failed)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 500, DeliveryOutcome.Failed)]
    [InlineData("{\"result\":\"accepted\"}", 202, DeliveryOutcome.Failed)]
    [InlineData("", 404, DeliveryOutcome.Failed)]
    [InlineData("<html>gateway</html>", 200, DeliveryOutcome.Failed)]
    [InlineData("{\"result\":\"accepted\",\"extra\":1}", 200, DeliveryOutcome.Failed)]
    public async Task EveryAnswer_MapsToItsRowHandling_AndTheAlertIsSentExactlyOnce(string answer, int status, DeliveryOutcome expected)
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer(answer, status);

        var outcome = await harness.SendAsync();

        Assert.Equal(expected, outcome);
        Assert.Single(harness.Transport.Sent);
    }

    [Fact]
    public async Task NoAnswerAtAll_KeepsTheRegistration_AndIsNeverRetried()
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Fail();

        Assert.Equal(DeliveryOutcome.Failed, await harness.SendAsync());
        Assert.Single(harness.Transport.Sent);
    }

    [Fact]
    public async Task ARelayThatNeverAnswers_IsGivenUpAfterTheSendTimeout_AndNotRetried()
    {
        using var harness = new RelayPushHarness(sendTimeout: TimeSpan.FromMilliseconds(300));
        harness.Transport.Hang();

        var watch = Stopwatch.StartNew();
        var outcome = await harness.SendAsync();

        Assert.Equal(DeliveryOutcome.Failed, outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.Single(harness.Transport.Sent);
        Assert.Contains(harness.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("did not answer"));
    }

    [Fact]
    public async Task TheCallersBudget_EndsTheSendWithoutAnException_AndWithoutALogLine()
    {
        using var harness = new RelayPushHarness(sendTimeout: TimeSpan.FromSeconds(60));
        harness.Transport.Hang();
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var watch = Stopwatch.StartNew();
        var outcome = await harness.SendAsync(cancellationToken: budget.Token);

        Assert.Equal(DeliveryOutcome.Failed, outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.Single(harness.Transport.Sent);
        Assert.Empty(harness.Log.Entries); // the caller reports its own budget, once per user
    }

    [Fact]
    public void TheProductionSendTimeout_IsWellUnderTheWebPushTimeoutAndTheWorkerBudget()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RelayDevicePush.SendTimeout);
        Assert.True(RelayDevicePush.SendTimeout * 2 <= WebPushDelivery.RequestTimeout);
        Assert.True(RelayDevicePush.SendTimeout * 6 <= BackgroundTaskService.DefaultPerUserPushBudget);
        Assert.True(RelayDevicePush.ConnectTimeout < RelayDevicePush.SendTimeout);
    }

    [Fact]
    public async Task WithTheIntegrationOff_NothingIsSent()
    {
        using var harness = new RelayPushHarness(integrationOn: false);

        Assert.False(harness.Push.IsAvailable);
        Assert.Equal(DeliveryOutcome.Failed, await harness.SendAsync());
        Assert.Empty(harness.Transport.Sent);
    }

    [Fact]
    public async Task TheBytesHandedToTheTransport_AreASignedEnvelopeOfThisServer_WithContentOnlyTheDeviceCanRead()
    {
        using var harness = new RelayPushHarness();

        Assert.Equal(DeliveryOutcome.Delivered, await harness.SendAsync("Linear Algebra", "Starts at 14:00 — Übung 3"));

        var envelope = Assert.Single(harness.Transport.Sent);
        var bytes = envelope.Body.ToArray();
        var body = RelayPushHarness.Body(envelope);

        // The envelope of relay.v1, section 6: exactly these members, for this app and this server.
        Assert.Equal(["app", "body", "delivery", "id", "pub", "ticket", "ts", "type", "v"],
            body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(RelayPushHarness.AppId, body.GetProperty("app").GetString());
        Assert.Equal("alert", body.GetProperty("type").GetString());
        Assert.Equal(1, body.GetProperty("v").GetInt32());
        Assert.Equal(harness.Ticket, body.GetProperty("ticket").GetString());
        Assert.Equal(harness.Time.GetUtcNow().ToUnixTimeSeconds(), body.GetProperty("ts").GetInt64());
        Assert.Equal(16, Base64Url.DecodeFromChars(body.GetProperty("id").GetString()).Length);
        Assert.Equal(harness.Identity.PublicKey.ToArray(), Base64Url.DecodeFromChars(body.GetProperty("pub").GetString()));
        Assert.True(bytes.Length <= 8192);

        // Delivery: an ordinary alert (the profile's "normal"), kept for a day, no collapse value.
        var delivery = body.GetProperty("delivery");
        Assert.Equal(["ttl", "urgency"], delivery.EnumerateObject().Select(p => p.Name));
        Assert.Equal("normal", delivery.GetProperty("urgency").GetString());
        Assert.Equal(86400, delivery.GetProperty("ttl").GetInt32());

        // Section 6.1: Ed25519 over "relay.v1\n" || host || "\n" || the exact body bytes, with
        // the key named in the body. Checked with the client library's own verifier.
        byte[] signed = [.. Encoding.ASCII.GetBytes("relay.v1\n" + harness.Transport.Host + "\n"), .. bytes];
        var signature = Base64Url.DecodeFromChars(envelope.Signature);
        Assert.Equal(64, signature.Length);
        Assert.True(LibraryVerify(signature, harness.Identity.PublicKey.Span, signed));
        signed[^1] ^= 1; // and the verifier does tell: one flipped bit of the body no longer verifies
        Assert.False(LibraryVerify(signature, harness.Identity.PublicKey.Span, signed));

        // Section 9: the body names the key and carries the content, which the relay cannot
        // read and the device's key opens (the library's own reader).
        var alertBody = body.GetProperty("body");
        Assert.Equal(["e", "kid"], alertBody.EnumerateObject().Select(p => p.Name));
        Assert.Equal(RelayPushHarness.KeyId, alertBody.GetProperty("kid").GetString());
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("Linear Algebra", text);
        Assert.DoesNotContain("14:00", text);
        var decrypted = harness.Decrypt(envelope);
        Assert.NotNull(decrypted);
        Assert.Equal("Linear Algebra", decrypted!.Title);
        Assert.Equal("Starts at 14:00 — Übung 3", decrypted.Body);
        Assert.Equal(body.GetProperty("id").GetString(), decrypted.Id);

        // Another device's key does not open it.
        using var other = ContentKey.Create(RelayPushHarness.KeyId, RandomNumberGenerator.GetBytes(32));
        Assert.Null(AlertContentCipher.TryDecrypt(other, RelayPushHarness.AppId, PushType.Alert,
            alertBody.GetProperty("e").GetString()!));
    }

    [Fact]
    public async Task ClockSkew_IsCorrectedOnce_WithTheSameMessageAndTheRelaysTime()
    {
        using var harness = new RelayPushHarness();
        var relayTime = harness.Time.GetUtcNow().ToUnixTimeSeconds() + 900;
        harness.Transport.Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{relayTime}}}").Answer(Accepted);

        Assert.Equal(DeliveryOutcome.Delivered, await harness.SendAsync());

        Assert.Equal(2, harness.Transport.Sent.Count);
        var first = RelayPushHarness.Body(harness.Transport.Sent[0]);
        var second = RelayPushHarness.Body(harness.Transport.Sent[1]);
        // The same message to the provider: same id (the collapse value), same ciphertext.
        Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        Assert.Equal(first.GetProperty("body").GetRawText(), second.GetProperty("body").GetRawText());
        Assert.Equal(relayTime, second.GetProperty("ts").GetInt64());
        var warning = Assert.Single(harness.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("clock", warning.Message);
        Assert.Contains("900", warning.Message);
    }

    [Fact]
    public async Task ClockSkew_KeepsNoOffset_TheNextAlertIsSignedWithTheServersOwnClock()
    {
        using var harness = new RelayPushHarness();
        var own = harness.Time.GetUtcNow().ToUnixTimeSeconds();
        harness.Transport.Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{own + 900}}}").Answer(Accepted).Answer(Accepted);

        await harness.SendAsync();
        await harness.SendAsync();

        Assert.Equal(3, harness.Transport.Sent.Count);
        Assert.Equal(own, RelayPushHarness.Body(harness.Transport.Sent[2]).GetProperty("ts").GetInt64());
    }

    [Fact]
    public async Task ASecondClockSkew_IsNotRetriedAgain()
    {
        using var harness = new RelayPushHarness();
        var relayTime = harness.Time.GetUtcNow().ToUnixTimeSeconds() + 900;
        var skew = $"{{\"result\":\"clock_skew\",\"relay_time\":{relayTime}}}";
        harness.Transport.Answer(skew).Answer(skew).Answer(Accepted);

        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());

        Assert.Equal(2, harness.Transport.Sent.Count);
        Assert.Contains(harness.Log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("second time"));
    }

    [Fact]
    public async Task ARelayTimeMoreThanADayOff_IsIgnored_NoCorrectionAndNoSecondRequest()
    {
        using var harness = new RelayPushHarness();
        var relayTime = harness.Time.GetUtcNow().ToUnixTimeSeconds() + 86401;
        harness.Transport.Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{relayTime}}}").Answer(Accepted);

        Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());

        Assert.Single(harness.Transport.Sent);
        Assert.Contains(harness.Log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ARejectedAlert_IsReportedToTheOperatorWithTheContractsReasonAndNothingElse()
    {
        using var harness = new RelayPushHarness();
        harness.Transport.Answer("{\"result\":\"rejected\",\"reason\":\"app_mismatch\"}");

        await harness.SendAsync();

        var error = Assert.Single(harness.Log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("rejected an alert: app_mismatch.", error.Message);
        var property = Assert.Single(error.Properties, p => p.Key == "Reason");
        Assert.Equal("app_mismatch", property.Value);
    }

    [Fact]
    public void EveryRejectReason_IsSpelledAsInTheContract()
    {
        Assert.Equal("urgency_not_allowed", RelayDevicePush.WireName(RejectReason.UrgencyNotAllowed));
        Assert.Equal("bad_public_key", RelayDevicePush.WireName(RejectReason.BadPublicKey));
        Assert.Equal("malformed", RelayDevicePush.WireName(RejectReason.Malformed));
        Assert.All(Enum.GetValues<RejectReason>(),
            reason => Assert.Matches("^[a-z]+(_[a-z]+)*$", RelayDevicePush.WireName(reason)));
    }

    [Fact]
    public async Task RateLimitedAnswers_AreCountedInOneWarningPerMinuteAtMost()
    {
        using var harness = new RelayPushHarness();
        IEnumerable<CapturingLogger<RelayDevicePush>.Entry> Notices() =>
            harness.Log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("rate_limited"));

        for (var i = 0; i < 5; i++)
        {
            harness.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}");
            Assert.Equal(DeliveryOutcome.NotDelivered, await harness.SendAsync());
        }
        // The first one is reported at once, the next four are only counted.
        Assert.Contains("1 alert(s)", Assert.Single(Notices()).Message);

        harness.Time.Advance(TimeSpan.FromSeconds(61));
        // The edge's own limit arrives as HTTP 429 and counts the same.
        harness.Transport.Answer("{\"result\":\"rate_limited\",\"retry_after\":20}", status: 429);
        await harness.SendAsync();

        Assert.Equal(2, Notices().Count());
        Assert.Contains("5 alert(s)", Notices().Last().Message);
        Assert.Equal(6, harness.Transport.Sent.Count); // none of them was sent again
        Assert.DoesNotContain(harness.Log.Entries, e => e.Level > LogLevel.Warning);
    }

    [Theory]
    [InlineData("not-a-ticket", 32, "key-1")]
    [InlineData(null, 31, "key-1")]
    [InlineData(null, 32, "key with spaces")]
    public async Task ADamagedRegistration_IsReportedAsGone_AndNothingIsSent(string? ticket, int keyBytes, string keyId)
    {
        using var harness = new RelayPushHarness();
        var target = new RelayDeviceTarget(ticket ?? harness.Ticket, new byte[keyBytes], keyId);

        var outcome = await harness.Push.SendAlertAsync(target, new PushAlert("t", "b"), CancellationToken.None);

        Assert.Equal(DeliveryOutcome.RegistrationInvalid, outcome);
        Assert.Empty(harness.Transport.Sent);
    }

    /// <summary>By name, so no control character or unpaired surrogate ends up in a test name
    /// (and from there in the XML test report).</summary>
    private static (string Title, string Body) WorstCase(string name) => name switch
    {
        // Four-byte code points (two UTF-16 units each): the product rule cuts in units.
        "four-byte code points" => (string.Concat(Enumerable.Repeat("🧮", 300)), string.Concat(Enumerable.Repeat("🚀", 700))),
        // Three bytes per unit, the densest ordinary text.
        "three bytes per unit" => (new string('語', 300), new string('水', 900)),
        // Combining marks: one visible character, many code points.
        "combining marks" => ("Z" + new string('́', 200), "e" + string.Concat(Enumerable.Repeat("ạ́", 400))),
        // Control characters: six bytes per unit in the plaintext, the only way past the limit.
        "control characters" => (new string('\u0001', 150), new string('\u0002', 700)),
        "control characters and emoji sequences" =>
            ("Title", new string('\u0001', 250) + string.Concat(Enumerable.Repeat("👩‍👩‍👧‍👦", 60))),
        // Quotes and backslashes double.
        "quotes and backslashes" => (new string('"', 200), new string('\\', 600)),
        // Unpaired surrogates are not text.
        "unpaired surrogates" => ("A\uD83DB", "tail \uDC00 middle \uD83D"),
        "empty" => ("", ""),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("four-byte code points")]
    [InlineData("three bytes per unit")]
    [InlineData("combining marks")]
    [InlineData("control characters")]
    [InlineData("control characters and emoji sequences")]
    [InlineData("quotes and backslashes")]
    [InlineData("unpaired surrogates")]
    [InlineData("empty")]
    public async Task WorstCaseText_IsNeverRefusedByTheLibrary_AndNeverCutInsideACharacter(string worstCase)
    {
        var (title, body) = WorstCase(worstCase);
        using var harness = new RelayPushHarness();

        var outcome = await harness.SendAsync(title, body);

        // Delivered means the library built, encrypted and signed it: no refusal, no log entry.
        Assert.Equal(DeliveryOutcome.Delivered, outcome);
        Assert.Empty(harness.Log.Entries);
        var envelope = Assert.Single(harness.Transport.Sent);
        var e = RelayPushHarness.Body(envelope).GetProperty("body").GetProperty("e").GetString()!;
        var padded = Base64Url.DecodeFromChars(e).Length - 12 - 16; // nonce and tag
        Assert.True(padded <= 2560 && padded % 256 == 0, $"padded plaintext is {padded} bytes");

        var decrypted = harness.Decrypt(envelope);
        Assert.NotNull(decrypted);
        var (fitTitle, fitBody) = RelayAlertText.Fit(new PushAlert(title, body));
        Assert.Equal(fitTitle, decrypted!.Title);
        Assert.Equal(fitBody, decrypted.Body);
        foreach (var text in new[] { decrypted.Title!, decrypted.Body! })
        {
            // Well-formed: every surrogate has its partner, so nothing was cut inside a pair
            // (and UTF-8 encoding it strictly does not throw).
            Assert.Equal(text, new UTF8Encoding(false, true).GetString(new UTF8Encoding(false, true).GetBytes(text)));
        }
    }

    [Fact]
    public async Task NoLogEntryAtAnyLevel_ContainsATicketAKeyTheTextOrAnEnvelope_WhateverTheRelayAnswers()
    {
        const string title = "PrivateCourseNameXyz";
        const string body = "PrivateTopicAbc starts at 14:00";
        using var harness = new RelayPushHarness(sendTimeout: TimeSpan.FromMilliseconds(200));
        var now = harness.Time.GetUtcNow().ToUnixTimeSeconds();
        harness.Transport
            .Answer("{\"result\":\"accepted\"}")
            .Answer("{\"result\":\"token_invalid\"}")
            .Answer("{\"result\":\"ticket_invalid\"}")
            .Answer("{\"result\":\"ticket_expired\"}")
            .Answer("{\"result\":\"rejected\",\"reason\":\"bad_signature\"}")
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 500}}}").Answer("{\"result\":\"accepted\"}")
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 500}}}").Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 500}}}")
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{now + 999999}}}")
            .Answer("{\"result\":\"rate_limited\",\"retry_after\":5}")
            .Answer("{\"result\":\"rate_limited\",\"retry_after\":5}", status: 429)
            .Answer("{\"result\":\"unavailable\",\"handed_off\":false}")
            .Answer("{\"result\":\"unavailable\",\"handed_off\":true}")
            .Answer("oops", status: 502)
            .Answer("not json")
            .Fail()
            .Hang();
        const int sends = 16;

        for (var i = 0; i < sends; i++) await harness.SendAsync(title, body);
        // And the paths that never reach the relay: a damaged row, and text only the adapter sees.
        await harness.Push.SendAlertAsync(new RelayDeviceTarget("damaged-" + harness.Ticket, harness.Key, RelayPushHarness.KeyId),
            new PushAlert(title, body), CancellationToken.None);

        Assert.Equal(18, harness.Transport.Sent.Count); // 16 alerts, two of them corrected once
        Assert.NotEmpty(harness.Log.Entries);
        var forbidden = new List<string> { title, body, "PrivateTopicAbc", harness.Ticket, harness.Ticket.Split('.')[2] };
        forbidden.AddRange(PushRelayTestValues.Spellings(harness.Key));
        foreach (var envelope in harness.Transport.Sent)
        {
            var json = RelayPushHarness.Body(envelope);
            forbidden.Add(json.GetProperty("id").GetString()!);
            forbidden.Add(json.GetProperty("body").GetProperty("e").GetString()!);
            forbidden.Add(envelope.Signature);
        }
        foreach (var entry in harness.Log.Entries)
            foreach (var needle in forbidden)
                Assert.DoesNotContain(needle, entry.Everything, StringComparison.OrdinalIgnoreCase);

        // Nor does anything a debugger or a careless interpolation would print.
        var shown = $"{harness.Target} {harness.Push}";
        Assert.DoesNotContain(harness.Ticket, shown);
        Assert.All(PushRelayTestValues.Spellings(harness.Key), spelling => Assert.DoesNotContain(spelling, shown));
    }

    /// <summary>The relay client is the narrowest client a fixed operator-configured host allows.</summary>
    [Fact]
    public void TheRelayHttpHandler_FollowsNoRedirect_KeepsNoCookies_AndUsesNoProxy()
    {
        using var handler = OperatorHostHttp.CreateHandler(RelayDevicePush.ConnectTimeout);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Credentials);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback); // TLS is the platform's
        Assert.Equal(RelayDevicePush.ConnectTimeout, handler.ConnectTimeout);
    }

    /// <summary>The production construction: with the integration off nothing is built, and the
    /// library's transport refuses anything but https for the configured host.</summary>
    [Fact]
    public async Task TheProductionAdapter_IsInertWithoutAnIdentity()
    {
        var options = Options.Create(new PushRelayOptions());
        using var identity = new PushRelayIdentityProvider(options, new CapturingLogger<PushRelayIdentityProvider>());
        using var push = new RelayDevicePush(identity, options, new CapturingLogger<RelayDevicePush>());

        Assert.False(push.IsAvailable);
        Assert.Equal(DeliveryOutcome.Failed,
            await push.SendAlertAsync(new RelayDeviceTarget(RelayTestValues.NewTicket(), new byte[32], "k"), new PushAlert("t", "b"), CancellationToken.None));
        Assert.Equal("RelayDevicePush { off }", push.ToString());
    }
}

/// <summary>
/// The fallback from end to end (owner decision 2026-12-01, transition only): the real relay
/// adapter over a scripted relay, the dispatcher, and a recording direct way, for one device that
/// has both a relay registration and a direct row. For every answer of the relay: how many
/// requests went to the relay, and whether the alert then went through the direct row. In no
/// case can the device be notified twice: a direct send happens only after an answer that proves
/// the relay delivered nothing.
/// </summary>
public class RelayFallbackEndToEndTests
{
    private const int Session = 7;

    private static async Task<(int RelayRequests, RecordingApplePush Direct, UserAlertDispatch Dispatch, RelayPushHarness Harness)> SendAsync(
        Action<FakeRelayTransport> script, TimeSpan? sendTimeout = null, CancellationToken cancellationToken = default,
        Func<RelayPushHarness, RelayRegistrationEntity>? registration = null)
    {
        var harness = new RelayPushHarness(sendTimeout);
        script(harness.Transport);
        var direct = new RecordingApplePush();
        var row = registration?.Invoke(harness) ?? Registration(harness, harness.Ticket);
        using var web = FanOutRows.KeylessWebPush();

        var dispatch = await new PushDispatcher(direct, harness.Push).SendToUserAsync(
            [FanOutRows.Apns("token-a", Session)], [row], FanOutRows.Payload, web, cancellationToken);

        return (harness.Transport.Sent.Count, direct, dispatch, harness);
    }

    private static RelayRegistrationEntity Registration(RelayPushHarness harness, string ticket) => new()
    {
        AuthUserId = 1,
        AuthSessionId = Session,
        Ticket = ticket,
        TicketExpiresAt = DateTime.UtcNow.AddDays(20),
        ContentKey = harness.Key,
        ContentKeyId = RelayPushHarness.KeyId,
    };

    [Theory]
    // Delivered, or the device is gone: relay only.
    [InlineData("{\"result\":\"accepted\"}", 200, false)]
    [InlineData("{\"result\":\"token_invalid\"}", 200, false)]
    // Provably not delivered: relay, then the direct row, once.
    [InlineData("{\"result\":\"ticket_invalid\"}", 200, true)]
    [InlineData("{\"result\":\"ticket_expired\"}", 200, true)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"app_mismatch\"}", 200, true)]
    [InlineData("{\"result\":\"rejected\",\"reason\":\"bad_signature\"}", 200, true)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 200, true)]
    [InlineData("{\"result\":\"rate_limited\",\"retry_after\":30}", 429, true)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 200, true)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":false}", 503, true)]
    // Unknown: relay only, never a second way.
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 200, false)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 503, false)]
    [InlineData("", 429, false)] // a 429 without its typed body is no answer (relay.v1 section 7.3)
    [InlineData("", 503, false)]
    [InlineData("{\"result\":\"unavailable\",\"handed_off\":true}", 500, false)]
    [InlineData("", 404, false)]
    [InlineData("", 502, false)]
    [InlineData("<html>gateway</html>", 200, false)]
    [InlineData("{\"result\":\"accepted\",\"extra\":1}", 200, false)]
    public async Task OneAnswer_OneRelayRequest_AndADirectSendOnlyWhenNothingCanHaveArrived(string answer, int status, bool directSend)
    {
        var (relayRequests, direct, dispatch, harness) = await SendAsync(relay => relay.Answer(answer, status));
        using var _ = harness;

        Assert.Equal(1, relayRequests);
        Assert.Equal(directSend ? 1 : 0, direct.Alerts.Count);
        Assert.Equal(directSend, Assert.Single(dispatch.RelayRegistrations).Outcome.AllowsAnotherWay());
        if (directSend) Assert.Equal(new PushAlert("Hello", "World"), direct.Alerts[0].Alert);
    }

    [Fact]
    public async Task NoAnswer_TransportFailure_RelayOnly()
    {
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay.Fail());
        using var _1 = harness;

        Assert.Equal(1, relayRequests);
        Assert.Empty(direct.Alerts);
    }

    [Fact]
    public async Task NoAnswer_Timeout_RelayOnly()
    {
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay.Hang(), sendTimeout: TimeSpan.FromMilliseconds(300));
        using var _1 = harness;

        Assert.Equal(1, relayRequests);
        Assert.Empty(direct.Alerts);
    }

    [Fact]
    public async Task TheCallersBudgetRunningOutAtTheRelay_RelayOnly()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay.Hang(), sendTimeout: TimeSpan.FromSeconds(60), budget.Token);
        using var _1 = harness;

        Assert.Equal(1, relayRequests);
        Assert.Empty(direct.Alerts);
    }

    [Fact]
    public async Task ClockSkewCorrected_TwoRelayRequests_NoDirectSend()
    {
        var (relayRequests, direct, dispatch, harness) = await SendAsync(relay => relay
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{RelayTime(900)}}}").Answer("{\"result\":\"accepted\"}"));
        using var _1 = harness;

        Assert.Equal(2, relayRequests);
        Assert.Empty(direct.Alerts);
        Assert.Equal(DeliveryOutcome.Delivered, Assert.Single(dispatch.RelayRegistrations).Outcome);
    }

    [Fact]
    public async Task ClockSkewCorrectedButThenUnknown_TwoRelayRequests_NoDirectSend()
    {
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{RelayTime(900)}}}").Fail());
        using var _1 = harness;

        Assert.Equal(2, relayRequests);
        Assert.Empty(direct.Alerts);
    }

    [Fact]
    public async Task ASecondClockSkew_TwoRelayRequests_ThenTheDirectRow()
    {
        var skew = $"{{\"result\":\"clock_skew\",\"relay_time\":{RelayTime(900)}}}";
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay.Answer(skew).Answer(skew));
        using var _1 = harness;

        Assert.Equal(2, relayRequests);
        Assert.Single(direct.Alerts);
    }

    [Fact]
    public async Task ARelayTimeOutOfBounds_OneRelayRequest_ThenTheDirectRow()
    {
        var (relayRequests, direct, _, harness) = await SendAsync(relay => relay
            .Answer($"{{\"result\":\"clock_skew\",\"relay_time\":{RelayTime(86401)}}}"));
        using var _1 = harness;

        Assert.Equal(1, relayRequests);
        Assert.Single(direct.Alerts);
    }

    [Fact]
    public async Task ADamagedStoredRow_NoRelayRequest_ThenTheDirectRow()
    {
        var (relayRequests, direct, dispatch, harness) = await SendAsync(_ => { },
            registration: h => Registration(h, "not-a-ticket"));
        using var _1 = harness;

        Assert.Equal(0, relayRequests);
        Assert.Single(direct.Alerts);
        Assert.Equal(DeliveryOutcome.RegistrationInvalid, Assert.Single(dispatch.RelayRegistrations).Outcome);
    }

    /// <summary>The relay failure is named in the log (by the adapter, with the contract's words)
    /// next to the line that says the alert went directly; neither contains a secret.</summary>
    [Fact]
    public async Task TheLog_NamesTheRelayFailure_AndContainsNoSecret()
    {
        var (_, direct, _, harness) = await SendAsync(relay => relay.Answer("{\"result\":\"rejected\",\"reason\":\"app_mismatch\"}"));
        using var _1 = harness;

        Assert.Single(direct.Alerts);
        var entry = Assert.Single(harness.Log.Entries);
        Assert.Contains("rejected an alert: app_mismatch.", entry.Message);
        string[] forbidden = ["Hello", "World", "token-a", harness.Ticket, .. PushRelayTestValues.Spellings(harness.Key)];
        Assert.All(forbidden, needle => Assert.DoesNotContain(needle, entry.Everything, StringComparison.OrdinalIgnoreCase));
    }

    private static long RelayTime(int secondsAhead) =>
        new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() + secondsAhead;
}

/// <summary>The byte limit of the encrypted content, proved on the pure function.</summary>
public class RelayAlertTextTests
{
    [Fact]
    public void OrdinaryText_IsExactlyWhatTheDirectWaySends()
    {
        var title = new string('T', 150);
        var body = "Übung — " + new string('b', 600);

        var (fitTitle, fitBody) = RelayAlertText.Fit(new PushAlert(title, body));

        Assert.Equal(ApnsSender.Truncate(title, 100), fitTitle);
        Assert.Equal(ApnsSender.Truncate(body, 500), fitBody);
    }

    [Fact]
    public void TheFrame_IsTheLibrarysPlaintextAroundTheTwoTexts()
    {
        // {"body":"","id":"<22 characters>","title":""}
        Assert.Equal(52, RelayAlertText.FrameBytes);
        Assert.Equal(2508, RelayAlertText.MaxTextBytes);
    }

    [Theory]
    [InlineData("plain", 5)]
    [InlineData("Ü", 2)]
    [InlineData("語", 3)]
    [InlineData("🧮", 4)]
    [InlineData("\"\\", 4)]
    [InlineData("\n\t", 4)]
    [InlineData("\u0001", 6)]
    [InlineData("\u007f", 1)]
    public void EncodedLength_CountsUtf8BytesAfterTheContractsEscapes(string text, int bytes)
        => Assert.Equal(bytes, RelayAlertText.EncodedLength(text));

    [Fact]
    public void TextOverTheByteLimit_GivesWayInTheBody_AtATextElementBoundary()
    {
        var title = new string('\u0001', 100);                                   // 600 bytes
        var body = string.Concat(Enumerable.Repeat(new string('\u0001', 10) + "👩‍👩‍👧‍👦", 40)); // 85 bytes per 21 units

        var (fitTitle, fitBody) = RelayAlertText.Fit(new PushAlert(title, body));

        Assert.Equal(title, fitTitle);
        Assert.EndsWith("…", fitBody);
        Assert.True(RelayAlertText.EncodedLength(fitTitle) + RelayAlertText.EncodedLength(fitBody) <= RelayAlertText.MaxTextBytes);
        // Cut between two text elements: the family emoji (seven code points) is whole or absent.
        var kept = fitBody[..^1];
        Assert.StartsWith(kept, body);
        Assert.True(kept.EndsWith("👩‍👩‍👧‍👦") || kept.EndsWith('\u0001'));
        Assert.False(char.IsHighSurrogate(kept[^1]));
    }

    [Fact]
    public void TheLargestTextThatFits_IsAcceptedByTheLibrary_SoTheBudgetIsNotTooGenerous()
    {
        using var harness = new RelayPushHarness();
        // Exactly MaxTextBytes: 100 + 400 control characters are 3000 bytes, so the body is cut
        // to the last byte that fits.
        var alert = new PushAlert(new string('\u0001', 100), new string('\u0001', 400) + new string('x', 100));
        var (title, body) = RelayAlertText.Fit(alert);
        var used = RelayAlertText.EncodedLength(title) + RelayAlertText.EncodedLength(body);

        Assert.InRange(used, RelayAlertText.MaxTextBytes - 5, RelayAlertText.MaxTextBytes);
        using var identity = ServerIdentity.Generate(new SystemRandomSource());
        var client = new RelayClient(identity, "example-app", new FakeRelayTransport(), new SystemClock(), new SystemRandomSource());
        using var key = ContentKey.Create("k", new byte[32]);
        var request = client.CreateAlert(Ticket.Parse(harness.Ticket), key, new AlertContent(title, body), new Delivery(Urgency.Normal, 60));
        Assert.Equal(PushType.Alert, request.Type);
    }
}
