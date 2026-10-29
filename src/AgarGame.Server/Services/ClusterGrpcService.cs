using AgarGame.Contracts;
using Grpc.Core;

namespace AgarGame.Server.Services;

public sealed class ClusterGrpcService(
    NodeConfiguration configuration,
    ClusterManager clusterManager) : ClusterService.ClusterServiceBase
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
        if (configuration.Peers.All(peer => peer.NodeId != request.LeaderId) &&
            request.LeaderId != configuration.NodeId)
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
}
