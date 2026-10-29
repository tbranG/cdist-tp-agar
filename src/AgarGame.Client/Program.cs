using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

var serverAddress = ReadOption(args, "--server") ?? "http://localhost:5001";
Console.Write("Nome do jogador: ");
var playerName = Console.ReadLine()?.Trim() ?? string.Empty;

if (playerName.Length is < 1 or > 20)
{
    Console.Error.WriteLine("O nome deve ter de 1 a 20 caracteres.");
    return 1;
}

using var initialChannel = GrpcChannel.ForAddress(serverAddress);
var initialClient = new GameService.GameServiceClient(initialChannel);
var status = await initialClient.GetStatusAsync(new StatusRequest());
if (string.IsNullOrWhiteSpace(status.LeaderAddress))
{
    Console.Error.WriteLine("Ainda não há líder eleito. Tente novamente em alguns segundos.");
    return 1;
}

using var gameChannel = status.LeaderAddress == serverAddress
    ? initialChannel
    : GrpcChannel.ForAddress(status.LeaderAddress);

var gameClient = new GameService.GameServiceClient(gameChannel);
var join = await gameClient.JoinAsync(new JoinRequest { PlayerName = playerName });
if (!join.Accepted)
{
    Console.Error.WriteLine(join.Message);
    return 1;
}

Console.WriteLine($"{join.Message} Use W/A/S/D para mover e Q para sair.");
using var cancellation = new CancellationTokenSource();
WorldSnapshot? latestWorld = null;
var worldLock = new object();
var targetX = 0f;
var targetY = 0f;
var hasPosition = false;
var playerId = join.PlayerId;
var streamTask = ReadWorldAsync(gameClient, cancellation.Token, snapshot =>
{
    lock (worldLock)
    {
        latestWorld = snapshot;
        var player = snapshot.Players.FirstOrDefault(player => player.Id == playerId);
        if (player is not null)
        {
            targetX = player.X;
            targetY = player.Y;
            hasPosition = true;
        }
    }
});
var lastRenderedAt = DateTime.MinValue;

try
{
    while (!cancellation.IsCancellationRequested)
    {
        if (streamTask.IsFaulted)
        {
            await streamTask;
        }

        while (Console.KeyAvailable)
        {
            var key = Console.ReadKey(intercept: true).Key;
            switch (key)
            {
                case ConsoleKey.Q: cancellation.Cancel(); break;
            }

            if (key is ConsoleKey.W or ConsoleKey.A or ConsoleKey.S or ConsoleKey.D)
            {
                lock (worldLock)
                {
                    if (!hasPosition)
                    {
                        continue;
                    }

                    targetY += key == ConsoleKey.W ? -35 : key == ConsoleKey.S ? 35 : 0;
                    targetX += key == ConsoleKey.A ? -35 : key == ConsoleKey.D ? 35 : 0;
                }

                await gameClient.MoveAsync(new MoveRequest
                {
                    PlayerId = playerId,
                    TargetX = targetX,
                    TargetY = targetY
                });
            }
        }

        if (DateTime.UtcNow - lastRenderedAt >= TimeSpan.FromMilliseconds(500))
        {
            WorldSnapshot? snapshot;
            lock (worldLock)
            {
                snapshot = latestWorld;
            }

            if (snapshot is not null)
            {
                RenderWorld(snapshot, playerId);
                lastRenderedAt = DateTime.UtcNow;
            }
        }

        await Task.Delay(40, cancellation.Token);
    }
}
catch (OperationCanceledException)
{
}
catch (RpcException exception)
{
    Console.Error.WriteLine($"Falha na comunicação com o servidor: {exception.Status.Detail}");
    return 1;
}
finally
{
    cancellation.Cancel();
    try
    {
        await streamTask;
    }
    catch (OperationCanceledException)
    {
    }
}

return 0;

static string? ReadOption(string[] arguments, string option)
{
    for (var index = 0; index < arguments.Length - 1; index++)
    {
        if (string.Equals(arguments[index], option, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}

static async Task ReadWorldAsync(
    GameService.GameServiceClient client,
    CancellationToken cancellationToken,
    Action<WorldSnapshot> onSnapshot)
{
    using var call = client.WatchWorld(new WatchRequest(), cancellationToken: cancellationToken);
    await foreach (var snapshot in call.ResponseStream.ReadAllAsync(cancellationToken))
    {
        onSnapshot(snapshot);
    }
}

static void RenderWorld(WorldSnapshot snapshot, string playerId)
{
    Console.Clear();
    Console.WriteLine($"Agar Online | bolinhas: {snapshot.Pellets.Count}");
    Console.WriteLine("W/A/S/D movimenta sua célula; Q encerra.");
    foreach (var player in snapshot.Players.OrderByDescending(player => player.Mass))
    {
        var marker = player.Id == playerId ? " (você)" : string.Empty;
        Console.WriteLine(
            $"{player.Name}{marker}: massa {player.Mass:F0}, posição ({player.X:F0}, {player.Y:F0})");
    }

    if (snapshot.Players.All(player => player.Id != playerId))
    {
        Console.WriteLine("Você foi consumido por uma célula maior.");
    }
}
