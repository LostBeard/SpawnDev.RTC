using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;

namespace SpawnDev.RTC.Server.Extensions;

/// <summary>
/// ASP.NET Core wire-up helpers for <see cref="TrackerSignalingServer"/>.
/// </summary>
public static class SignalingAppBuilderExtensions
{
    /// <summary>
    /// Also answer BitTorrent clients over UDP (BEP 15, <c>udp://host:port</c>) for <paramref name="tracker"/>, until the application stops.
    /// The port is opened at once, so a taken port throws here. A reverse proxy does not pass UDP on: the clients have to reach this port directly.
    /// </summary>
    public static UdpTracker UseRtcUdpTracker(this IApplicationBuilder app, TrackerSignalingServer tracker, int port = 6969, IPAddress? address = null)
    {
        var udp = new UdpTracker(tracker, port, address);
        app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => udp.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)));
        return udp;
    }

    /// <summary>
    /// Map a WebRTC signaling endpoint at <paramref name="path"/> backed by
    /// a fresh <see cref="TrackerSignalingServer"/>. One-line consumer wire-up:
    /// <code>
    ///     app.UseWebSockets();
    ///     app.UseRtcSignaling("/announce");
    /// </code>
    /// </summary>
    /// <param name="app">The application builder (e.g. <c>WebApplication</c>).</param>
    /// <param name="path">URL path to listen on. WebTorrent convention is <c>/announce</c>.</param>
    /// <param name="options">Optional server tuning. See <see cref="TrackerServerOptions"/>.</param>
    /// <returns>The underlying <see cref="TrackerSignalingServer"/> so callers can
    /// query <see cref="TrackerSignalingServer.Rooms"/> / <see cref="TrackerSignalingServer.TotalPeers"/>
    /// for health checks and metrics.</returns>
    public static TrackerSignalingServer UseRtcSignaling(
        this IApplicationBuilder app,
        string path = "/announce",
        TrackerServerOptions? options = null)
    {
        var server = new TrackerSignalingServer(options);
        app.UseRtcSignaling(path, server);
        return server;
    }

    /// <summary>
    /// Map a WebRTC signaling endpoint at <paramref name="path"/> backed by an
    /// existing <see cref="TrackerSignalingServer"/>. Use when the consumer
    /// needs to construct the server themselves (for DI or per-request options).
    /// </summary>
    public static IApplicationBuilder UseRtcSignaling(
        this IApplicationBuilder app,
        string path,
        TrackerSignalingServer server)
    {
        app.Map(path, branch => branch.Run(server.HandleWebSocketAsync));
        // BEP 48: clients find the scrape address by replacing "announce" after the last slash. No such name, no scrape.
        var name = path.LastIndexOf('/') + 1;
        if (server.Options.HttpTracker && path.AsSpan(name).StartsWith("announce"))
            app.Map(string.Concat(path.AsSpan(0, name), "scrape", path.AsSpan(name + "announce".Length)), branch => branch.Run(server.HandleHttpScrapeAsync));
        return app;
    }
}
