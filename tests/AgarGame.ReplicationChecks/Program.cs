using AgarGame.Contracts;
using AgarGame.Server;
using AgarGame.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

// Complementa as sete verificações originais, que permanecem inalteradas.
var passed = 0;
var source = new GameWorld();
var initial = source.CreateWorldSnapshot();
var backup = new GameWorld();
var provisional = backup.CreateWorldSnapshot();
var candidateReply = backup.ApplyReplica(initial);
Check(!candidateReply.Applied && backup.CreateWorldSnapshot().Equals(provisional),
    "Recuperação de candidatos não autoriza sobrescrita inicial na revisão zero");

using var cluster = Configure(backup);
var service = new ClusterGrpcService(Configuration(), cluster, backup);
var initialReply = await Send(service, initial);
Check(initialReply.Applied && initialReply.Status == ReplicaStatus.Applied &&
    initialReply.Revision == 0 && backup.CreateWorldSnapshot().Equals(initial),
    "Primeira cópia do líder é aplicada com status e revisão corretos");

var duplicate = await Send(service, initial);
Check(!duplicate.Applied && duplicate.Status == ReplicaStatus.AlreadyCurrent &&
    duplicate.Revision == 0 && backup.CreateWorldSnapshot().Equals(initial),
    "Repetição da revisão zero não reaplica o snapshot");

var conflicting = initial.Clone();
conflicting.Pellets.Clear();
var conflictReply = await Send(service, conflicting);
Check(!conflictReply.Applied && backup.CreateWorldSnapshot().Equals(initial),
    "A exceção inicial não permite outra sobrescrita da mesma revisão");

source.AddPlayer("Ana");
var newer = source.CreateWorldSnapshot();
newer.Revision = 5;
var newerReply = await Send(service, newer);
Check(newerReply.Applied && newerReply.Status == ReplicaStatus.Applied &&
    newerReply.Revision == 5 && backup.CreateWorldSnapshot().Equals(newer),
    "Snapshot completo permite avançar revisões sem receber cada versão intermediária");

var stale = await Send(service, initial);
Check(!stale.Applied && stale.Status == ReplicaStatus.Stale && stale.Revision == 5 &&
    backup.CreateWorldSnapshot().Equals(newer),
    "Cópia antiga informa descarte e a revisão que foi preservada");

var rejected = await Send(service, newer, sender: 3);
Check(!rejected.Applied && rejected.Status == ReplicaStatus.RejectedLeader &&
    rejected.Revision == 5 && backup.CreateWorldSnapshot().Equals(newer),
    "Remetente incorreto recebe recusa explícita sem alterar o estado");

var locallyChanged = new GameWorld();
locallyChanged.AddPlayer("Local");
var beforeInitialAttempt = locallyChanged.CreateWorldSnapshot();
var lateInitial = locallyChanged.ApplyReplica(initial, allowInitialSync: true);
Check(!lateInitial.Applied && lateInitial.Status == ReplicaStatus.Stale &&
    locallyChanged.CreateWorldSnapshot().Equals(beforeInitialAttempt),
    "A primeira cópia não apaga alterações locais de revisão superior a zero");

var recovering = new GameWorld();
var recovered = recovering.ApplyReplica(newer);
Check(recovered.Applied && recovered.Revision == 5 &&
    recovering.CreateWorldSnapshot().Equals(newer),
    "A recuperação continua aceitando revisões maiores sem a exceção inicial");

var concurrentWorld = new GameWorld();
using var concurrentCluster = Configure(concurrentWorld);
var concurrentService = new ClusterGrpcService(Configuration(), concurrentCluster, concurrentWorld);
var replies = await Task.WhenAll(Enumerable.Range(0, 16)
    .Select(_ => Task.Run(() => Send(concurrentService, initial))));
Check(replies.Count(reply => reply.Applied) == 1 &&
    replies.Count(reply => reply.Status == ReplicaStatus.AlreadyCurrent) == 15 &&
    concurrentWorld.CreateWorldSnapshot().Equals(initial),
    "Dezesseis cópias concorrentes inicializam o mundo uma única vez");

Console.WriteLine($"OK: {passed}/{passed} verificações complementares.");

void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    passed++;
    Console.WriteLine($"PASSOU | {description}");
}

static NodeConfiguration Configuration() => new(1, 5001,
    [new PeerNode(2, "http://localhost:5002")], null);

static ClusterManager Configure(GameWorld world)
{
    var manager = new ClusterManager(Configuration(), NullLogger<ClusterManager>.Instance, world);
    manager.OnLeaderAnnouncement(2, "http://localhost:5002");
    return manager;
}

static async Task<ReplicaReply> Send(ClusterGrpcService service, WorldSnapshot snapshot, int sender = 2) =>
    await service.ReplicateWorld(new WorldReplica { LeaderId = sender, Snapshot = snapshot }, null!);
