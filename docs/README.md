# Agar Online

Jogo multiplayer inspirado no Agar.io, implementada em C# e .NET 10.
O servidor é autoritativo: valida os movimentos, mantém o mundo e transmite
atualizações aos clientes por gRPC.

## Tecnologias

- ASP.NET Core e Kestrel para hospedar os serviços gRPC.
- Protocol Buffers para definir mensagens e serviços.
- gRPC sobre HTTP/2 para chamadas cliente-servidor e comunicação entre nós.

## Requisitos

- .NET 10 SDK. O cliente usa Windows Forms e deve ser executado no Windows.

Neste computador, o SDK 10 foi instalado na pasta `.dotnet` do projeto. O comando
global `dotnet` encontra apenas o runtime antigo; use `& .\.dotnet\dotnet.exe`
nos exemplos abaixo. Em outra máquina com o SDK 10 instalado globalmente, pode
usar apenas `dotnet`.

## Executar

Feche processos antigos e compile uma vez na raiz da solução:

```powershell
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

Para abrir um cliente gráfico, informe os endereços de todos os servidores que
ele poderá consultar após uma falha:

```powershell
& .\.dotnet\dotnet.exe run --no-build --project src\AgarGame.Client -- --name Ana --servers http://localhost:5001,http://localhost:5002
```

Sem parâmetros, a janela permite informar nome e servidores. Abra outras
instâncias com nomes diferentes para simular vários jogadores.

### Demonstrar troca de líder

1. Inicie os dois servidores acima e aguarde o log anunciar o nó 2 como líder.
2. Abra dois ou mais clientes, mova-os com W/A/S/D e observe jogadores e bolinhas.
3. Encerre o processo do servidor 2 (Ctrl+C no terminal dele).
4. Aguarde a eleição do nó 1. Os clientes consultam os endereços configurados,
   reconectam ao novo líder com o mesmo ID e voltam a receber o mundo replicado.

O líder replica o estado após cada entrada ou movimento e também a cada 250 ms.
A réplica é mantida em memória. Se nenhum servidor reserva receber uma revisão
antes de uma falha, aquela revisão pode se perder; com apenas dois nós, não há
continuidade caso os dois processos sejam encerrados.

O teste automatizado deste cenário pode ser executado com:

```powershell
$env:TEST_DOTNET_PATH = (Resolve-Path .\.dotnet\dotnet.exe).Path
& .\.dotnet\dotnet.exe run --project tests\AgarGame.SmokeTest
```

### Executar em máquinas diferentes

Cada nó precisa anunciar um endereço alcançável pelos demais nós e clientes.
Use `--advertise` com o endereço público ou privado da máquina e configure
`--peers` com os endereços dos outros nós. Exemplo para um nó:

```powershell
& .\.dotnet\dotnet.exe run --no-build --no-launch-profile --project src\AgarGame.Server -- --id 1 --port 5001 --advertise http://192.168.1.10:5001 --peers 2=http://192.168.1.11:5002
```

Libere a porta TCP do servidor no firewall. A comunicação entre os nós e os
clientes deve usar HTTP/2; esta configuração de exemplo usa HTTP sem TLS e é
adequada somente para uma rede de desenvolvimento confiável.

### Cliente

O cliente consulta `GetStatus` no endereço configurado. A resposta informa o
endereço do líder; o cliente usa esse endereço para chamar `Join`, abrir o
stream `WatchWorld` e enviar pedidos `Move`.

O cliente recebe snapshots a cada 250 ms e desenha jogadores e bolinhas numa
janela com câmera centrada no jogador local. W/A/S/D enviam pedidos `Move`.
O ID retornado por `Join` é reutilizado após uma reconexão. Se o jogador for
consumido, abra uma nova instância para começar outra partida.

## Estrutura da solução

| Projeto ou arquivo | Responsabilidade |
| --- | --- |
| `src/AgarGame.Client` | Cliente gráfico: entrada do nome, controles, câmera, snapshots e reconexão. |
| `src/AgarGame.Contracts/Protos/game.proto` | Contrato protobuf dos serviços, pedidos, respostas e estado do mundo. |
| `src/AgarGame.Server` | Hospeda os serviços gRPC, mantém o mundo e administra o cluster. |
| `src/AgarGame.Utils` | Tipos `PlayerState`, `PelletState` e operações geométricas reutilizadas pelo servidor. |
| `AgarOnline.slnx` | Solução que agrupa os projetos. |
