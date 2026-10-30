# Agar Online

Jogo multiplayer inspirado no Agar.io, implementada em C# e .NET 10.
O servidor é autoritativo: valida os movimentos, mantém o mundo e transmite
atualizações aos clientes por gRPC.

## Tecnologias

- ASP.NET Core e Kestrel para hospedar os serviços gRPC.
- Protocol Buffers para definir mensagens e serviços.
- gRPC sobre HTTP/2 para chamadas cliente-servidor e comunicação entre nós.

## Requisitos

- .NET 10 SDK

## Executar

Na raiz da solução, abra terminais separados e inicie dois servidores:

```powershell
dotnet run --project src\AgarGame.Server -- --id 1 --port 5001 --peers 2=http://localhost:5002
dotnet run --project src\AgarGame.Server -- --id 2 --port 5002 --peers 1=http://localhost:5001
```

O algoritmo Bully elege o nó com maior ID que estiver acessível. Inicie os
servidores antes dos clientes e aguarde alguns segundos para a eleição.

Para conectar um cliente a qualquer nó:

```powershell
dotnet run --project src\AgarGame.Client -- --server http://localhost:5001
```

Iniciar um cliente sem o parâmetro `--server` fará o cliente buscar o servidor em localhost, na porta 5001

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

### Cliente

O cliente consulta `GetStatus` no endereço configurado. A resposta informa o
endereço do líder; o cliente usa esse endereço para chamar `Join`, abrir o
stream `WatchWorld` e enviar pedidos `Move`.

O cliente recebe snapshots a cada 250 ms e os apresenta no console. As teclas
`W`, `A`, `S` e `D` alteram a posição desejada; `Q` encerra o cliente. O ID
retornado por `Join` identifica o jogador nas chamadas de movimento.

## Estrutura da solução

| Projeto ou arquivo | Responsabilidade |
| --- | --- |
| `src/AgarGame.Client` | Cliente de console: entrada do nome, controles e exibição dos snapshots. |
| `src/AgarGame.Contracts/Protos/game.proto` | Contrato protobuf dos serviços, pedidos, respostas e estado do mundo. |
| `src/AgarGame.Server` | Hospeda os serviços gRPC, mantém o mundo e administra o cluster. |
| `src/AgarGame.Utils` | Tipos `PlayerState`, `PelletState` e operações geométricas reutilizadas pelo servidor. |
| `AgarOnline.slnx` | Solução que agrupa os projetos. |
