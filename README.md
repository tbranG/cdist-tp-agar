# Agar Online

Jogo multiplayer em C# e .NET 10. O servidor líder processa os movimentos e
as colisões, envia o estado da partida aos clientes por gRPC e replica o mundo
em memória para os servidores de reserva. Se o líder cair, os nós restantes
elegem um sucessor pelo algoritmo Bully.

## Baixar e compilar

Você precisa de **Windows**, do **SDK .NET 10** e de acesso ao NuGet para a
primeira restauração. O cliente gráfico usa Windows Forms.
[Baixar o SDK .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0#sdk).

No PowerShell, clone o repositório com os comandos abaixo ou baixe o ZIP pelo
menu **Code → Download ZIP** no GitHub e abra o PowerShell na pasta extraída
que contém `AgarOnline.slnx`.

```powershell
git clone https://github.com/tbranG/cdist-tp-agar.git
cd cdist-tp-agar
```

Na raiz do repositório, confira se a lista de SDKs inclui uma versão `10.0.x`,
restaure as dependências e compile a solução.

```powershell
dotnet --list-sdks
dotnet restore AgarOnline.slnx --configfile NuGet.Config
dotnet build AgarOnline.slnx --no-restore
```

## Jogar em um computador

Abra cada terminal na raiz do projeto. Mantenha os dois servidores rodando
enquanto abre os clientes.

**Terminal 1 — servidor 1**

```powershell
dotnet run --no-build --no-launch-profile --project src/AgarGame.Server -- --id 1 --port 5001 --peers 2=http://localhost:5002
```

**Terminal 2 — servidor 2**

```powershell
dotnet run --no-build --no-launch-profile --project src/AgarGame.Server -- --id 2 --port 5002 --peers 1=http://localhost:5001
```

Aguarde o log `Líder conhecido: nó 2`.

**Terminal 3 — primeiro jogador**

```powershell
dotnet run --no-build --project src/AgarGame.Client -- --name Jogador1 --servers 'http://localhost:5001,http://localhost:5002'
```

**Terminal 4 — segundo jogador**

```powershell
dotnet run --no-build --project src/AgarGame.Client -- --name Jogador2 --servers 'http://localhost:5001,http://localhost:5002'
```

Clique em **Conectar** em cada janela e use **W/A/S/D** para se mover.

### Demonstrar a troca de líder

1. Com os dois jogadores conectados, mova-os pelo mapa e pressione **Ctrl+C**
   no terminal do servidor 2.
2. Aguarde o log `Líder conhecido: nó 1` no servidor 1. Os clientes tentam
   reconectar com os mesmos IDs. Volte a mover os jogadores para verificar a
   continuidade da partida a partir do estado replicado.
3. Para demonstrar a recuperação do nó 2, execute novamente o comando dele.
   Ele recupera o estado do nó 1 e volta a liderar.

A replicação é assíncrona. Uma jogada pode se perder se o líder cair antes
que a reserva receba sua revisão. Se todos os servidores forem desligados,
a partida em memória é perdida.

## Executar em máquinas diferentes

Compile a solução em cada máquina Windows e execute um servidor por máquina.
Substitua os IPs de exemplo pelos endereços da rede local e libere as portas
TCP `5001` e `5002` nos firewalls dos respectivos servidores. Use uma rede
local confiável para a comunicação HTTP/2 sem TLS.

**Máquina 1 (`192.168.1.10`)**

```powershell
dotnet run --no-build --no-launch-profile --project src/AgarGame.Server -- --id 1 --port 5001 --advertise http://192.168.1.10:5001 --peers 2=http://192.168.1.11:5002
```

**Máquina 2 (`192.168.1.11`)**

```powershell
dotnet run --no-build --no-launch-profile --project src/AgarGame.Server -- --id 2 --port 5002 --advertise http://192.168.1.11:5002 --peers 1=http://192.168.1.10:5001
```

No comando dos clientes, use `--servers 'http://192.168.1.10:5001,http://192.168.1.11:5002'`.

## Rodar os testes

Depois de compilar a solução, execute os testes separadamente na raiz do
repositório. O teste de integração e a suíte de falhas iniciam seus próprios
servidores em portas livres.

```powershell
dotnet run --no-build --project tests/AgarGame.SmokeTest
dotnet run --no-build --project tests/AgarGame.FailureTests
dotnet run --project tests/AgarGame.ReplicationChecks
```

- `SmokeTest` verifica comunicação por RPC, cópia do mundo, eleição e retomada
  da partida após a queda do líder.
- `FailureTests` verifica seis cenários com processos reais no Windows. Passe
  `-- --verbose` ao final do comando para ver os logs dos servidores.
- `ReplicationChecks` verifica dez cenários de controle de réplicas, incluindo
  sincronização inicial e revisões repetidas, antigas e concorrentes.

## Código e documentação

- [Cliente gráfico](src/AgarGame.Client) e [servidor](src/AgarGame.Server)
- [Contrato gRPC](src/AgarGame.Contracts/Protos/game.proto)
- [Slides da apresentação](docs/apresentacao-segunda-entrega.pdf)
- [Análise do travamento após a troca de líder](docs/dificuldades-segunda-entrega.md)
