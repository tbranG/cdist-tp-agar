using AgarGame.Contracts;
using AgarGame.Utils;

namespace AgarGame.Server;

public sealed class GameWorld
{
    private const float MapWidth = 1000;
    private const float MapHeight = 1000;
    private const int InitialPelletCount = 100;
    private readonly object _lock = new();
    private readonly Random _random = new();
    private readonly Dictionary<string, PlayerState> _players = new();
    private readonly List<PelletState> _pellets = new();
    private long _revision;
    private bool _hasAppliedReplica;

    public GameWorld()
    {
        for (var index = 0; index < InitialPelletCount; index++)
        {
            _pellets.Add(CreatePellet());
        }
    }

    /// <summary>
    /// Adciona um jogador ao mundo do jogo e retorna o ID único do jogador.
    /// </summary>
    /// <param name="name">Nome do jogador</param>
    /// <returns>ID único do jogador</returns>
    public string AddPlayer(string name)
    {
        lock (_lock)
        {
            var id = Guid.NewGuid().ToString("N");
            _players.Add(id, new PlayerState(
                id,
                name,
                (float)(_random.NextDouble() * MapWidth),
                (float)(_random.NextDouble() * MapHeight),
                10));
            _revision++;
            return id;
        }
    }

    public bool HasPlayer(string id, string name)
    {
        lock (_lock)
        {
            return _players.TryGetValue(id, out var player) && player.Name == name;
        }
    }

    /// <summary>
    /// Atualiza a posição do jogador no mundo do jogo, movendo-o em direção às coordenadas alvo fornecidas. 
    /// O movimento é limitado por uma distância máxima baseada na massa do jogador. 
    /// Se o jogador colidir com bolinhas ou outros jogadores, ele pode consumir esses elementos, aumentando sua massa.
    /// </summary>
    /// <param name="id">ID do jogador para movimentação</param>
    /// <param name="targetX">Coordenada X alvo</param>
    /// <param name="targetY">Coordenada Y alvo</param>
    /// <returns></returns>
    public bool MovePlayer(string id, float targetX, float targetY)
    {
        lock (_lock)
        {
            if (!_players.TryGetValue(id, out var player))
            {
                return false;
            }

            var clampedX = Math.Clamp(targetX, 0, MapWidth);
            var clampedY = Math.Clamp(targetY, 0, MapHeight);
            var deltaX = clampedX - player.X;
            var deltaY = clampedY - player.Y;
            var distance = MathF.Sqrt(deltaX * deltaX + deltaY * deltaY);
            var maxDistance = Math.Max(5, 50 / MathF.Sqrt(player.Mass));
            var scale = distance > maxDistance ? maxDistance / distance : 1;

            player.X += deltaX * scale;
            player.Y += deltaY * scale;
            ConsumePellets(player);
            ConsumePlayers(player);
            _revision++;
            return true;
        }
    }

    /// <summary>
    /// Cria e retorna uma snapshot (lembrança) do estado atual do mundo do jogo, incluindo todos os jogadores e bolinhas presentes.
    /// </summary>
    public WorldSnapshot CreateWorldSnapshot()
    {
        lock (_lock)
        {
            var snapshot = new WorldSnapshot { Revision = _revision };
            snapshot.Players.Add(_players.Values.Select(player => new Player
            {
                Id = player.Id,
                Name = player.Name,
                X = player.X,
                Y = player.Y,
                Mass = player.Mass
            }));
            snapshot.Pellets.Add(_pellets.Select(pellet => new Pellet
            {
                Id = pellet.Id,
                X = pellet.X,
                Y = pellet.Y
            }));
            return snapshot;
        }
    }

    /// <summary>
    /// Aplica revisões mais novas. A primeira revisão zero só pode substituir
    /// o mundo provisório quando recebida pelo serviço do líder conhecido.
    /// Consultas a outros candidatos durante a eleição mantêm a comparação estrita.
    /// </summary>
    public ReplicaReply ApplyReplica(WorldSnapshot snapshot, bool allowInitialSync = false)
    {
        lock (_lock)
        {
            if (snapshot.Revision < _revision)
            {
                return new ReplicaReply { Status = ReplicaStatus.Stale, Revision = _revision };
            }

            var initialSync = allowInitialSync && !_hasAppliedReplica &&
                _revision == 0 && snapshot.Revision == 0;
            if (snapshot.Revision == _revision && !initialSync)
            {
                return new ReplicaReply { Status = ReplicaStatus.AlreadyCurrent, Revision = _revision };
            }

            _players.Clear();
            foreach (var player in snapshot.Players)
            {
                _players.Add(player.Id, new PlayerState(
                    player.Id, player.Name, player.X, player.Y, player.Mass));
            }

            _pellets.Clear();
            _pellets.AddRange(snapshot.Pellets.Select(pellet =>
                new PelletState(pellet.Id, pellet.X, pellet.Y)));
            _revision = snapshot.Revision;
            _hasAppliedReplica = true;
            return new ReplicaReply
            {
                Applied = true,
                Status = ReplicaStatus.Applied,
                Revision = _revision
            };
        }
    }

    /// <summary>
    /// Verifica se o jogador colidiu com alguma bolinha e, em caso afirmativo, consome a bolinha, 
    /// aumentando a massa do jogador e substituindo a bolinha consumida por uma nova bolinha em uma posição aleatória.
    /// </summary>
    /// <param name="player">Jogador para verificação</param>
    private void ConsumePellets(PlayerState player)
    {
        var playerRadius = MathUtils.Radius(player.Mass);
        for (var index = _pellets.Count - 1; index >= 0; index--)
        {
            var pellet = _pellets[index];
            if (MathUtils.Distance(player.X, player.Y, pellet.X, pellet.Y) <= playerRadius + 3)
            {
                player.Mass += 1;
                _pellets[index] = CreatePellet();
            }
        }
    }

    /// <summary>
    /// Verifica se o jogador colidiu com outros jogadores e, em caso afirmativo, consome os jogadores menores, 
    /// aumentando a massa do jogador consumidor e removendo os jogadores consumidos do mundo do jogo.
    /// </summary>
    /// <param name="eater">Jogador que está tentando consumir outro</param>
    private void ConsumePlayers(PlayerState eater)
    {
        foreach (var victim in _players.Values.ToArray())
        {
            if (victim.Id == eater.Id || eater.Mass < victim.Mass * 1.25f)
            {
                continue;
            }

            if (MathUtils.Distance(eater.X, eater.Y, victim.X, victim.Y) <= MathUtils.Radius(eater.Mass))
            {
                eater.Mass += victim.Mass;
                _players.Remove(victim.Id);
            }
        }
    }

    private PelletState CreatePellet() => new(
        Guid.NewGuid().ToString("N"),
        (float)(_random.NextDouble() * MapWidth),
        (float)(_random.NextDouble() * MapHeight)
    );
}
