using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

namespace AgarGame.Server;

public sealed class WorldReplication(
    NodeConfiguration configuration,
    ClusterManager clusterManager,
    GameWorld world,
    ILogger<WorldReplication> logger)
    : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);
    private readonly Dictionary<PeerNode, SemaphoreSlim> _peerWakeups =
        configuration.Peers.ToDictionary(peer => peer, _ => new SemaphoreSlim(0, 1));

    public SemaphoreSlim MutationLock { get; } = new(1, 1);

    public void NotifyWorldChanged()
    {
        // Join e Move sinalizam sob MutationLock. Uma notificação pendente basta:
        // a reserva recebe o snapshot mais recente, mesmo após várias jogadas.
        foreach (var wakeup in _peerWakeups.Values)
        {
            if (wakeup.CurrentCount == 0)
                wakeup.Release();
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_peerWakeups.Select(pair => ReplicateToPeerAsync(pair.Key, pair.Value, stoppingToken)));

    private async Task ReplicateToPeerAsync(PeerNode peer, SemaphoreSlim wakeup, CancellationToken stoppingToken)
    {
        var unavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            await wakeup.WaitAsync(RetryInterval, stoppingToken);
            if (!clusterManager.IsLeader) continue;

            var snapshot = world.CreateWorldSnapshot();
            try
            {
                using var channel = GrpcChannel.ForAddress(peer.Address);
                var client = new ClusterService.ClusterServiceClient(channel);
                var reply = await client.ReplicateWorldAsync(
                    new WorldReplica
                    {
                        LeaderId = configuration.NodeId,
                        Snapshot = snapshot
                    },
                    deadline: DateTime.UtcNow.AddSeconds(2),
                    cancellationToken: stoppingToken);
                // Uma reserva pode já ter esta revisão ou uma mais nova.
                var synchronized = reply.Applied ||
                    (reply.Status is ReplicaStatus.AlreadyCurrent or ReplicaStatus.Stale &&
                     reply.Revision >= snapshot.Revision);
                if (!synchronized)
                {
                    if (!unavailable)
                        logger.LogWarning(
                            "Nó {PeerId} recusou réplica {Revision}: {Status}; revisão local {ReplicaRevision}",
                            peer.NodeId, snapshot.Revision, reply.Status, reply.Revision);
                    unavailable = true;
                    continue;
                }

                if (unavailable)
                    logger.LogInformation("Replicação restabelecida com nó {PeerId}", peer.NodeId);
                unavailable = false;
            }
            catch (RpcException) when (stoppingToken.IsCancellationRequested)
            {
                // Uma chamada gRPC em andamento pode ser cancelada ao desligar o servidor.
                return;
            }
            catch (RpcException exception)
            {
                if (!unavailable)
                    logger.LogWarning("Não foi possível replicar revisão {Revision} para nó {PeerId} ({Status})",
                        snapshot.Revision, peer.NodeId, exception.StatusCode);
                unavailable = true;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Erro inesperado na replicação para nó {PeerId}", peer.NodeId);
            }
        }
    }
}
