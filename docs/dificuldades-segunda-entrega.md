# Travamento de movimentos após a troca de líder

## Como apareceu

No teste manual com dois servidores e dois jogadores, encerramos o nó líder.
O nó reserva assumiu e os clientes reconectaram, mas a partida passou a
responder aos pulos quando voltamos a movimentar os jogadores. O novo líder
continuou ativo e os logs registraram chamadas gRPC canceladas ou com prazo
esgotado.

## Causa

O servidor aplicava o movimento localmente e mantinha o bloqueio da fila de
`Join` e `Move` enquanto tentava replicar o mundo. Se a reserva demorasse a
responder, essa chamada podia consumir os mesmos dois segundos que o cliente
gráfico reservava para o pedido inteiro. Outros movimentos aguardavam na
fila. Em um teste isolado, a revisão do mundo avançou mesmo quando o cliente
recebeu `DeadlineExceeded`, confirmando que a mudança podia ser aplicada
antes de o cliente receber a resposta. O problema também foi reproduzido no
commit `a299ba4`, que acompanhava o artigo da primeira entrega.

## Correção e limites

O líder agora responde ao cliente após aplicar a alteração local e sinaliza
a replicação em segundo plano. Cada reserva recebe o snapshot mais recente
em uma tarefa independente. Se várias jogadas ocorrerem enquanto uma tarefa
envia uma cópia, o próximo envio inclui o estado mais recente. Isso preserva
a jogabilidade durante a indisponibilidade de uma reserva. O aceite de uma
jogada indica que ela foi aplicada no líder. Se o líder cair antes que uma
reserva receba a revisão, a jogada ainda pode se perder.

## Validação

- Com uma reserva que não respondia, seis pedidos concorrentes de movimento
  expiraram com o prazo de dois segundos antes da correção. Depois dela, os
  seis foram aceitos em até 2 ms nesse ensaio local.
- O teste de regressão pausa o líder, espera o sucessor assumir, envia seis
  movimentos com o prazo da interface e confirma que o líder anterior
  recupera a posição atualizada ao voltar.
- Após a mudança, passaram o teste de integração de troca de líder, os seis
  cenários de falha e as dez verificações de controle de réplicas. Os
  resultados foram observados via gRPC em uma única máquina.
