using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

namespace AgarGame.Server;

public sealed class ClusterManager : BackgroundService
{
    private readonly NodeConfiguration _configuration;
    private readonly ILogger<ClusterManager> _logger;
    private readonly GameWorld _world;
    private readonly SemaphoreSlim _electionLock = new(1, 1);
    private readonly object _stateLock = new();
    private int _leaderId = -1;
    private string _leaderAddress = string.Empty;

    public ClusterManager(NodeConfiguration configuration, ILogger<ClusterManager> logger, GameWorld world)
    {
        _configuration = configuration;
        _logger = logger;
        _world = world;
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

    /// <summary>
    /// Esse método é executado em segundo plano e gerencia o processo de eleição do líder no cluster. 
    /// Ele verifica periodicamente se o líder atual está ativo e, caso contrário, inicia uma nova eleição.
    /// </summary>
    /// <param name="stoppingToken">O token de cancelamento.</param>
    /// <remarks>Esse método é herdado de BackgroundService, e é chamado automaticamente no momento da criação do serviço.</remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        await StartElectionAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

            var leader = Leader;
            if (leader.LeaderId < 0)
            {
                await StartElectionAsync(stoppingToken);
                continue;
            }

            if (leader.LeaderId == _configuration.NodeId)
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

    /// <summary>
    /// Notifica o peer que será iniciado uma eleição. Prossegue apenas se o peer tiver um Id maior que o Id do nó atual.
    /// </summary>
    /// <param name="candidateId">O ID do candidato.</param>
    /// <remarks>Este método é invocado por meio de RPC. Não chamar diretamente.</remarks>
    public void OnElectionRequest(int candidateId)
    {
        if (_configuration.NodeId > candidateId)
        {
            _ = Task.Run(() => StartElectionAsync(CancellationToken.None));
        }
    }

    /// <summary>
    /// Atualiza o líder conhecido do cluster manager. 
    /// Um líder de ID menor é válido após a queda do líder anterior.
    /// </summary>
    /// <param name="leaderId">Id do novo líder</param>
    /// <param name="address">Endereço do novo líder</param>
    /// <remarks>Este método é invocado tanto por meio de RPC, quanto localmente.</remarks>
    public void OnLeaderAnnouncement(int leaderId, string address)
    {
        if (leaderId < _configuration.NodeId)
        {
            _ = Task.Run(() => StartElectionAsync(CancellationToken.None));
            return;
        }

        lock (_stateLock)
        {
            _leaderId = leaderId;
            _leaderAddress = address;
        }

        _logger.LogInformation("Líder conhecido: nó {LeaderId} em {Address}", leaderId, address);
    }

    /// <summary>
    /// O nó inicia uma eleição para se tornar o líder do cluster. 
    /// Ele envia solicitações de eleição para todos os peers com IDs maiores e aguarda suas respostas.
    /// </summary>
    /// <param name="cancellationToken">O token de cancelamento.</param>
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
                        cancellationToken: cancellationToken
                    );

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
                _logger.LogInformation("Nó {NodeId} aguardando anúncio de um nó superior", _configuration.NodeId);
                return;
            }

            await RecoverLatestWorldAsync(cancellationToken);
            OnLeaderAnnouncement(_configuration.NodeId, _configuration.Address);
            await AnnounceLeaderAsync(cancellationToken);
        }
        finally
        {
            _electionLock.Release();
        }
    }

    private async Task RecoverLatestWorldAsync(CancellationToken cancellationToken)
    {
        foreach (var peer in _configuration.Peers)
        {
            try
            {
                using var channel = GrpcChannel.ForAddress(peer.Address);
                var client = new ClusterService.ClusterServiceClient(channel);
                var snapshot = await client.GetWorldAsync(new Empty(),
                    deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: cancellationToken);
                _world.ApplyReplica(snapshot);
            }
            catch (RpcException exception) when (
                exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                _logger.LogDebug("Nó {PeerId} indisponível durante recuperação", peer.NodeId);
            }
        }
    }

    /// <summary>
    /// Notifica os peers, informando que este nó se tornou o líder do cluster.
    /// </summary>
    /// <param name="cancellationToken">O token de cancelamento.</param>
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
                    cancellationToken: cancellationToken
                );
            }
            catch (RpcException exception) when (
                exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                _logger.LogDebug("Não foi possível anunciar ao nó {PeerId}", peer.NodeId);
            }
        }
    }

    /// <summary>
    /// Realiza um Ping no nó especificado para verificar se ele está vivo. Retorna true se o nó respondeu, false caso contrário.
    /// </summary>
    /// <param name="peer">O nó a ser verificado.</param>
    /// <param name="cancellationToken">O token de cancelamento.</param>
    /// <returns>True se o nó estiver ativo.</returns>
    /// <remarks>Se o servidor não resopnder em um tempo limite, uma exceção será lançada indicando indisponibilidade
    /// ou tempo limite excedido.</remarks>
    private static async Task<bool> IsPeerAliveAsync(PeerNode peer, CancellationToken cancellationToken)
    {
        try
        {
            using var channel = GrpcChannel.ForAddress(peer.Address);
            var client = new ClusterService.ClusterServiceClient(channel);
            await client.PingAsync(
                new Empty(),
                deadline: DateTime.UtcNow.AddSeconds(2),
                cancellationToken: cancellationToken
            );

            return true;
        }
        catch (RpcException exception) when (
            exception.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            return false;
        }
    }
}
