# Primeira entrega: roteiro para o grupo

O enunciado em `context/enunciado_qui_manha.pdf` pede pelo menos dois mecanismos.
Este projeto demonstra **RPC com gRPC** e **eleição de líder Bully**. O jogo
multiplayer é uma das opções de tema sugeridas no próprio enunciado.

## O que demonstrar

1. Iniciar dois servidores: o nó de ID 2 é eleito líder.
2. Abrir dois clientes gráficos e movimentar os jogadores. O líder processa
   `Join` e `Move` e transmite `WatchWorld` a cada 250 ms.
3. Encerrar o líder. O nó 1 detecta a falha, é eleito e os clientes retomam
   a partida com os IDs e o estado replicado.

Os comandos e a sequência detalhada estão no [README](README.md).

## O que entregar conforme o PDF

Um **relatório PDF de até 4 páginas no modelo de artigo da SBC**, contendo:

- o problema escolhido e por que o estado do jogo precisa ser compartilhado;
- a arquitetura: clientes, líder, servidor reserva e mensagens entre eles;
- como foram implementados RPC e eleição Bully;
- desafios e problemas encontrados, inclusive a reconexão e a cópia do estado;
- o papel real de cada integrante do grupo.

Preencham a última parte com os nomes e as contribuições reais. Confiram a data
de entrega na tarefa do Canvas. O enunciado reserva código-fonte, tratamento
de falhas e apresentação formal para a segunda entrega; a demonstração de
falha acima é uma meta adicional deste grupo para a primeira.

## Limites para explicar com precisão

A arquitetura é cliente-servidor com líder substituível e réplica em memória.
O servidor líder decide colisões sob um bloqueio único, então uma bolinha é
consumida uma vez por revisão. A solução não implementa relógio de Lamport,
persistência ou consenso com quórum. Se nenhum servidor reserva receber uma
revisão antes da queda do líder, essa revisão pode se perder.
