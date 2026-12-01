// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using StudyLife.Server.Configuration;

namespace StudyLife.Server.Tests;

/// <summary>
/// The PushRelay configuration section through the production registration
/// (StudyLifeOptionsRegistration): key names, the "unset means off" default and the start-up
/// validation of a half-configured or malformed section.
/// </summary>
public class PushRelayOptionsTests
{
    private static readonly string ValidKey = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Section_Absent_MeansIntegrationOff()
    {
        var options = TestOptions.For<PushRelayOptions>().Value;

        Assert.False(options.Enabled);
        Assert.Null(options.AppId);
        Assert.Null(options.BaseUrl);
        Assert.Null(options.PrivateKey);
    }

    [Fact]
    public void Section_BindsEveryKeyItDocuments()
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", "example-app"),
            ("PushRelay:BaseUrl", "https://push.example.test"),
            ("PushRelay:PrivateKey", ValidKey)).Value;

        Assert.True(options.Enabled);
        Assert.Equal("example-app", options.AppId);
        Assert.Equal("https://push.example.test", options.BaseUrl);
        Assert.Equal(ValidKey, options.PrivateKey);
    }

    [Theory]
    [InlineData("https://push.example.test")]
    [InlineData("https://push.example.test/")]
    [InlineData("https://push.example.test:8443")]
    public void AppIdAndBaseUrl_WithoutAPrivateKey_AreEnough(string baseUrl)
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", "a"), ("PushRelay:BaseUrl", baseUrl)).Value;

        Assert.True(options.Enabled);
    }

    /// <summary>Inert like a Vapid:Subject without keys: the two values that switch the
    /// integration on are missing, so nothing reads the key.</summary>
    [Fact]
    public void PrivateKeyAlone_IsNotAnError_AndDoesNotSwitchTheIntegrationOn()
    {
        var options = TestOptions.For<PushRelayOptions>(("PushRelay:PrivateKey", ValidKey)).Value;

        Assert.False(options.Enabled);
    }

    [Theory]
    [InlineData("PushRelay:AppId", "example-app")]
    [InlineData("PushRelay:BaseUrl", "https://push.example.test")]
    public void OnlyOneOfAppIdAndBaseUrl_IsRejected(string key, string value)
    {
        var options = TestOptions.For<PushRelayOptions>((key, value));

        Assert.Throws<OptionsValidationException>(() => options.Value);
    }

    [Theory]
    [InlineData("Example-App")]
    [InlineData("-example")]
    [InlineData("example_app")]
    [InlineData("example app")]
    [InlineData(" example-app")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 64 characters
    public void AppId_OutsideTheContractSyntax_IsRejected(string appId)
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", appId), ("PushRelay:BaseUrl", "https://push.example.test"));

        Assert.Throws<OptionsValidationException>(() => options.Value);
    }

    [Theory]
    [InlineData("http://push.example.test")]
    [InlineData("push.example.test")]
    [InlineData("/relay")]
    [InlineData("https://push.example.test/v1")]
    [InlineData("https://push.example.test?x=1")]
    [InlineData("https://push.example.test/#x")]
    [InlineData("https://user:secret@push.example.test")]
    [InlineData("ftp://push.example.test")]
    public void BaseUrl_ThatIsNotAPlainHttpsHost_IsRejected_WithoutEchoingIt(string baseUrl)
    {
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", "example-app"), ("PushRelay:BaseUrl", baseUrl));

        var error = Assert.Throws<OptionsValidationException>(() => options.Value);

        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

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
        var options = TestOptions.For<PushRelayOptions>(
            ("PushRelay:AppId", "example-app"),
            ("PushRelay:BaseUrl", "https://push.example.test"),
            ("PushRelay:PrivateKey", privateKey));

        var error = Assert.Throws<OptionsValidationException>(() => options.Value);

        Assert.DoesNotContain(privateKey.Trim(), error.ToString(), StringComparison.Ordinal);
    }
}
