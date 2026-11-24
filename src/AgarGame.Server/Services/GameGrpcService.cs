using AgarGame.Contracts;
using Grpc.Core;

namespace AgarGame.Server.Services;

public sealed class GameGrpcService(
    NodeConfiguration configuration,
    ClusterManager clusterManager,
    GameWorld world,
    WorldReplication replication,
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

    public override async Task<JoinReply> Join(JoinRequest request, ServerCallContext context)
    {
        if (!clusterManager.IsLeader)
        {
            return new JoinReply
            {
                Message = $"Este nó não é o líder. Conecte-se a {clusterManager.Leader.LeaderAddress}."
            };
        }

        var name = request.PlayerName.Trim();
        if (name.Length is < 1 or > 20)
        {
            return new JoinReply
            {
                Message = "O nome do jogador deve ter de 1 a 20 caracteres."
            };
        }

        await replication.MutationLock.WaitAsync(context.CancellationToken);
        try
        {
            if (!clusterManager.IsLeader)
            {
                return new JoinReply { Message = "O líder mudou. Tente novamente." };
            }

            if (!string.IsNullOrEmpty(request.PlayerId))
            {
                return world.HasPlayer(request.PlayerId, name)
                    ? new JoinReply { Accepted = true, PlayerId = request.PlayerId,
                        Message = $"Reconectado como {name}." }
                    : new JoinReply
                    {
                        // O líder já recuperou a revisão mais recente dos outros nós antes
                        // de assumir; se o jogador não está nela, a partida dele se perdeu
                        // (ex.: todos os servidores caíram). Tentar de novo não adianta.
                        IdentityLost = true,
                        Message = "Identidade não encontrada no estado do novo líder."
                    };
            }

            var playerId = world.AddPlayer(name);
            await replication.PublishAsync(world.CreateWorldSnapshot(), context.CancellationToken);
            logger.LogInformation("Jogador {PlayerName} entrou no jogo", name);
            return new JoinReply
            {
                Accepted = true,
                PlayerId = playerId,
                Message = $"Bem-vindo, {name}!"
            };
        }
        finally
        {
            replication.MutationLock.Release();
        }
    }

    public override async Task<ActionReply> Move(MoveRequest request, ServerCallContext context)
    {
        if (!clusterManager.IsLeader)
        {
            return new ActionReply
            {
                Message = $"Este nó não é o líder. Conecte-se a {clusterManager.Leader.LeaderAddress}."
            };
        }

        if (!float.IsFinite(request.TargetX) || !float.IsFinite(request.TargetY))
        {
            return new ActionReply { Message = "A posição informada é inválida." };
        }

        await replication.MutationLock.WaitAsync(context.CancellationToken);
        try
        {
            if (!clusterManager.IsLeader)
            {
                return new ActionReply { Message = "O líder mudou. Tente novamente." };
            }

            var moved = world.MovePlayer(request.PlayerId, request.TargetX, request.TargetY);
            if (moved)
            {
                await replication.PublishAsync(world.CreateWorldSnapshot(), context.CancellationToken);
            }

            return new ActionReply
            {
                Accepted = moved,
                Message = moved ? "Movimento aplicado." : "Jogador inexistente ou consumido."
            };
        }
        finally
        {
            replication.MutationLock.Release();
        }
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

        try
        {
            while (!context.CancellationToken.IsCancellationRequested)
            {
                if (!clusterManager.IsLeader)
                {
                    throw new RpcException(new Status(StatusCode.Unavailable, "Líder alterado."));
                }
                await responseStream.WriteAsync(world.CreateWorldSnapshot());
                await Task.Delay(TimeSpan.FromMilliseconds(250), context.CancellationToken);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // O cliente fechou o stream normalmente.
        }
    }
}
