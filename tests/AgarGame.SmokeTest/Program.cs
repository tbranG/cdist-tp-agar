using AgarGame.Contracts;
using Grpc.Net.Client;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

var dotnet = Environment.GetEnvironmentVariable("TEST_DOTNET_PATH") ?? "dotnet";
var serverDll = Path.GetFullPath(Environment.GetEnvironmentVariable("TEST_SERVER_DLL") ??
    "src/AgarGame.Server/bin/Debug/net10.0/AgarGame.Server.dll");
if (!File.Exists(serverDll)) throw new FileNotFoundException("Compile o servidor antes do teste.", serverDll);

var port1 = FreePort();
var port2 = FreePort();
while (port2 == port1) port2 = FreePort();
var address1 = $"http://localhost:{port1}";
var address2 = $"http://localhost:{port2}";
using var node1 = StartNode(1, port1, $"2={address2}");
using var node2 = StartNode(2, port2, $"1={address1}");
try
{
    using var channel1 = GrpcChannel.ForAddress(address1);
    using var channel2 = GrpcChannel.ForAddress(address2);
    var client1 = new GameService.GameServiceClient(channel1);
    var client2 = new GameService.GameServiceClient(channel2);
    var cluster1 = new ClusterService.ClusterServiceClient(channel1);
    var cluster2 = new ClusterService.ClusterServiceClient(channel2);

    await UntilAsync(async () => (await client1.GetStatusAsync(new StatusRequest(),
        deadline: DateTime.UtcNow.AddSeconds(2))).LeaderId == 2, "eleição inicial");

    await UntilAsync(async () =>
    {
        var leaderWorld = await cluster2.GetWorldAsync(new Empty());
        var replicaWorld = await cluster1.GetWorldAsync(new Empty());
        return leaderWorld.Revision == 0 && replicaWorld.Equals(leaderWorld);
    }, "sincronização inicial antes da entrada de jogadores");

    var joined = await client2.JoinAsync(new JoinRequest { PlayerName = "Teste" });
    Check(joined.Accepted && !string.IsNullOrEmpty(joined.PlayerId), "Join no líder");
    var second = await client2.JoinAsync(new JoinRequest { PlayerName = "Outro" });
    Check(second.Accepted && second.PlayerId != joined.PlayerId, "segundo jogador");
    var original = await cluster1.GetWorldAsync(new Empty());
    await UntilAsync(async () => (await cluster1.GetWorldAsync(new Empty())).Players
        .Any(player => player.Id == joined.PlayerId), "replicação do jogador");

    var player = (await cluster1.GetWorldAsync(new Empty())).Players
        .Single(player => player.Id == joined.PlayerId);
    var movement = await client2.MoveAsync(new MoveRequest
    {
        PlayerId = joined.PlayerId, TargetX = player.X + 35, TargetY = player.Y
    });
    Check(movement.Accepted, "Move no líder");
    await UntilAsync(async () => (await cluster1.GetWorldAsync(new Empty())).Revision > original.Revision,
        "replicação do movimento");
    var replicated = await cluster1.GetWorldAsync(new Empty());

    var duplicateReply = await cluster1.ReplicateWorldAsync(
        new WorldReplica { LeaderId = 2, Snapshot = replicated });
    Check(!duplicateReply.Applied && duplicateReply.Status == ReplicaStatus.AlreadyCurrent &&
        duplicateReply.Revision == replicated.Revision, "confirmação de cópia repetida por gRPC");
    var older = replicated.Clone();
    older.Revision--;
    var olderReply = await cluster1.ReplicateWorldAsync(
        new WorldReplica { LeaderId = 2, Snapshot = older });
    Check(!olderReply.Applied && olderReply.Status == ReplicaStatus.Stale &&
        olderReply.Revision == replicated.Revision, "confirmação de cópia antiga por gRPC");

    node2.Kill(entireProcessTree: true);
    await node2.WaitForExitAsync();
    await UntilAsync(async () => (await client1.GetStatusAsync(new StatusRequest(),
        deadline: DateTime.UtcNow.AddSeconds(2))).IsLeader, "eleição após queda");

    var stale = replicated.Clone();
    stale.Revision += 1000;
    var staleReply = await cluster1.ReplicateWorldAsync(
        new WorldReplica { LeaderId = 2, Snapshot = stale });
    Check(!staleReply.Applied && staleReply.Status == ReplicaStatus.RejectedLeader,
        "réplica do líder antigo recusada");
    Check((await cluster1.GetWorldAsync(new Empty())).Revision == replicated.Revision,
        "réplica do líder antigo ignorada");

    var resumed = await client1.JoinAsync(new JoinRequest
    {
        PlayerName = "Teste", PlayerId = joined.PlayerId
    });
    Check(resumed.Accepted && resumed.PlayerId == joined.PlayerId, "identidade preservada");
    var secondResumed = await client1.JoinAsync(new JoinRequest
    {
        PlayerName = "Outro", PlayerId = second.PlayerId
    });
    Check(secondResumed.Accepted && secondResumed.PlayerId == second.PlayerId,
        "identidade do segundo jogador preservada");
    using var watch = client1.WatchWorld(new WatchRequest(), deadline: DateTime.UtcNow.AddSeconds(3));
    Check(await watch.ResponseStream.MoveNext(CancellationToken.None), "stream após troca de líder");
    var after = watch.ResponseStream.Current;
    var beforePlayer = replicated.Players.Single(p => p.Id == joined.PlayerId);
    var afterPlayer = after.Players.Single(p => p.Id == joined.PlayerId);
    Check(afterPlayer.X == beforePlayer.X && afterPlayer.Y == beforePlayer.Y &&
        afterPlayer.Mass == beforePlayer.Mass, "posição e massa preservadas");
    Check(after.Pellets.Select(p => p.Id).Order().SequenceEqual(
        replicated.Pellets.Select(p => p.Id).Order()), "bolinhas preservadas");
    Check((await client1.MoveAsync(new MoveRequest
    {
        PlayerId = joined.PlayerId, TargetX = afterPlayer.X + 35, TargetY = afterPlayer.Y
    })).Accepted, "movimento após troca de líder");
    Console.WriteLine("OK: RPC, réplica, eleição e continuidade do jogador.");
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Teste falhou: {exception.Message}");
    Environment.ExitCode = 1;
}
finally
{
    if (!node1.HasExited) node1.Kill(entireProcessTree: true);
    if (!node2.HasExited) node2.Kill(entireProcessTree: true);
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

Process StartNode(int id, int port, string peers)
{
    var start = new ProcessStartInfo(dotnet)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };
    foreach (var part in new[] { serverDll, "--id", id.ToString(), "--port", port.ToString(), "--peers", peers })
        start.ArgumentList.Add(part);
    start.Environment["Logging__LogLevel__Microsoft"] = "Warning";
    var process = Process.Start(start) ?? throw new InvalidOperationException("Falha ao iniciar servidor.");
    process.OutputDataReceived += (_, eventArgs) =>
    {
        if (eventArgs.Data is not null) Console.WriteLine($"[nó {id}] {eventArgs.Data}");
    };
    process.ErrorDataReceived += (_, eventArgs) =>
    {
        if (eventArgs.Data is not null) Console.WriteLine($"[nó {id} erro] {eventArgs.Data}");
    };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    return process;
}

static async Task UntilAsync(Func<Task<bool>> condition, string description)
{
    var until = DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < until)
    {
        try { if (await condition()) return; }
        catch (Grpc.Core.RpcException) { }
        await Task.Delay(200);
    }
    throw new TimeoutException($"Tempo esgotado: {description}.");
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception($"Falhou: {description}.");
}
