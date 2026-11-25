# Agar Online

Jogo multiplayer inspirado no Agar.io, implementado em C# e .NET 10.
O servidor é autoritativo: valida os movimentos, mantém o mundo e transmite
atualizações aos clientes por gRPC.

## Tecnologias

- ASP.NET Core e Kestrel para hospedar os serviços gRPC.
- Protocol Buffers para definir mensagens e serviços.
- gRPC sobre HTTP/2 para chamadas cliente-servidor e comunicação entre nós.

## Preparação

- Instale o **SDK .NET 10** (o runtime sozinho não permite compilar). Confira com
  `dotnet --list-sdks`: deve aparecer uma versão `10.0.x`.
- Execute o cliente no **Windows**, pois a janela usa Windows Forms. Não é
  necessário instalar Unity.
- Na primeira compilação, é preciso acesso ao NuGet para baixar as dependências
  declaradas nos arquivos `.csproj`: gRPC e Protocol Buffers. O comando
  `restore` faz isso automaticamente; não é preciso baixar cada biblioteca.

Neste computador, o SDK 10 também está na pasta local `.dotnet` do projeto,
por isso os exemplos usam `& .\.dotnet\dotnet.exe`. Essa pasta está ignorada
pelo Git e **não acompanha um clone do repositório**. Em outra máquina, instale
o SDK 10 e substitua `& .\.dotnet\dotnet.exe` por `dotnet` nos comandos.

## Executar

Feche processos antigos. Na raiz da solução, restaure as dependências e compile
uma vez:

```powershell
& .\.dotnet\dotnet.exe restore AgarOnline.slnx --configfile NuGet.Config
& .\.dotnet\dotnet.exe build AgarOnline.slnx --no-restore
```

Depois, abra terminais separados e inicie dois servidores. `--no-build` evita
que um terminal tente substituir o executável que já está em uso no outro:

```powershell
& .\.dotnet\dotnet.exe run --no-build --no-launch-profile --project src\AgarGame.Server -- --id 1 --port 5001 --peers 2=http://localhost:5002
& .\.dotnet\dotnet.exe run --no-build --no-launch-profile --project src\AgarGame.Server -- --id 2 --port 5002 --peers 1=http://localhost:5001
```

O algoritmo Bully elege o nó com maior ID que estiver acessível. Inicie os
servidores antes dos clientes e aguarde alguns segundos para a eleição.
Cada linha de servidor acima deve ser executada em **seu próprio terminal**;
os dois nós podem rodar no mesmo computador, pois usam portas diferentes.

Para abrir um cliente gráfico, informe os endereços de todos os servidores que
ele poderá consultar após uma falha:

```powershell
& .\.dotnet\dotnet.exe run --no-build --project src\AgarGame.Client -- --name Jogador1 --servers http://localhost:5001,http://localhost:5002
```

Sem parâmetros, a janela permite informar nome e servidores. Abra outras
instâncias com nomes diferentes para simular vários jogadores. Cada cliente
também ocupa um terminal separado.

### Demonstrar troca de líder

1. Inicie os dois servidores acima e aguarde o log anunciar o nó 2 como líder.
2. Abra dois ou mais clientes, mova-os com W/A/S/D e observe jogadores e bolinhas.
3. Encerre o processo do servidor 2 (Ctrl+C no terminal dele).
4. Aguarde a eleição do nó 1. Os clientes consultam os endereços configurados,
   reconectam ao novo líder com o mesmo ID e voltam a receber o mundo replicado.

Nos logs do nó 1, procure `Leader 2 não respondeu; iniciando eleição` e depois
`Líder conhecido: nó 1`. Confira também se os clientes continuam movimentando
os mesmos jogadores. O nó 1 já estava em execução: ele assume o papel de líder;
nenhum novo processo é iniciado.

5. Para ver o retorno do líder, inicie de novo o servidor 2 com o mesmo comando.
   Ele copia o mundo do nó 1, retoma a liderança e os clientes migram para ele
   sem perder posição nem massa.

Ao fechar **ambos** os servidores, a partida é perdida porque o estado é
mantido em memória. Quando os servidores voltam, o cliente aberto é avisado
(`Partida anterior perdida; você recomeçou.`) e entra como jogador novo.

O líder aplica entradas e movimentos localmente e responde ao cliente enquanto
a replicação roda em segundo plano. Cada reserva recebe o snapshot mais
recente assim que possível e é consultada de novo após 250 ms sem mudanças.
Se nenhuma reserva receber uma revisão antes da queda do líder, aquela
revisão pode se perder, mesmo que a jogada já tenha sido aceita. Com apenas
dois nós, encerrar os dois processos perde a partida.

O teste automatizado deste cenário pode ser executado com:

```powershell
$env:TEST_DOTNET_PATH = (Resolve-Path .\.dotnet\dotnet.exe).Path
& .\.dotnet\dotnet.exe run --project tests\AgarGame.SmokeTest
```

Ele inicia dois servidores em portas livres, entra com dois jogadores, move um
deles, derruba o líder e confere eleição, IDs, posições, massas, bolinhas e um
novo movimento no líder substituto. O resultado esperado termina em
`OK: RPC, réplica, eleição e continuidade do jogador.`

### Testar os cenários de falha

O projeto `tests/AgarGame.FailureTests` provoca seis falhas com servidores
reais: quedas sucessivas do líder com três nós, retorno do líder antigo, queda
e retorno da reserva, queda de todos os servidores, configuração inconsistente
entre nós e um líder pausado que gera dois líderes. Durante a pausa, o teste
também confere que o sucessor aceita seis movimentos concorrentes dentro do
prazo de dois segundos usado pelo cliente gráfico. Depois de compilar a
solução, na raiz do repositório:

```powershell
dotnet run --no-build --project tests\AgarGame.FailureTests
```

O resultado esperado termina em `OK: 6/6 cenários de falha.` Acrescente
`-- --verbose` para ver os logs dos servidores ou `-- --only 2,6` para rodar
apenas alguns cenários.

### Executar em máquinas diferentes

Cada nó precisa anunciar um endereço alcançável pelos demais nós e clientes.
Use `--advertise` com o endereço alcançável da máquina e configure `--peers`
com os endereços dos outros nós. Exemplo com os IPs `192.168.1.10` e
`192.168.1.11`, um comando em cada computador:

```powershell
& .\.dotnet\dotnet.exe run --no-build --no-launch-profile --project src\AgarGame.Server -- --id 1 --port 5001 --advertise http://192.168.1.10:5001 --peers 2=http://192.168.1.11:5002
& .\.dotnet\dotnet.exe run --no-build --no-launch-profile --project src\AgarGame.Server -- --id 2 --port 5002 --advertise http://192.168.1.11:5002 --peers 1=http://192.168.1.10:5001
```

Libere a porta TCP do servidor no firewall. A comunicação entre os nós e os
clientes deve usar HTTP/2; esta configuração de exemplo usa HTTP sem TLS e é
adequada somente para uma rede de desenvolvimento confiável.
Nos clientes, use `--servers http://192.168.1.10:5001,http://192.168.1.11:5002`.

### Cliente

O cliente consulta `GetStatus` no endereço configurado. A resposta informa o
endereço do líder; o cliente usa esse endereço para chamar `Join`, abrir o
stream `WatchWorld` e enviar pedidos `Move`.

O cliente recebe snapshots a cada 250 ms e desenha jogadores e bolinhas numa
janela com câmera centrada no jogador local. W/A/S/D enviam pedidos `Move`.
O ID retornado por `Join` é reutilizado após uma reconexão. Se o líder não
conhecer mais esse ID (todos os servidores reiniciaram), `Join` responde com
`identity_lost` e o cliente entra como jogador novo. Se o jogador for
consumido, abra uma nova instância para começar outra partida.

## Estrutura da solução

| Projeto ou arquivo | Responsabilidade |
| --- | --- |
| `src/AgarGame.Client` | Cliente gráfico: entrada do nome, controles, câmera, snapshots e reconexão. |
| `src/AgarGame.Contracts/Protos/game.proto` | Contrato protobuf dos serviços, pedidos, respostas e estado do mundo. |
| `src/AgarGame.Server` | Hospeda os serviços gRPC, mantém o mundo e administra o cluster. |
| `src/AgarGame.Utils` | Tipos `PlayerState`, `PelletState` e operações geométricas reutilizadas pelo servidor. |
| `tests/AgarGame.ReplicationChecks` | Testes locais do controle de réplicas e de mensagens concorrentes. |
| `tests/AgarGame.SmokeTest` | Teste de ponta a ponta da queda do líder com dois nós. |
| `tests/AgarGame.FailureTests` | Seis cenários de falha com servidores reais. |
| `AgarOnline.slnx` | Solução que agrupa os projetos. |

## Como funciona

### Entidades e mensagens

| Origem → destino | RPC | Conteúdo e efeito |
| --- | --- | --- |
| Cliente → qualquer nó | `GetStatus` | Obtém o ID e o endereço do líder conhecido. |
| Cliente → líder | `Join` | Envia nome; recebe ID do jogador. Na reconexão, envia também o ID anterior. |
| Cliente → líder | `Move` | Envia ID e coordenadas alvo; o líder limita o deslocamento e resolve colisões. |
| Cliente ↔ líder | `WatchWorld` | O cliente abre o stream; o líder envia snapshots com jogadores e bolinhas a cada 250 ms. |
| Nó → nó | `Ping`, `Election`, `DeclareLeader` | Detecta falhas, consulta nós com ID maior e anuncia o vencedor. |
| Líder → reserva | `ReplicateWorld` | Envia snapshot e revisão; recebe resultado da aplicação e revisão da reserva. |
| Candidato → outros nós | `GetWorld` | Busca a revisão mais recente antes de assumir a liderança. |

O contrato das mensagens está em `src/AgarGame.Contracts/Protos/game.proto`. O
gRPC gera as classes de transporte; a lógica do jogo e da eleição está no código
do projeto. A arquitetura é **cliente-servidor com líder substituível**, não
peer-to-peer.

### Eleição Bully implementada

`ClusterManager` inicia uma eleição depois que o servidor sobe. O nó consulta
por RPC todos os pares de ID maior. Se algum responde, espera seu anúncio; se
nenhum responde, anuncia a si próprio como líder. Um nó que recebe `Election`
de outro com ID menor também inicia uma eleição. A cada 3 segundos, um nó que
não é líder chama `Ping` no líder conhecido. Se ele não responde dentro do
prazo, inicia nova eleição. Assim, ao encerrar o nó 2, o nó 1 pode assumir.

### Estado, réplica e reconexão

`GameWorld` guarda jogadores, posições, massas e bolinhas em memória. Só o
líder processa `Join` e `Move`. Essas operações são serializadas por um
`SemaphoreSlim`; o mundo também usa um bloqueio local ao alterar coleções e
resolver colisões. Essa é sincronização **dentro do líder**, não um algoritmo de
exclusão mútua distribuída. A regra atual só permite consumo quando a massa do
jogador maior é pelo menos 1,25 vez a massa da vítima.

Cada entrada ou movimento sinaliza o envio de um snapshot completo. Cada
reserva é atendida por uma tarefa própria, com um envio de cada vez e
atualizações pendentes agrupadas no snapshot mais recente. O envio periódico
permite ressincronizar reservas que voltam mesmo sem novas jogadas.
Cada mutação incrementa a revisão do mundo. A réplica aplica revisões mais
novas, com uma exceção para a primeira cópia na
revisão zero recebida do líder conhecido. Ao assumir, um novo líder consulta os
outros nós e aproveita a revisão mais recente disponível. O cliente guarda seu
ID, consulta os endereços configurados após uma desconexão e se registra de
novo no líder encontrado com o mesmo ID. A interface Windows Forms desenha o
snapshot recebido com a câmera centrada no jogador local.

### Controle de réplicas

A primeira cópia do líder sincroniza os alimentos iniciais, mesmo na revisão
zero. Depois, cópias repetidas ou antigas não sobrescrevem o mundo. A resposta
informa aplicação, repetição, descarte ou recusa e a revisão mantida na reserva.
Repetições e cópias antigas não são registradas como indisponibilidade.

Para testar essa lógica sem interface gráfica, no Windows ou macOS com o SDK
.NET 10 disponível no terminal, execute na raiz do repositório:

```bash
dotnet run --project tests/AgarGame.ReplicationChecks
```

O teste verifica dez cenários, incluindo cópias concorrentes. O resultado
esperado termina em `OK: 10/10 verificações complementares.`

Não há relógio de Lamport, persistência, consenso com quórum ou garantia de
recuperação quando nenhum nó reserva recebeu a última revisão. A eleição é uma
implementação simplificada do Bully para o cenário demonstrado.

### Tratamento de falhas

Os nós detectam a queda do líder por `Ping`, elegem outro com Bully, recuperam
a revisão mais recente antes de assumir e continuam no ar diante de erros de
RPC inesperados. Se dois nós acabam líderes ao mesmo tempo (um líder lento
confundido com um líder morto), a réplica recusada dispara nova eleição e sobra
um só. O cliente reconecta pelo mesmo ID ou, se a partida se perdeu, entra de
novo.

Durante uma partição de rede prolongada, cada lado pode ter seu próprio líder e
aceitar jogadas. Quando a comunicação volta, prevalece a revisão mais nova
inteira e as jogadas do outro lado se perdem; evitar isso exigiria quórum.

Para preparar o artigo da primeira entrega, veja também
[primeira-entrega.md](primeira-entrega.md). O relatório deve registrar as
contribuições reais de cada integrante.
