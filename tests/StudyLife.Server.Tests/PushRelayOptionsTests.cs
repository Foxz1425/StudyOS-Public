// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StudyLife.Server.Configuration;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>
/// The PushRelay configuration section through the production registration
/// (StudyLifeOptionsRegistration): the relay is ON by default, <c>PushRelay:Enabled</c> is the
/// operator's only switch, the pinned private key is validated at start-up, and the retired
/// <c>AppId</c>/<c>BaseUrl</c> keys are ignored without stopping a deployment that still sets them.
/// </summary>
public class PushRelayOptionsTests
{
    private static readonly string ValidKey = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>A switched-off relay never touches the secrets: an instance without a database does for it.</summary>
    private static SystemSecretsService NeverUsedSecrets() =>
        (SystemSecretsService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SystemSecretsService));

    [Fact]
    public void Section_Absent_MeansTheRelayIsOn()
    {
        var options = TestOptions.For<PushRelayOptions>().Value;

        Assert.True(options.Enabled);
        Assert.Null(options.PrivateKey);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("true", true)]
    public void Enabled_BindsTheOperatorsSwitch(string value, bool expected)
        => Assert.Equal(expected, TestOptions.For<PushRelayOptions>(("PushRelay:Enabled", value)).Value.Enabled);

    [Fact]
    public void Section_BindsEveryKeyItDocuments()
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:Enabled", "true"),
            ("PushRelay:PrivateKey", ValidKey)).Value;

        Assert.True(options.Enabled);
        Assert.Equal(ValidKey, options.PrivateKey);
    }

    /// <summary>A deployment from before the cut-over still sets the old keys: it starts, and the
    /// values change nothing - the relay is built in.</summary>
    [Fact]
    public void TheRetiredAppIdAndBaseUrl_AreIgnored_EvenWhenMalformed()
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", "Not A Valid App Id"),
            ("PushRelay:BaseUrl", "http://not-https.example.test/with/a/path")).Value;

        Assert.True(options.Enabled);
        Assert.Equal("studyatrium", PushRelayApp.AppId);
        Assert.Equal("https://push.studyatrium.app/", PushRelayApp.BaseAddress.AbsoluteUri);
    }

    [Fact]
    public async Task TheRetiredKeys_AreNamedInOneInformationLine_NeverTheirValues()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PushRelay:AppId"] = "legacy-app-id-value",
            ["PushRelay:BaseUrl"] = "https://legacy.example.test",
        }).Build();
        var log = new CapturingLogger<PushRelayIdentityProvider>();
        using var provider = new PushRelayIdentityProvider(
            Options.Create(new PushRelayOptions { Enabled = false }), log, configuration);

        await provider.InitializeAsync(NeverUsedSecrets());

        var line = Assert.Single(log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("no longer used"));
        Assert.Contains("PushRelay:AppId", line.Message);
        Assert.Contains("PushRelay:BaseUrl", line.Message);
        Assert.DoesNotContain("legacy-app-id-value", line.Everything);
        Assert.DoesNotContain("legacy.example.test", line.Everything);
    }

    [Fact]
    public async Task WithoutTheRetiredKeys_NoSuchLineIsLogged()
    {
        var log = new CapturingLogger<PushRelayIdentityProvider>();
        using var provider = new PushRelayIdentityProvider(
            Options.Create(new PushRelayOptions { Enabled = false }), log, new ConfigurationBuilder().Build());

        await provider.InitializeAsync(NeverUsedSecrets());

        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("no longer used"));
    }

    [Fact]
    public void ValidKey_PassesTheStartupValidation()
        => Assert.Equal(ValidKey, TestOptions.For<PushRelayOptions>(("PushRelay:PrivateKey", ValidKey)).Value.PrivateKey);

    public static TheoryData<string> MalformedKeys() =>
    [
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), // padded base64
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), // hex decodes to 48 bytes
        Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(31)),
        Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(33)),
        Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(64)), // seed plus public key
        ValidKey + "\n",
    ];

    [Theory]
    [MemberData(nameof(MalformedKeys))]
    public void PrivateKey_ThatIsNotAStrictBase64UrlSeed_IsRejected_WithoutEchoingIt(string privateKey)
    {
        var options = TestOptions.For<PushRelayOptions>(("PushRelay:PrivateKey", privateKey));

        var error = Assert.Throws<OptionsValidationException>(() => options.Value);

        Assert.DoesNotContain(privateKey.Trim(), error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A pinned key of a server that switched the relay off is never read.</summary>
    [Fact]
    public void AMalformedKey_OfASwitchedOffRelay_IsNotAnError()
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:Enabled", "false"), ("PushRelay:PrivateKey", "not-a-key"));

        Assert.False(options.Value.Enabled);
    }
}
