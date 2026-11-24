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
    private long _lastConflictElection; // 0 = nenhuma eleição por conflito ainda
    private static readonly TimeSpan ConflictElectionInterval = TimeSpan.FromSeconds(3);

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
        await RunSafelyAsync(() => StartElectionAsync(stoppingToken), "eleição inicial", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            await RunSafelyAsync(() => CheckLeaderAsync(stoppingToken), "verificação do líder", stoppingToken);
        }
    }

    /// <summary>
    /// Detector de falhas: um nó que não é líder faz Ping no líder conhecido.
    /// Sem resposta dentro do prazo, o líder é considerado falho e começa uma eleição.
    /// </summary>
    private async Task CheckLeaderAsync(CancellationToken stoppingToken)
    {
        var leader = Leader;
        if (leader.LeaderId < 0)
        {
            await StartElectionAsync(stoppingToken);
            return;
        }

        if (leader.LeaderId == _configuration.NodeId)
        {
            return;
        }

        var leaderPeer = _configuration.Peers.FirstOrDefault(peer => peer.NodeId == leader.LeaderId);
        if (leaderPeer is null || !await IsPeerAliveAsync(leaderPeer, stoppingToken))
        {
            _logger.LogWarning("Leader {LeaderId} não respondeu; iniciando eleição", leader.LeaderId);
            await StartElectionAsync(stoppingToken);
        }
    }

    /// <summary>
    /// Executa uma etapa do laço de eleição sem deixar que um erro inesperado
    /// encerre o serviço. Por padrão, o .NET encerra o processo inteiro quando um
    /// BackgroundService lança exceção; aqui o erro é registrado e a próxima
    /// verificação (3 s depois) tenta de novo.
    /// </summary>
    private async Task RunSafelyAsync(Func<Task> step, string description, CancellationToken stoppingToken)
    {
        try
        {
            await step();
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(exception, "Erro inesperado na {Step}; nova tentativa na próxima verificação", description);
        }
    }

    /// <summary>
    /// Inicia uma eleição fora da chamada RPC que a provocou, registrando
    /// qualquer erro em vez de deixá-lo sem observação.
    /// </summary>
    private void StartElectionInBackground() =>
        _ = Task.Run(() => RunSafelyAsync(
            () => StartElectionAsync(CancellationToken.None), "eleição disparada por outro nó", CancellationToken.None));

    /// <summary>
    /// Notifica o peer que será iniciado uma eleição. Prossegue apenas se o peer tiver um Id maior que o Id do nó atual.
    /// </summary>
    /// <param name="candidateId">O ID do candidato.</param>
    /// <remarks>Este método é invocado por meio de RPC. Não chamar diretamente.</remarks>
    public void OnElectionRequest(int candidateId)
    {
        if (_configuration.NodeId > candidateId)
        {
            StartElectionInBackground();
        }
    }

    /// <summary>
    /// Chamado quando chega uma réplica de um par que age como líder, mas não é o
    /// líder que este nó conhece. Isso acontece depois de um falso positivo do
    /// detector de falhas (líder pausado ou rede interrompida e restabelecida):
    /// os dois lados se elegeram e nenhum faz Ping no outro, porque líderes não
    /// verificam ninguém. Uma nova eleição Bully resolve o conflito: o nó de maior
    /// ID vence, recupera a revisão mais nova e se anuncia ao outro.
    /// </summary>
    /// <param name="senderId">ID do nó que enviou a réplica como líder.</param>
    /// <remarks>
    /// Remetentes fora da configuração são ignorados. Enquanto este nó ainda não
    /// conhece nenhum líder (início), o próprio laço de eleição resolve. As
    /// eleições por conflito são limitadas a uma a cada 3 s, porque as réplicas
    /// chegam a cada 250 ms.
    /// </remarks>
    public void OnConflictingLeader(int senderId)
    {
        if (_configuration.Peers.All(peer => peer.NodeId != senderId))
        {
            return;
        }

        var leader = Leader;
        if (leader.LeaderId < 0 || leader.LeaderId == senderId)
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastConflictElection);
        if ((last != 0 && now - last < (long)ConflictElectionInterval.TotalMilliseconds) ||
            Interlocked.CompareExchange(ref _lastConflictElection, now, last) != last)
        {
            return;
        }

        _logger.LogWarning(
            "Nó {SenderId} está agindo como líder, mas o líder conhecido é o nó {LeaderId}; iniciando eleição para resolver o conflito",
            senderId, leader.LeaderId);
        StartElectionInBackground();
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
            StartElectionInBackground();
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
                catch (RpcException exception) when (IsPeerFailure(exception, cancellationToken))
                {
                    // Qualquer falha de comunicação conta como "não respondeu" no Bully.
                    _logger.LogDebug("Nó {PeerId} indisponível durante eleição ({Status})",
                        peer.NodeId, exception.StatusCode);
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
            catch (RpcException exception) when (IsPeerFailure(exception, cancellationToken))
            {
                _logger.LogDebug("Nó {PeerId} indisponível durante recuperação ({Status})",
                    peer.NodeId, exception.StatusCode);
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
            catch (RpcException exception) when (IsPeerFailure(exception, cancellationToken))
            {
                // Ex.: InvalidArgument quando o endereço anunciado não é o que o par
                // tem na configuração (localhost x 127.0.0.1, IP errado em --advertise).
                _logger.LogWarning(
                    "Nó {PeerId} recusou o anúncio de líder ({Status}: {Detail}). Confira --peers e --advertise.",
                    peer.NodeId, exception.StatusCode, exception.Status.Detail);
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
        catch (RpcException exception) when (IsPeerFailure(exception, cancellationToken))
        {
            return false;
        }
    }

    /// <summary>
    /// Um erro de RPC causado pelo par (indisponível, prazo esgotado, conexão
    /// interrompida, recusa) e não pelo encerramento deste próprio nó.
    /// </summary>
    private static bool IsPeerFailure(RpcException exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested;
}
