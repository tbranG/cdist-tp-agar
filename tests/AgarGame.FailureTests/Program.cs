using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

// Testes dos cenários de falha. Cada cenário sobe seus próprios processos de
// servidor em portas livres, provoca uma falha (queda, retorno ou configuração
// errada) e confere eleição, estado do mundo e identidade dos jogadores.
//
// Execute na raiz do repositório, depois de compilar a solução:
//   dotnet run --project tests/AgarGame.FailureTests

var dotnet = Environment.GetEnvironmentVariable("TEST_DOTNET_PATH") ?? "dotnet";
var serverDll = Path.GetFullPath(Environment.GetEnvironmentVariable("TEST_SERVER_DLL") ??
    "src/AgarGame.Server/bin/Debug/net10.0/AgarGame.Server.dll");
if (!File.Exists(serverDll))
{
    Console.Error.WriteLine($"Compile o servidor antes do teste: {serverDll}");
    return 1;
}

var verbose = args.Contains("--verbose");
var scenarios = new (string Name, Func<Task> Run)[]
{
    ("Três nós: quedas sucessivas do líder preservam jogadores e posições", ThreeNodesSuccessiveFailures),
    ("Líder antigo volta, retoma a liderança e recupera o estado mais recente", OldLeaderReturns),
    ("Queda da reserva não interrompe o líder e a réplica é retomada no retorno", BackupFailsAndReturns),
    ("Perda total: ID antigo é recusado de forma explícita e um novo Join funciona", TotalLossIdentity),
    ("Anúncio recusado por configuração inconsistente não derruba o nó", InconsistentConfigurationKeepsNodeAlive),
    ("Líder pausado e retomado: os dois líderes convergem para um só", PausedLeaderConverges),
};

// `--only 2,6` executa apenas os cenários indicados (numerados a partir de 1).
var only = args.SkipWhile(arg => arg != "--only").Skip(1).FirstOrDefault()?
    .Split(',').Select(int.Parse).ToHashSet();
if (only is not null)
    scenarios = scenarios.Where((_, index) => only.Contains(index + 1)).ToArray();

var passed = 0;
foreach (var (name, run) in scenarios)
{
    var watch = Stopwatch.StartNew();
    try
    {
        await run();
        passed++;
        Console.WriteLine($"PASSOU | {name} ({watch.Elapsed.TotalSeconds:0.0} s)");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"FALHOU | {name} ({watch.Elapsed.TotalSeconds:0.0} s)");
        Console.WriteLine($"         {exception.Message}");
    }
}

Console.WriteLine(passed == scenarios.Length
    ? $"OK: {passed}/{scenarios.Length} cenários de falha."
    : $"FALHOU: {passed}/{scenarios.Length} cenários de falha passaram.");
return passed == scenarios.Length ? 0 : 1;

// ---------------------------------------------------------------------------
// Cenários
// ---------------------------------------------------------------------------

// Nós 1, 2 e 3. O líder 3 cai, o 2 assume; depois o 2 cai e o 1 assume.
// O jogador deve continuar existindo, com a posição do último movimento.
async Task ThreeNodesSuccessiveFailures()
{
    using var cluster = Cluster.Create(dotnet, serverDll, verbose, 3);
    var (n1, n2, n3) = (cluster[1], cluster[2], cluster[3]);
    cluster.StartAll();

    await UntilLeader(n3, n1, n2, n3);
    var player = await Join(n3, "Tres");
    await Move(n3, player, dx: 35);
    await UntilReplicated(n3, n1, n2);

    n3.Kill();
    await UntilLeader(n2, n1, n2);
    await Rejoin(n2, player, "Tres");
    await Move(n2, player, dx: 35);
    await UntilReplicated(n2, n1);
    var beforeSecondFailure = PlayerIn(await World(n2), player);

    n2.Kill();
    await UntilLeader(n1, n1);
    await Rejoin(n1, player, "Tres");
    var after = PlayerIn(await World(n1), player);
    Check(after.X == beforeSecondFailure.X && after.Y == beforeSecondFailure.Y &&
          after.Mass == beforeSecondFailure.Mass,
        "posição e massa do jogador após duas trocas de líder");
    await Move(n1, player, dx: 35);
}

// Nós 1 e 2. O líder 2 cai, o 1 assume e o jogador se move no nó 1.
// Ao voltar, o nó 2 (maior ID) deve retomar a liderança SEM perder o movimento
// feito enquanto estava fora: ele recupera o mundo do nó 1 antes de se anunciar.
async Task OldLeaderReturns()
{
    using var cluster = Cluster.Create(dotnet, serverDll, verbose, 2);
    var (n1, n2) = (cluster[1], cluster[2]);
    cluster.StartAll();

    await UntilLeader(n2, n1, n2);
    var player = await Join(n2, "Volta");
    await UntilReplicated(n2, n1);

    n2.Kill();
    await UntilLeader(n1, n1);
    await Rejoin(n1, player, "Volta");
    await Move(n1, player, dx: 35);
    await Move(n1, player, dy: 35);
    var whileAway = await World(n1);
    var expected = PlayerIn(whileAway, player);

    n2.Start();
    await UntilLeader(n2, n1, n2);
    var recovered = await World(n2);
    Check(recovered.Revision >= whileAway.Revision,
        $"revisão recuperada pelo nó 2 ({recovered.Revision}) >= revisão do nó 1 ({whileAway.Revision})");
    var actual = PlayerIn(recovered, player);
    Check(actual.X == expected.X && actual.Y == expected.Y,
        "movimentos feitos no nó 1 preservados após o retorno do nó 2");

    await Rejoin(n2, player, "Volta");
    var oldLeader = await Game(n1).JoinAsync(new JoinRequest { PlayerName = "Volta", PlayerId = player },
        deadline: Deadline());
    Check(!oldLeader.Accepted, "nó 1 deixa de aceitar Join depois que o nó 2 retoma a liderança");
}

// Nós 1 e 2. A reserva (nó 1) cai: o líder deve continuar aceitando Join/Move.
// Quando a reserva volta vazia, ela deve receber o mundo atual do líder.
async Task BackupFailsAndReturns()
{
    using var cluster = Cluster.Create(dotnet, serverDll, verbose, 2);
    var (n1, n2) = (cluster[1], cluster[2]);
    cluster.StartAll();

    await UntilLeader(n2, n1, n2);
    var first = await Join(n2, "Antes");
    await UntilReplicated(n2, n1);

    n1.Kill();
    var second = await Join(n2, "Durante");
    await Move(n2, first, dx: 35);
    await Until(() => Task.FromResult(n2.LogContains("replicar revis")),
        "líder registra que não conseguiu replicar para a reserva");

    n1.Start();
    await UntilLeader(n2, n1, n2);
    await UntilReplicated(n2, n1);
    var backupWorld = await World(n1);
    Check(backupWorld.Players.Any(p => p.Id == first) && backupWorld.Players.Any(p => p.Id == second),
        "reserva recebeu jogadores que entraram enquanto ela estava fora");
    await Until(() => Task.FromResult(n2.LogContains("restabelecida")),
        "líder registra que a replicação foi restabelecida");
}

// Nós 1 e 2 caem juntos e voltam vazios. Um cliente que tenta reconectar com o
// ID antigo deve receber uma recusa explícita (identity_lost) para poder entrar
// de novo, em vez de repetir a mesma tentativa para sempre.
async Task TotalLossIdentity()
{
    using var cluster = Cluster.Create(dotnet, serverDll, verbose, 2);
    var (n1, n2) = (cluster[1], cluster[2]);
    cluster.StartAll();

    await UntilLeader(n2, n1, n2);
    var player = await Join(n2, "Perdido");

    n1.Kill();
    n2.Kill();
    cluster.StartAll();
    await UntilLeader(n2, n1, n2);

    var reply = await Game(n2).JoinAsync(new JoinRequest { PlayerName = "Perdido", PlayerId = player },
        deadline: Deadline());
    Check(!reply.Accepted, "ID antigo não é aceito depois da perda total");
    Check(reply.IdentityLost, "resposta sinaliza identity_lost para o cliente entrar de novo");

    var fresh = await Join(n2, "Perdido");
    Check(fresh != player, "novo Join gera outro ID");
}

// O nó 1 conhece o nó 2 por 127.0.0.1, mas o nó 2 se anuncia como localhost.
// O nó 1 recusa o anúncio com InvalidArgument. Esse erro não pode encerrar o
// processo do nó 2: ele deve registrar o problema e continuar no ar.
async Task InconsistentConfigurationKeepsNodeAlive()
{
    var port1 = FreePort();
    var port2 = FreePort(port1);
    using var n1 = new Node(dotnet, serverDll, verbose, 1, port1, $"2=http://127.0.0.1:{port2}");
    using var n2 = new Node(dotnet, serverDll, verbose, 2, port2, $"1=http://localhost:{port1}");
    n1.Start();
    n2.Start();

    await Until(() => Task.FromResult(n2.LogContains("InvalidArgument") || n2.HasExited),
        "nó 2 tenta se anunciar e recebe a recusa");
    await Task.Delay(TimeSpan.FromSeconds(4));
    Check(!n2.HasExited, "processo do nó 2 continua em execução após o anúncio recusado");
    var status = await Game(n2).GetStatusAsync(new StatusRequest(), deadline: Deadline());
    Check(status.NodeId == 2, "nó 2 continua respondendo a GetStatus");
}

// O líder (nó 2) fica congelado por alguns segundos, como num travamento ou numa
// rede que parou de entregar pacotes. O nó 1 não recebe resposta ao Ping e
// assume: é um falso positivo do detector de falhas, que não distingue um nó
// lento de um nó morto. Quando o nó 2 é retomado, ele ainda se considera líder.
// Os dois precisam perceber o conflito e eleger um único líder (o de maior ID),
// sem perder o movimento feito no nó 1 durante a pausa.
async Task PausedLeaderConverges()
{
    using var cluster = Cluster.Create(dotnet, serverDll, verbose, 2);
    var (n1, n2) = (cluster[1], cluster[2]);
    cluster.StartAll();

    await UntilLeader(n2, n1, n2);
    var player = await Join(n2, "Pausa");
    await UntilReplicated(n2, n1);

    n2.Suspend();
    try
    {
        await Until(async () => (await Game(n1).GetStatusAsync(new StatusRequest(), deadline: Deadline())).IsLeader,
            "nó 1 assume durante a pausa do nó 2");
        await Rejoin(n1, player, "Pausa");
        var beforeMoves = await World(n1);
        var current = PlayerIn(beforeMoves, player);
        using var channel = GrpcChannel.ForAddress(n1.Address);
        var client = new GameService.GameServiceClient(channel);
        var request = new MoveRequest
        {
            PlayerId = player,
            TargetX = current.X + (current.X < 500 ? 80 : -80),
            TargetY = current.Y
        };
        const int moveCount = 6;
        var moveDeadline = DateTime.UtcNow.AddSeconds(2); // Mesmo prazo do cliente gráfico.
        var replies = await Task.WhenAll(Enumerable.Range(0, moveCount)
            .Select(_ => client.MoveAsync(request, deadline: moveDeadline).ResponseAsync));
        Check(replies.All(reply => reply.Accepted), "movimentos aceitos enquanto a reserva está pausada");
        var afterMoves = await World(n1);
        Check(afterMoves.Revision == beforeMoves.Revision + moveCount &&
              PlayerIn(afterMoves, player).X != current.X,
            "movimentos aplicados à partida enquanto a reserva está pausada");
    }
    finally
    {
        n2.Resume();
    }
    var duringPause = PlayerIn(await World(n1), player);

    await UntilLeader(n2, n1, n2);
    await Task.Delay(TimeSpan.FromSeconds(2));
    var status1 = await Game(n1).GetStatusAsync(new StatusRequest(), deadline: Deadline());
    var status2 = await Game(n2).GetStatusAsync(new StatusRequest(), deadline: Deadline());
    Check(!status1.IsLeader && status1.LeaderId == 2 && status2.IsLeader,
        "um único líder (nó 2) permanece depois da convergência");
    var converged = PlayerIn(await World(n2), player);
    Check(converged.X == duringPause.X && converged.Y == duringPause.Y,
        "movimento feito no nó 1 durante a pausa preservado no nó 2");
}

// ---------------------------------------------------------------------------
// Auxiliares
// ---------------------------------------------------------------------------

static DateTime Deadline() => DateTime.UtcNow.AddSeconds(3);

static GameService.GameServiceClient Game(Node node) =>
    new(GrpcChannel.ForAddress(node.Address));

static ClusterService.ClusterServiceClient ClusterClient(Node node) =>
    new(GrpcChannel.ForAddress(node.Address));

static async Task<WorldSnapshot> World(Node node) =>
    await ClusterClient(node).GetWorldAsync(new Empty(), deadline: Deadline());

static Player PlayerIn(WorldSnapshot world, string playerId) =>
    world.Players.SingleOrDefault(p => p.Id == playerId) ??
    throw new Exception($"Falhou: jogador {playerId[..8]} não está no mundo (revisão {world.Revision}).");

static async Task<string> Join(Node leader, string name)
{
    var reply = await Game(leader).JoinAsync(new JoinRequest { PlayerName = name }, deadline: Deadline());
    Check(reply.Accepted && !string.IsNullOrEmpty(reply.PlayerId), $"Join de {name} no nó {leader.Id}: {reply.Message}");
    return reply.PlayerId;
}

static async Task Rejoin(Node leader, string playerId, string name)
{
    var reply = await Game(leader).JoinAsync(new JoinRequest { PlayerName = name, PlayerId = playerId },
        deadline: Deadline());
    Check(reply.Accepted && reply.PlayerId == playerId,
        $"reconexão de {name} com o mesmo ID no nó {leader.Id}: {reply.Message}");
}

static async Task Move(Node leader, string playerId, float dx = 0, float dy = 0)
{
    var current = PlayerIn(await World(leader), playerId);
    var reply = await Game(leader).MoveAsync(new MoveRequest
    {
        PlayerId = playerId, TargetX = current.X + dx, TargetY = current.Y + dy
    }, deadline: Deadline());
    Check(reply.Accepted, $"Move no nó {leader.Id}: {reply.Message}");
}

// Espera até que `expected` seja líder e todos os `observers` concordem.
static Task UntilLeader(Node expected, params Node[] observers) => Until(async () =>
{
    foreach (var node in observers)
    {
        var status = await Game(node).GetStatusAsync(new StatusRequest(), deadline: Deadline());
        if (status.LeaderId != expected.Id) return false;
    }
    var own = await Game(expected).GetStatusAsync(new StatusRequest(), deadline: Deadline());
    return own.IsLeader;
}, $"todos os nós reconhecem o nó {expected.Id} como líder");

// Espera até que as reservas tenham o mesmo mundo que o líder.
static Task UntilReplicated(Node leader, params Node[] backups) => Until(async () =>
{
    var expected = await World(leader);
    foreach (var backup in backups)
    {
        if (!(await World(backup)).Equals(expected)) return false;
    }
    return true;
}, $"réplicas iguais ao mundo do líder {leader.Id}");

static async Task Until(Func<Task<bool>> condition, string description, int seconds = 25)
{
    var until = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < until)
    {
        try { if (await condition()) return; }
        catch (RpcException) { }
        await Task.Delay(200);
    }
    throw new TimeoutException($"Tempo esgotado: {description}.");
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception($"Falhou: {description}.");
}

static int FreePort(params int[] avoid)
{
    while (true)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        if (!avoid.Contains(port)) return port;
    }
}

// Um processo de servidor que pode ser derrubado e reiniciado com a mesma
// configuração (mesmo ID, porta e pares), como um operador faria no terminal.
sealed class Node(string dotnet, string serverDll, bool verbose, int id, int port, string peers) : IDisposable
{
    private readonly ConcurrentQueue<string> _log = new();
    private Process? _process;

    public int Id => id;
    public string Address => $"http://localhost:{port}";
    public bool HasExited => _process is null || _process.HasExited;

    public bool LogContains(string text) => _log.Any(line => line.Contains(text, StringComparison.Ordinal));

    public void Start()
    {
        if (!HasExited) throw new InvalidOperationException($"Nó {id} já está em execução.");
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var part in new[] { serverDll, "--id", id.ToString(), "--port", port.ToString(), "--peers", peers })
            start.ArgumentList.Add(part);
        start.Environment["Logging__LogLevel__Microsoft"] = "Warning";
        var process = Process.Start(start) ?? throw new InvalidOperationException("Falha ao iniciar servidor.");
        process.OutputDataReceived += (_, e) => Record(e.Data);
        process.ErrorDataReceived += (_, e) => Record(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
    }

    public void Kill()
    {
        if (_process is null || _process.HasExited) return;
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
    }

    // Congela todas as threads do processo (Windows). O nó continua com as
    // portas abertas, mas não responde: para os outros, parece uma falha.
    public void Suspend()
    {
        if (_process is null || NtSuspendProcess(_process.Handle) != 0)
            throw new InvalidOperationException($"Não foi possível pausar o nó {id}.");
    }

    public void Resume()
    {
        if (_process is null || NtResumeProcess(_process.Handle) != 0)
            throw new InvalidOperationException($"Não foi possível retomar o nó {id}.");
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    public void Dispose()
    {
        Kill();
        _process?.Dispose();
    }

    private void Record(string? line)
    {
        if (line is null) return;
        _log.Enqueue(line);
        if (verbose) Console.WriteLine($"    [nó {id}] {line}");
    }
}

// Conjunto de nós em que todos conhecem todos (malha completa de pares).
sealed class Cluster : IDisposable
{
    private readonly Dictionary<int, Node> _nodes;
    private Cluster(Dictionary<int, Node> nodes) => _nodes = nodes;

    public Node this[int id] => _nodes[id];

    public static Cluster Create(string dotnet, string serverDll, bool verbose, int size)
    {
        var ports = new List<int>();
        for (var i = 0; i < size; i++) ports.Add(FreePort([.. ports]));
        var nodes = new Dictionary<int, Node>();
        for (var id = 1; id <= size; id++)
        {
            var peers = string.Join(',', Enumerable.Range(1, size)
                .Where(other => other != id)
                .Select(other => $"{other}=http://localhost:{ports[other - 1]}"));
            nodes[id] = new Node(dotnet, serverDll, verbose, id, ports[id - 1], peers);
        }
        return new Cluster(nodes);
    }

    public void StartAll()
    {
        foreach (var node in _nodes.Values) node.Start();
    }

    public void Dispose()
    {
        foreach (var node in _nodes.Values) node.Dispose();
    }

    private static int FreePort(int[] avoid)
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (!avoid.Contains(port)) return port;
        }
    }
}
