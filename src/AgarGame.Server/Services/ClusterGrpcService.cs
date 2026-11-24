using AgarGame.Contracts;
using Grpc.Core;

namespace AgarGame.Server.Services;

public sealed class ClusterGrpcService(
    NodeConfiguration configuration,
    ClusterManager clusterManager,
    GameWorld world) : ClusterService.ClusterServiceBase
{
    public override Task<ElectionReply> Election(
        ElectionRequest request, ServerCallContext context)
    {
        clusterManager.OnElectionRequest(request.NodeId);
        return Task.FromResult(new ElectionReply { Alive = true });
    }

    public override Task<Empty> DeclareLeader(
        LeaderAnnouncement request, ServerCallContext context)
    {
        if (configuration.Peers.All(peer => peer.NodeId != request.LeaderId ||
            peer.Address != request.LeaderAddress))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument, "O líder anunciado não pertence à configuração do cluster."));
        }

        clusterManager.OnLeaderAnnouncement(request.LeaderId, request.LeaderAddress);
        return Task.FromResult(new Empty());
    }

    public override Task<NodeStatus> Ping(Empty request, ServerCallContext context)
    {
        var leader = clusterManager.Leader;
        return Task.FromResult(new NodeStatus
        {
            NodeId = configuration.NodeId,
            LeaderId = leader.LeaderId
        });
    }

    public override Task<ReplicaReply> ReplicateWorld(WorldReplica request, ServerCallContext context)
    {
        if (request.Snapshot is null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "A réplica não contém um estado do mundo."));
        }

        if (request.LeaderId != clusterManager.Leader.LeaderId ||
            request.LeaderId == configuration.NodeId)
        {
            // Um antigo líder pode ainda ter uma chamada em trânsito durante a eleição.
            // Se o remetente continua vivo e agindo como líder, há dois líderes:
            // o ClusterManager inicia uma eleição para sobrar só um.
            if (request.LeaderId != configuration.NodeId)
            {
                clusterManager.OnConflictingLeader(request.LeaderId);
            }

            return Task.FromResult(new ReplicaReply
            {
                Status = ReplicaStatus.RejectedLeader,
                Revision = world.CreateWorldSnapshot().Revision
            });
        }

        return Task.FromResult(world.ApplyReplica(request.Snapshot, allowInitialSync: true));
    }

    public override Task<WorldSnapshot> GetWorld(Empty request, ServerCallContext context) =>
        Task.FromResult(world.CreateWorldSnapshot());
}
