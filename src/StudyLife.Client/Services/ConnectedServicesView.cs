// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Client.Services;

/// <summary>How pushes reach this device.</summary>
public enum PushChannel
{
    /// <summary>The browser: Web Push, straight from the server.</summary>
    WebPush,

    /// <summary>The app: Apple push through the relay this server uses.</summary>
    AppleViaRelay,

    /// <summary>The app on a device or build without push, or on a server that has the relay
    /// switched off (it then sends no push to the app).</summary>
    Unavailable,
}

/// <summary>The studylife-ai add-on, as the capabilities report it.</summary>
public enum AiAddonState
{
    NotConfigured,

    /// <summary>Every model runs on a host the operator controls.</summary>
    LocalOnly,

    /// <summary>At least one model is an external provider (asked for consent before use).</summary>
    ExternalProviders,

    /// <summary>Configured, but which providers it uses is not known right now.</summary>
    ProviderUnknown,
}

/// <summary>The "this device" line of the push relay card.</summary>
public enum RelayDeviceLine
{
    /// <summary>Not shown: an app on a server that does not use the relay (the card says so already).</summary>
    Hidden,

    /// <summary>The browser: Web Push needs no relay.</summary>
    Browser,

    Registered,
    Pending,
    Failed,
    DeviceNotSupported,
    NotOffered,

    /// <summary>An app shell that does not report its relay state (older than the status member).</summary>
    Unknown,
}

/// <summary>Everything the push relay card shows. <see cref="ServerId"/> is only for the support details.</summary>
public sealed record PushRelayView(
    bool ServerUsesRelay,
    bool Alerts,
    bool LiveActivities,
    bool Background,
    RelayDeviceLine Device,
    DateTimeOffset? DeviceSince,
    string? ServerId);

/// <summary>
/// What this server and this device are connected to, derived from GET api/system/capabilities and
/// the native shell's reports. Pure: no I/O, so every state of the cards is decided (and tested) here
/// and the components only render.
/// </summary>
public sealed record ConnectedServicesView(PushChannel Push, AiAddonState Ai, PushRelayView Relay)
{
    /// <summary>relay.v1 push type names (PushRelayCapabilityDto.Types).</summary>
    public const string AlertType = "alert";
    public const string LiveActivityType = "liveactivity";
    public const string BackgroundType = "background";

    /// <param name="capabilities">The server's capabilities (never null here: without them nothing is shown).</param>
    /// <param name="nativeApp">True inside a native app shell (INativeAppAuth.IsAvailable).</param>
    /// <param name="nativePushAvailable">True when the shell can receive Apple pushes (INativePush.IsAvailable).</param>
    /// <param name="device">What the shell reports about its relay registration.</param>
    public static ConnectedServicesView From(
        SystemCapabilitiesResponseDto capabilities, bool nativeApp, bool nativePushAvailable, NativeRelayStatus device)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(device);

        var relay = capabilities.PushRelay;
        var types = relay?.Types ?? [];
        // A server that announces its identity but lists no type sends nothing through the relay yet.
        var serverUsesRelay = relay is { Enabled: true } && types.Count > 0;
        var line = DeviceLine(serverUsesRelay, nativeApp, device.State);

        var view = new PushRelayView(
            serverUsesRelay,
            serverUsesRelay && types.Contains(AlertType, StringComparer.Ordinal),
            serverUsesRelay && types.Contains(LiveActivityType, StringComparer.Ordinal),
            serverUsesRelay && types.Contains(BackgroundType, StringComparer.Ordinal),
            line,
            line == RelayDeviceLine.Registered ? device.Since : null,
            string.IsNullOrEmpty(relay?.ServerId) ? null : relay.ServerId);

        return new ConnectedServicesView(ChannelOf(nativeApp, nativePushAvailable, serverUsesRelay), AiOf(capabilities), view);
    }

    private static RelayDeviceLine DeviceLine(bool serverUsesRelay, bool nativeApp, NativeRelayState state)
    {
        if (!nativeApp) return RelayDeviceLine.Browser;
        if (!serverUsesRelay) return RelayDeviceLine.Hidden;
        return state switch
        {
            NativeRelayState.Registered => RelayDeviceLine.Registered,
            NativeRelayState.Pending => RelayDeviceLine.Pending,
            NativeRelayState.Failed => RelayDeviceLine.Failed,
            NativeRelayState.DeviceNotSupported => RelayDeviceLine.DeviceNotSupported,
            NativeRelayState.NotOffered => RelayDeviceLine.NotOffered,
            _ => RelayDeviceLine.Unknown,
        };
    }

    // Inside the app the relay is the only way a server reaches the device: either the server uses
    // it (whether this device has registered yet is the relay card's line), or no push arrives.
    private static PushChannel ChannelOf(bool nativeApp, bool nativePushAvailable, bool serverUsesRelay)
    {
        if (!nativeApp) return PushChannel.WebPush;
        if (!nativePushAvailable || !serverUsesRelay) return PushChannel.Unavailable;
        return PushChannel.AppleViaRelay;
    }

    private static AiAddonState AiOf(SystemCapabilitiesResponseDto capabilities) => capabilities switch
    {
        { AiAvailable: false } => AiAddonState.NotConfigured,
        { AiProvider: null } => AiAddonState.ProviderUnknown,
        { AiProvider.AnyExternal: true } => AiAddonState.ExternalProviders,
        _ => AiAddonState.LocalOnly,
    };
}
