// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>Which entry of the push device list is "this device" (PushDeviceManager only renders it).</summary>
public class PushDeviceMarkingTests
{
    private const string Hash = "AB12";

    private static PushSubscriptionListItemDto Browser(string hash) =>
        new() { Id = 1, EndpointHash = hash, Channel = PushSubscriptionListItemDto.ChannelWebPush };

    private static PushSubscriptionListItemDto App(bool current) =>
        new() { Id = -1, EndpointHash = "", Channel = PushSubscriptionListItemDto.ChannelRelay, IsCurrentDevice = current };

    [Fact]
    public void ABrowser_IsThisDevice_WhenItsEndpointHashIsTheLocalOne()
    {
        Assert.True(PushDeviceMarking.IsThisDevice(Browser(Hash), Hash));
        Assert.False(PushDeviceMarking.IsThisDevice(Browser("FFFF"), Hash));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithoutALocalHash_NoBrowserIsThisDevice_NotEvenOneWithAnEmptyHash(string? local)
    {
        Assert.False(PushDeviceMarking.IsThisDevice(Browser(Hash), local));
        Assert.False(PushDeviceMarking.IsThisDevice(Browser(""), local));
    }

    /// <summary>The app's shell reports no hash any more (GetEndpointHashAsync returns null): its
    /// device is marked by the server, by the sign-in session.</summary>
    [Fact]
    public void AnApp_IsThisDevice_WhenTheServerSaysSo_WithoutAnyLocalHash()
    {
        Assert.True(PushDeviceMarking.IsThisDevice(App(current: true), currentEndpointHash: null));
        Assert.False(PushDeviceMarking.IsThisDevice(App(current: false), currentEndpointHash: null));
    }

    [Fact]
    public void AnApp_NeverMatchesABrowsersHash_AndIsNeverAnUnsubscribableBrowserSubscription()
    {
        Assert.False(PushDeviceMarking.IsThisDevice(App(current: false), Hash));
        // Removing the app's own entry must not try to remove a local browser subscription.
        Assert.False(PushDeviceMarking.IsThisBrowserSubscription(App(current: true), Hash));
    }

    /// <summary>A list from an older server has no Channel and no IsCurrentDevice: the entries read as
    /// browsers, and the hash rule works as before.</summary>
    [Fact]
    public void AListFromAnOlderServer_ReadsAsBrowsers()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<PushSubscriptionListItemDto>(
            "{\"id\":3,\"createdAt\":null,\"userAgent\":\"Firefox\",\"endpointHash\":\"AB12\"}",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.Equal(PushSubscriptionListItemDto.ChannelWebPush, old.Channel);
        Assert.False(old.IsCurrentDevice);
        Assert.True(PushDeviceMarking.IsThisDevice(old, Hash));
    }
}
