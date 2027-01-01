using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.RTC.Demo.Shared.UnitTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpawnDev.RTC.Server.Extensions;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    public class DesktopRTCTests : RTCTestBase
    {
        public DesktopRTCTests() : base()
        {

        }

        protected override async Task<(string Url, IAsyncDisposable? Server)?> StartTrackerAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.UseWebSockets();
            app.UseRtcSignaling("/announce");
            await app.StartAsync();
            return (app.Urls.First().Replace("http://", "ws://") + "/announce", app);
        }
    }
}
