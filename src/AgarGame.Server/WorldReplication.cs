using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;
using System.Collections.Concurrent;

namespace AgarGame.Server;

public sealed class WorldReplication(
    NodeConfiguration configuration,
    ClusterManager clusterManager,
    GameWorld world,
    ILogger<WorldReplication> logger)
    : BackgroundService
{
    private readonly ConcurrentDictionary<int, byte> _unavailablePeers = new();
    public SemaphoreSlim MutationLock { get; } = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(250, stoppingToken);
            if (clusterManager.IsLeader)
                await PublishAsync(world.CreateWorldSnapshot(), stoppingToken);
        }
    }

    public async Task PublishAsync(WorldSnapshot snapshot, CancellationToken cancellationToken)
    {
        var tasks = configuration.Peers.Select(async peer =>
        {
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
                    cancellationToken: cancellationToken);
                // Uma chamada periódica pode repetir uma revisão ou chegar depois
                // de outra mais nova. Ambas indicam uma reserva alcançável e atualizada.
                var synchronized = reply.Applied ||
                    (reply.Status is ReplicaStatus.AlreadyCurrent or ReplicaStatus.Stale &&
                     reply.Revision >= snapshot.Revision);
                if (!synchronized)
                {
                    if (!cancellationToken.IsCancellationRequested &&
                        _unavailablePeers.TryAdd(peer.NodeId, 0))
                        logger.LogWarning(
                            "Nó {PeerId} recusou réplica {Revision}: {Status}; revisão local {ReplicaRevision}",
                            peer.NodeId, snapshot.Revision, reply.Status, reply.Revision);
                    return;
                }

                if (_unavailablePeers.TryRemove(peer.NodeId, out _))
                    logger.LogInformation("Replicação restabelecida com nó {PeerId}", peer.NodeId);
            }
            catch (RpcException exception) when (
                exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded
                    or StatusCode.FailedPrecondition)
            {
                if (!cancellationToken.IsCancellationRequested &&
                    _unavailablePeers.TryAdd(peer.NodeId, 0))
                    logger.LogWarning("Não foi possível replicar revisão {Revision} para nó {PeerId}",
                        snapshot.Revision, peer.NodeId);
            }
        });

        await Task.WhenAll(tasks);
    }
}
