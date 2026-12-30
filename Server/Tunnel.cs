using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VRCX.Sync;

namespace VRCX.Server;

internal static class Tunnel
{
    internal static async Task Run(string domain, SyncServer server, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenAnyIP(8080);
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 32;
            // Each client can hold a pipeline, four API connections and a merge.
            options.Limits.MaxConcurrentUpgradedConnections = 24;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) || request.Path.Value != Protocol.SocketPath ||
                !domain.Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase) ||
                request.QueryString.HasValue || request.Headers.ContainsKey("Origin") ||
                !context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
            await server.ServeStream(stream, session.Token);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                session.CancelAfter(TimeSpan.FromSeconds(2));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, session.Token); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
        });
        await app.RunAsync(ct);
    }
}
