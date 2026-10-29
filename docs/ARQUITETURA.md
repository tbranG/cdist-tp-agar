# Documentação técnica — Agar Online

## Visão geral

Agar Online é uma base de jogo multiplayer inspirada no Agar.io, feita em C#.
O cliente de console conversa com servidores por gRPC. Os servidores formam um
cluster estático e usam uma eleição baseada no algoritmo Bully para escolher
qual nó recebe as operações do jogo.

O servidor líder é autoritativo: mantém o estado em memória, valida e aplica
movimentos, processa colisões e envia snapshots do mundo aos clientes. Os nós
secundários participam da eleição e monitoram o líder, mas não mantêm uma
réplica do estado da partida.

## Tecnologias

- .NET 10 e C#.
- ASP.NET Core e Kestrel para hospedar os serviços gRPC.
- Protocol Buffers para definir mensagens e serviços.
- gRPC sobre HTTP/2 para chamadas cliente-servidor e comunicação entre nós.

## Estrutura da solução

| Projeto ou arquivo | Responsabilidade |
| --- | --- |
| `src/AgarGame.Client` | Cliente de console: entrada do nome, controles e exibição dos snapshots. |
| `src/AgarGame.Contracts/Protos/game.proto` | Contrato protobuf dos serviços, pedidos, respostas e estado do mundo. |
| `src/AgarGame.Server` | Hospeda os serviços gRPC, mantém o mundo e administra o cluster. |
| `src/AgarGame.Utils` | Tipos `PlayerState`, `PelletState` e operações geométricas reutilizadas pelo servidor. |
| `AgarOnline.slnx` | Solução que agrupa os projetos. |

## Arquitetura e responsabilidades

### Cliente

O cliente consulta `GetStatus` no endereço configurado. A resposta informa o
endereço do líder; o cliente usa esse endereço para chamar `Join`, abrir o
stream `WatchWorld` e enviar pedidos `Move`.

O cliente recebe snapshots a cada 250 ms e os apresenta no console. As teclas
`W`, `A`, `S` e `D` alteram a posição desejada; `Q` encerra o cliente. O ID
retornado por `Join` identifica o jogador nas chamadas de movimento.

### Servidor líder

O líder hospeda o estado atual do mundo em um `GameWorld`. Esse estado contém
jogadores e bolinhas, e é protegido por um `lock` para que requisições gRPC
concorrentes não modifiquem as coleções simultaneamente.

O líder aceita entradas e movimentos, produz snapshots e transmite esses
snapshots em streaming. Chamadas de jogo recebidas por nós que não são líderes
são recusadas com uma mensagem ou status que indica o endereço do líder.

### Nós secundários

Os nós secundários participam da eleição, respondem a verificações de
disponibilidade e conhecem o endereço do líder. Eles **não** recebem cópias
dos jogadores ou das bolinhas.

## Contrato gRPC

Os serviços e mensagens estão definidos em
[`game.proto`](../src/AgarGame.Contracts/Protos/game.proto).

### `GameService`

| RPC | Tipo | Finalidade |
| --- | --- | --- |
| `GetStatus` | Unary | Consulta o ID e o endereço do líder conhecidos pelo nó. |
| `Join` | Unary | Solicita a entrada de um jogador e retorna seu ID. |
| `Move` | Unary | Envia o ID do jogador e as coordenadas desejadas. |
| `WatchWorld` | Server streaming | Recebe snapshots periódicos com jogadores e bolinhas. |

### `ClusterService`

| RPC | Tipo | Finalidade |
| --- | --- | --- |
| `Election` | Unary | Informa a um nó de ID maior que outro nó está iniciando uma eleição. |
| `DeclareLeader` | Unary | Anuncia aos peers qual nó foi eleito e seu endereço. |
| `Ping` | Unary | Verifica se o nó responde e consulta seu líder conhecido. |

## Fluxos principais

### Entrada e atualização do jogo

1. O cliente chama `GetStatus` em um servidor conhecido.
2. O servidor responde com o endereço do líder, caso já conheça um.
3. O cliente chama `Join` no líder e recebe um ID de jogador.
4. O cliente abre `WatchWorld`; o servidor envia um snapshot a cada 250 ms.
5. Ao pressionar uma tecla de movimento, o cliente envia `Move` com seu ID e
   as coordenadas desejadas.
6. O líder limita o movimento, atualiza o mundo e processa colisões.
7. O próximo snapshot transmite o novo estado aos clientes conectados.

### Regras atuais do jogo

- O mapa mede 1000 por 1000 unidades.
- O mundo começa com 100 bolinhas, que são substituídas por novas bolinhas
  aleatórias quando consumidas.
- Cada jogador começa com massa 10.
- A distância máxima de cada movimento diminui conforme a massa aumenta.
- Uma bolinha é consumida quando está dentro do raio do jogador mais uma
  margem fixa; cada bolinha aumenta a massa em 1.
- Um jogador pode consumir outro quando sua massa é pelo menos 1,25 vezes
  maior e está dentro do raio do jogador maior.
- Os snapshots são enviados a cada 250 ms.

Essas regras são uma implementação inicial para demonstrar a comunicação e a
coordenação distribuídas; não reproduzem todos os comportamentos do Agar.io.

## Eleição de líder

O `ClusterManager` implementa uma versão didática do algoritmo Bully:

1. Cada nó tem um ID numérico único, configurado ao iniciar.
2. Na inicialização, o nó consulta os peers configurados com ID maior.
3. Se nenhum nó de ID maior responder à chamada `Election`, o nó se declara
   líder e anuncia seu ID e endereço aos peers.
4. Um nó de ID maior que o solicitante inicia sua própria eleição.
5. O líder é monitorado periodicamente por chamadas `Ping`. Se não responder,
   o nó que detectou a falha inicia outra eleição.

O nó com o maior ID **entre os nós acessíveis durante a eleição** tende a ser
eleito. A configuração de peers é estática e deve ser coerente em todos os
nós.

## Concorrência e limites da sincronização

O `lock` em `GameWorld` protege o estado compartilhado dentro de um processo
servidor: jogadores, bolinhas e o gerador aleatório. Ele evita que duas
requisições locais alterem essas estruturas ao mesmo tempo.

Esse bloqueio não é distribuído: ele não sincroniza servidores diferentes.
Como somente o líder processa operações do jogo, a base evita escritas
concorrentes entre nós por meio da regra de encaminhar/recusar operações em
nós secundários — não por replicação ou consenso sobre o estado.

## Executar localmente

Requer o SDK .NET 10. Abra dois terminais na raiz do repositório e inicie os
nós:

```powershell
dotnet run --project src\AgarGame.Server -- --id 1 --port 5001 --peers 2=http://localhost:5002
dotnet run --project src\AgarGame.Server -- --id 2 --port 5002 --peers 1=http://localhost:5001
```

Espere a eleição e execute um cliente:

```powershell
dotnet run --project src\AgarGame.Client -- --server http://localhost:5001
```

O cliente pode consultar qualquer nó configurado; ele usa o endereço do líder
retornado pelo servidor. Inicie os servidores antes dos clientes.

### Executar em máquinas diferentes

Cada nó precisa anunciar um endereço alcançável pelos demais nós e clientes.
Use `--advertise` com o endereço público ou privado da máquina e configure
`--peers` com os endereços dos outros nós. Exemplo para um nó:

```powershell
dotnet run --project src\AgarGame.Server -- --id 1 --port 5001 --advertise http://192.168.1.10:5001 --peers 2=http://192.168.1.11:5002
```

Libere a porta TCP do servidor no firewall. A comunicação entre os nós e os
clientes deve usar HTTP/2; esta configuração de exemplo usa HTTP sem TLS e é
adequada somente para uma rede de desenvolvimento confiável.

## Limitações e próximos passos

- **Sem replicação:** o estado da partida existe somente na memória do líder.
  Se ele cair, o novo líder começa com um mundo vazio e os clientes precisam
  se conectar novamente.
- **Eleição didática:** não há quorum, consenso, persistência de estado ou
  proteção completa contra *split-brain* durante partições de rede. Diferentes
  nós podem tomar decisões incompatíveis se não conseguirem se comunicar.
- **Configuração estática:** membros e endereços do cluster são informados por
  argumentos na inicialização; não há descoberta automática de nós.
- **Sessões de cliente:** não há reconexão automática quando o líder muda.
- **Segurança:** a configuração inicial não inclui autenticação, autorização
  nem TLS.
- **Interface:** o cliente de console é uma interface mínima, não uma arena
  gráfica.

Possíveis evoluções incluem replicar o estado, persistir eventos, melhorar a
detecção de falhas, tratar reconexão de clientes, adicionar segurança e criar
uma interface gráfica.
