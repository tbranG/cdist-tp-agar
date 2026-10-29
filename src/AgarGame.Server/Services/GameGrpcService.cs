using AgarGame.Contracts;
using Grpc.Core;

namespace AgarGame.Server.Services;

public sealed class GameGrpcService(
    NodeConfiguration configuration,
    ClusterManager clusterManager,
    GameWorld world,
    ILogger<GameGrpcService> logger) : GameService.GameServiceBase
{
    public override Task<StatusReply> GetStatus(
        StatusRequest request, ServerCallContext context)
    {
        var leader = clusterManager.Leader;
        return Task.FromResult(new StatusReply
        {
            NodeId = configuration.NodeId,
            LeaderId = leader.LeaderId,
            LeaderAddress = leader.LeaderAddress,
            IsLeader = clusterManager.IsLeader
        });
    }

    public override Task<JoinReply> Join(JoinRequest request, ServerCallContext context)
    {
        if (!clusterManager.IsLeader)
        {
            return Task.FromResult(new JoinReply
            {
                Message = $"Este nó não é o líder. Conecte-se a {clusterManager.Leader.LeaderAddress}."
            });
        }

        var name = request.PlayerName.Trim();
        if (name.Length is < 1 or > 20)
        {
            return Task.FromResult(new JoinReply
            {
                Message = "O nome do jogador deve ter de 1 a 20 caracteres."
            });
        }

        var playerId = world.AddPlayer(name);
        logger.LogInformation("Jogador {PlayerName} entrou no jogo", name);
        return Task.FromResult(new JoinReply
        {
            Accepted = true,
            PlayerId = playerId,
            Message = $"Bem-vindo, {name}!"
        });
    }

    public override Task<ActionReply> Move(MoveRequest request, ServerCallContext context)
    {
        if (!clusterManager.IsLeader)
        {
            return Task.FromResult(new ActionReply
            {
                Message = $"Este nó não é o líder. Conecte-se a {clusterManager.Leader.LeaderAddress}."
            });
        }

        if (!float.IsFinite(request.TargetX) || !float.IsFinite(request.TargetY))
        {
            return Task.FromResult(new ActionReply { Message = "A posição informada é inválida." });
        }

        var moved = world.MovePlayer(request.PlayerId, request.TargetX, request.TargetY);
        return Task.FromResult(new ActionReply
        {
            Accepted = moved,
            Message = moved ? "Movimento aplicado." : "Jogador inexistente ou consumido."
        });
    }

    public override async Task WatchWorld(
        WatchRequest request,
        IServerStreamWriter<WorldSnapshot> responseStream,
        ServerCallContext context)
    {
        if (!clusterManager.IsLeader)
        {
            var leader = clusterManager.Leader;
            throw new RpcException(new Status(
                StatusCode.Unavailable,
                $"Este nó não é o líder. Conecte-se a {leader.LeaderAddress}."));
        }

        while (!context.CancellationToken.IsCancellationRequested)
        {
            await responseStream.WriteAsync(world.CreateWorldSnapshot());
            await Task.Delay(TimeSpan.FromMilliseconds(250), context.CancellationToken);
        }
    }
}
