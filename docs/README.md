# Agar Online

Jogo multiplayer inspirado no Agar.io, implementada em C# e .NET 10.
O servidor é autoritativo: valida os movimentos, mantém o mundo e transmite
atualizações aos clientes por gRPC.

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

Em máquinas diferentes, informe em cada servidor o endereço que os outros nós
e clientes conseguem alcançar, usando `--advertise http://<ip-da-maquina>:<porta>`,
e configure os peers com esses endereços. Libere as portas TCP no firewall.

O cliente consulta o líder, entra no jogo e recebe snapshots do mundo via
streaming gRPC. Use `W`, `A`, `S`, `D` para movimentar a célula e `Q` para sair.
Cada bolinha aumenta a massa; uma célula pelo menos 25% maior pode consumir
outra célula.

## Estrutura

- `src\AgarGame.Contracts`: contrato protobuf dos RPCs do jogo e do cluster.
- `src\AgarGame.Server`: mundo autoritativo e eleição de líder Bully.
- `src\AgarGame.Client`: cliente de console com streaming do estado do jogo.
- `src\AgarGame.Utils`: métodos e classes para auxílio na construção da lógica.

Para a arquitetura, os serviços gRPC, os fluxos de comunicação, as regras do
jogo e as limitações conhecidas, consulte a [documentação técnica](docs/ARQUITETURA.md).
