using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

namespace AgarGame.Server;

public sealed class ClusterManager : BackgroundService
{
    private readonly NodeConfiguration _configuration;
    private readonly ILogger<ClusterManager> _logger;
    private readonly SemaphoreSlim _electionLock = new(1, 1);
    private readonly object _stateLock = new();
    private int _leaderId = -1;
    private string _leaderAddress = string.Empty;

    public ClusterManager(NodeConfiguration configuration, ILogger<ClusterManager> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsLeader
    {
        get
        {
            lock (_stateLock)
            {
                return _leaderId == _configuration.NodeId;
            }
        }
    }

    public (int LeaderId, string LeaderAddress) Leader
    {
        get
        {
            lock (_stateLock)
            {
                return (_leaderId, _leaderAddress);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        await StartElectionAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

            var leader = Leader;
            if (leader.LeaderId < 0 || leader.LeaderId == _configuration.NodeId)
            {
                continue;
            }

            var leaderPeer = _configuration.Peers.FirstOrDefault(peer => peer.NodeId == leader.LeaderId);
            if (leaderPeer is null || !await IsPeerAliveAsync(leaderPeer, stoppingToken))
            {
                _logger.LogWarning("Leader {LeaderId} não respondeu; iniciando eleição", leader.LeaderId);
                await StartElectionAsync(stoppingToken);
            }
        }
    }

    public void OnElectionRequest(int candidateId)
    {
        if (_configuration.NodeId > candidateId)
        {
            _ = Task.Run(() => StartElectionAsync(CancellationToken.None));
        }
    }

    public void OnLeaderAnnouncement(int leaderId, string address)
    {
        lock (_stateLock)
        {
            if (leaderId < _leaderId)
            {
                return;
            }

            _leaderId = leaderId;
            _leaderAddress = address;
        }

        _logger.LogInformation("Líder conhecido: nó {LeaderId} em {Address}", leaderId, address);
    }

    public async Task StartElectionAsync(CancellationToken cancellationToken)
    {
        await _electionLock.WaitAsync(cancellationToken);
        try
        {
            var higherPeers = _configuration.Peers
                .Where(peer => peer.NodeId > _configuration.NodeId)
                .ToArray();

            var higherNodeResponded = false;
            foreach (var peer in higherPeers)
            {
                try
                {
                    using var channel = GrpcChannel.ForAddress(peer.Address);
                    var client = new ClusterService.ClusterServiceClient(channel);
                    var reply = await client.ElectionAsync(
                        new ElectionRequest { NodeId = _configuration.NodeId },
                        deadline: DateTime.UtcNow.AddSeconds(2),
                        cancellationToken: cancellationToken);
                    higherNodeResponded |= reply.Alive;
                }
                catch (RpcException exception) when (
                    exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
                {
                    _logger.LogDebug("Nó {PeerId} indisponível durante eleição", peer.NodeId);
                }
            }

            if (higherNodeResponded)
            {
                _logger.LogInformation("Nó {NodeId} aguardando anúncio de um nó superior",
                    _configuration.NodeId);
                return;
            }

            OnLeaderAnnouncement(_configuration.NodeId, _configuration.Address);
            await AnnounceLeaderAsync(cancellationToken);
        }
        finally
        {
            _electionLock.Release();
        }
    }

    private async Task AnnounceLeaderAsync(CancellationToken cancellationToken)
    {
        foreach (var peer in _configuration.Peers)
        {
            try
            {
                using var channel = GrpcChannel.ForAddress(peer.Address);
                var client = new ClusterService.ClusterServiceClient(channel);
                await client.DeclareLeaderAsync(
                    new LeaderAnnouncement
                    {
                        LeaderId = _configuration.NodeId,
                        LeaderAddress = _configuration.Address
                    },
                    deadline: DateTime.UtcNow.AddSeconds(2),
                    cancellationToken: cancellationToken);
            }
            catch (RpcException exception) when (
                exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                _logger.LogDebug("Não foi possível anunciar ao nó {PeerId}", peer.NodeId);
            }
        }
    }

    private static async Task<bool> IsPeerAliveAsync(
        PeerNode peer, CancellationToken cancellationToken)
    {
        try
        {
            using var channel = GrpcChannel.ForAddress(peer.Address);
            var client = new ClusterService.ClusterServiceClient(channel);
            await client.PingAsync(
                new Empty(),
                deadline: DateTime.UtcNow.AddSeconds(2),
                cancellationToken: cancellationToken);
            return true;
        }
        catch (RpcException exception) when (
            exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            return false;
        }
    }
}
