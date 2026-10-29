using AgarGame.Server;
using AgarGame.Server.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var configuration = NodeConfiguration.Parse(args);
var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(configuration.Port, listenOptions =>
        listenOptions.Protocols = HttpProtocols.Http2);
});

builder.Services.AddGrpc();
builder.Services.AddSingleton(configuration);
builder.Services.AddSingleton<ClusterManager>();
builder.Services.AddSingleton<GameWorld>();
builder.Services.AddHostedService(serviceProvider =>
    serviceProvider.GetRequiredService<ClusterManager>());

var app = builder.Build();
app.MapGrpcService<GameGrpcService>();
app.MapGrpcService<ClusterGrpcService>();

app.Logger.LogInformation(
    "Node {NodeId} listening at {Address}", configuration.NodeId, configuration.Address);

app.Run();
