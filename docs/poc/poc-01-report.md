# AutomatRPA — Relatório da prova de conceito (PoC-01)

> Atualizado em 2026-10-25 · Autor: Luciano Brum Silva

## Resumo

A PoC-01 está encerrada (DEC-71). O núcleo durável próprio manteve as garantias do RF-009 em todas as campanhas de falhas, nas três versões do Windows Server e nos dois bancos. A rodada final da Trilha C cumpriu as metas de latência do RNF-014 até a saturação da CPU, com o banco fora do caminho crítico. Com isso, a ADR-004 (SQLite) e a ADR-007 Parte 2 (contrato de etapa) foram aceitas (DEC-68, DEC-69), e o RNF-014 recebeu valores finais (DEC-70).

| Trilha | Pergunta | Resultado |
| --- | --- | --- |
| A. Isolamento | Que mecanismo nativo contém uma etapa maliciosa sem custo proibitivo? | Considerada concluída pelos mantenedores; evidências e ADR-006 com a equipe, fora deste repositório (DEC-66) |
| B. Núcleo durável | O núcleo próprio mantém o RF-009 sob quedas forçadas? | Sim: zero violação em 11.600 falhas injetadas e 120 reinícios reais do servidor |
| C. Capacidade | Quanto custam 20 execuções simultâneas em um servidor? | Servidor de referência de 16 vCPU e 32 GB para a carga mista com ciclo de trabalho de cerca de 40%; limite global padrão de 1,25 execução por vCPU (DEC-70) |

**Ressalvas que valem para todo o relatório.**

- A Trilha C mediu **sem o mecanismo de isolamento da Trilha A** (DEC-66) e **só no perfil Mínimo** de 4 vCPU (DEC-67); os demais perfis vêm de cálculo. A confirmação no servidor de referência, com o mecanismo da ADR-006, é condição para a 1.0 (R-18).
- As cargas são sintéticas e não têm pausas de espera; o dimensionamento usa a premissa de ciclo de trabalho da DEC-64, a validar com os primeiros adotantes (R-17).
- Os números vêm de máquinas virtuais do Azure (DEC-55); vCPU de nuvem não equivale a núcleo físico.

## Ambiente

| Item | Valor |
| --- | --- |
| Servidor medido | `Standard_D4s_v4` (4 vCPU, 16 GB, SSD Premium), uma máquina por versão |
| WS 2019 | Chile Central, Xeon Platinum 8370C 2,8 GHz, build 17763 |
| WS 2022 | Belgium Central, Xeon Platinum 8370C 2,8 GHz, build 20348 |
| WS 2025 | Spain Central, Xeon Platinum 8272CL 2,6 GHz, build 26100 |
| Máquina de Apoio | 2 vCPU não burstable (`Standard_D2as_v4` no 2022, `Standard_D2ds_v4` no 2019 e no 2025), mesma rede virtual |
| Software | .NET 10.0.402, Python 3.13.16, Playwright 1.64.0 com Chromium, PostgreSQL 16.15 |
| Antivírus | Microsoft Defender com proteção em tempo real, sem exclusões |

A quota da assinatura (6 vCPU por região) não comportou o perfil Base nem o de alto desempenho (DEC-65, DEC-67). France Central e North Central US recusaram máquinas de 2 vCPU por falta de capacidade; por isso o WS 2019 rodou no Chile.

## Trilha B — Núcleo durável

Resultados completos em `poc/poc-01-track-b/FINDINGS.md`, na branch `poc/poc-01-track-b`.

| Campanha | Onde | Violações |
| --- | --- | --- |
| 1.000 falhas injetadas, SQLite e PostgreSQL | Linux | 0 em 2.000 |
| 1.000 falhas injetadas, SQLite e PostgreSQL | WS 2019, 2022 e 2025 | 0 em 6.000 |
| 20 reinícios reais do servidor, SQLite e PostgreSQL | WS 2019, 2022 e 2025 | 0 em 120 |
| Regressão da rodada final (300 por banco, duas rodadas por versão) | WS 2019, 2022 e 2025 | 0 em 3.600 |

Falhas injetadas: queda do core, queda do agente, perda de rede entre agente e core e, no PostgreSQL, reinício do banco. As cinco invariantes (etapa concluída não repetida, execução não perdida, solicitação não duplicada, interrupção tratada conforme a idempotência, resultado sem posse recusado) foram verificadas depois de cada falha e ao final, com a fila drenada.

Na rodada final, o core voltou a aceitar o primeiro resultado em mediana de 0,7 s com SQLite e de 1,1 a 1,2 s com PostgreSQL depois de uma queda; o pior caso foi de 4,7 s.

## Trilha C — Capacidade

Resultados completos e dados brutos em `poc/poc-01-track-c/FINDINGS.md` e `poc/poc-01-track-c/results/`, na branch `poc/poc-01-track-c`.

**Cargas.** W1 navegador (Chromium em segundo plano, 10 páginas, formulário, captura de tela), W2 API (50 chamadas com respostas de 100 KB, gravando em SQLite), W3 dados (CSV de 100 mil linhas, SQL local, XLSX) e a mista (50% W1, 25% W2, 25% W3). A rampa é em malha fechada: cada vaga tem sempre uma execução em andamento, sem pausa entre elas. Critério de saturação do plano: CPU média acima de 85%, memória acima de 90%, latência acima da meta ou falha da plataforma.

### Rampa mista (patamares de 15 minutos)

| Versão | Banco | Último patamar saudável | Vazão | CPU | Despacho p95 (meta 2 s) | Leitura da API p95 (meta 500 ms) | Execuções com falha |
| --- | --- | --- | --- | --- | --- | --- | --- |
| WS 2019 | SQLite | 3 | 62,1/min | 83,0% | 107 ms | 81 ms | 0 |
| WS 2019 | PostgreSQL | 4 | 60,7/min | 84,8% | 164 ms | 80 ms | 0 |
| WS 2022 | SQLite | 6 (todos os patamares) | 88,1/min | 84,6% | 110 ms | 52 ms | 0 |
| WS 2022 | PostgreSQL | 6 (todos os patamares) | 87,2/min | 83,7% | 111 ms | 55 ms | 0 |
| WS 2025 | SQLite | 4 | 74,0/min | 84,4% | 129 ms | 39 ms | 0 |
| WS 2025 | PostgreSQL | 4 | 73,0/min | 82,9% | 164 ms | 39 ms | 0 |

Despacho e leitura da API: máximo do p95 entre todos os patamares medidos, inclusive o de saturação.

### Pico de 200 disparos (200 fluxos publicados, disparados em 60 s)

| Limite global | Versão | Banco | Execuções com sucesso | Espera na fila p95 | Todas finalizadas após |
| --- | --- | --- | --- | --- | --- |
| 4 (dimensionado, DEC-63) | WS 2019 | SQLite / PostgreSQL | 200 / 200 | 87 s / 86 s | 155 s / 156 s |
| 4 (dimensionado) | WS 2025 | SQLite / PostgreSQL | 200 / 200 | 65 s / 65 s | 131 s / 132 s |
| 4 (dimensionado) | WS 2022 | SQLite / PostgreSQL | 200 / 200 | 50 s / 64 s | 118 s / 129 s |
| 20 (5 vezes a capacidade) | WS 2019 | SQLite / PostgreSQL | 157, 161 e 168 / 165 | 213 a 246 s | 317 a 327 s |
| 20 | WS 2022 | SQLite / PostgreSQL | 200 e 187 / 191 | 66 a 118 s | 152 a 191 s |
| 20 | WS 2025 | SQLite / PostgreSQL | 200, 169 e 194 / 200 | 72 a 205 s | 155 a 292 s |

Em todos os picos: **nenhuma execução perdida ou duplicada** e invariantes verificadas com a fila drenada. Com o limite dimensionado, nenhuma tentativa foi interrompida. Com 20 simultâneas em 4 vCPU, o agente ficou mais de 7 s sem confirmação do sinal de vida e encerrou suas tentativas por segurança (regra 3 da ADR-007). As proteções funcionaram, mas algumas execuções esgotaram as cinco tentativas, e o resultado variou entre rodadas. A proteção de capacidade é o limite global (DEC-63), não os tempos de lease.

### Teste longo (20 h, previsto 24 h)

WS 2022, carga mista, SQLite, 3 execuções simultâneas em malha fechada (CPU média de 73% a 79%). Previsto para 24 h, o teste foi **encerrado em 20 h** pelo limite de tempo da tarefa agendada que a PoC usa para os jobs no Azure (defeito de ferramenta C-10, corrigido). Os dados das 20 h estão completos:

| Medição | Hora 0–1 | Horas 2–19 | Tendência |
| --- | --- | --- | --- |
| Execuções por hora | 4.669 e 4.683 | 4.563 a 4.904 | Estável; 94.882 execuções no total |
| Despacho p95 (meta 2 s) | 100 ms | 100 a 101 ms | Estável; máximo de 1,27 s |
| Memória privada do core | 26 → 32 MB (aquecimento) | 31 a 34 MB | +0,14 MB/h depois do aquecimento |
| Memória privada do agente | 43 a 44 MB | 43 a 45 MB | Nenhuma |
| Memória do servidor | 18,3% | 18,6% a 19,5% | +0,2 GB em 20 h |
| Handles e threads do core e do agente | estáveis | estáveis | Nenhuma |

- **Nenhuma falha atribuível à plataforma:** das 94.882 execuções, 94.880 terminaram com sucesso; uma estava em andamento e outra falhou no instante em que o agendador encerrou os processos. Nenhuma tentativa foi interrompida.
- **Invariantes:** verificadas no banco ao fim, sem drenagem (os processos foram encerrados): INV-1, INV-2, INV-3 e INV-5 sem violação; a única marcação de INV-4 é a tentativa em andamento no encerramento.
- **Leitura:** o core cresceu cerca de 2 MB entre a hora 2 e a hora 20, dentro do tamanho padrão do cache de páginas do SQLite (2 MB por conexão), que enche à medida que o banco cresce. Não há crescimento contínuo relevante, mas a hipótese do cache não foi confirmada. O teste de 24 h no servidor de referência antes da 1.0 (DEC-67) confirma.

### Defeitos encontrados e corrigidos na PoC

| # | Defeito | Correção | Prova |
| --- | --- | --- | --- |
| C-5 | Sob CPU saturada, o core interrompia como "desconhecida pelo agente" uma tentativa em execução, e duas tentativas da mesma etapa rodavam juntas | Regra 8 revisada (DEC-62): número de sequência do despacho no sinal de vida; agente registra a tentativa ao receber o despacho | Teste novo falha no código antigo e passa no novo; rampas W1 até 87–90% de CPU nas três versões sem nenhuma interrupção |
| C-7 | A recusa de despacho (regra 9 da ADR-007) não estava implementada na PoC: uma recusa por lease vencida logo após a conexão falhava uma etapa não idempotente | Mensagem `DispatchRefused`; a etapa volta à fila sem contar a tentativa; tentativa ainda sem processo é recusada, não encerrada, quando a lease vence | Teste novo falha sem o tratamento no core e passa com ele |
| C-8 | Testes de recuperação dependiam de tempo: cortavam a rede quando o banco marcava a tentativa em execução, antes de o despacho chegar ao agente, ou usavam a lease de teste de 2 s | Testes passam a esperar pelo log do próprio agente e usam lease maior | Com o código final, 30/30 em todas as execuções: três no WS 2019, duas no WS 2022 e duas no WS 2025 |
| C-10 | Ferramenta da PoC: a tarefa agendada dos jobs no Azure tinha limite de 20 h e encerrou o teste de 24 h | Limite de 72 h | Teste longo registrado com 20 h |

### Observações

- **A máquina de Apoio pesa no resultado.** Com Apoio não burstable, o WS 2025 (mesma CPU da rodada preliminar) passou de 2 para 4 execuções mistas saudáveis.
- **Prioridade abaixo do normal para as etapas não ajudou.** No pico com limite 20: 148 contra 157 sucessos no WS 2019 e 199 contra 200 no WS 2025; vazão da W1 igual dentro de 2%. Não adotada (DEC-70); a prioridade fica como insumo da ADR-006.
- **SQLite e PostgreSQL empatam.** Diferença de até 2% em vazão e de dezenas de milissegundos em despacho; o banco nunca foi o gargalo (ADR-004).
- **Memória não limita.** Pico de 26% dos 16 GB na saturação; uma execução W1 usa cerca de 0,55 GB no p95 (rodada preliminar).

## Guia de dimensionamento

**Modelo.** Núcleos de CPU usados = `b + N × c × d`, com `N` execuções simultâneas, `c` os núcleos que uma execução ocupada usa, `d` o ciclo de trabalho (fração do tempo da execução usando CPU) e `b` o custo fixo do core, do agente e do sistema. Medido na rampa mista da rodada final (patamares 1 e 2):

| Versão | `c` (carga mista sintética, `d` = 1) | `b` |
| --- | --- | --- |
| WS 2019 | 1,30 núcleo | 0,08 núcleo |
| WS 2022 | 1,12 núcleo | 0,06 núcleo |
| WS 2025 | 1,27 núcleo | 0,15 núcleo |

Para a navegação (W1), `c` fica entre 1,5 e 1,7 núcleo.

**Execuções simultâneas a 85% de CPU,** `N = (0,85 × vCPU − b) / (c × d)` arredondado para baixo, com `c` = 1,3 e `b` = 0,15 (pior caso medido):

| Servidor | Carga mista sem espera (`d` = 1) | Carga mista com `d` = 40% (DEC-64) | Navegação (`c` = 1,6) com `d` = 30% |
| --- | --- | --- | --- |
| 4 vCPU, 16 GB | 2 | 6 | 6 |
| 8 vCPU, 32 GB | 5 | 12 | 13 |
| **16 vCPU, 32 GB (referência)** | **10** | **25** | **28** |
| 32 vCPU, 64 GB | 20 | 52 | 56 |

- **20 execuções mistas simultâneas** com `d` = 40% pedem `(20 × 1,3 × 0,4 + 0,15) / 0,85` = **12,4 vCPU**. O servidor de referência de 16 vCPU deixa cerca de 25% de folga para o custo do isolamento (DEC-66) e para a variação entre CPUs.
- **Memória:** cerca de 3 GB para o sistema, o core e o agente, mais 0,55 GB por navegação simultânea. Vinte navegações cabem em 16 GB; 32 GB dão folga para o sistema de arquivos e o antivírus.
- **Limite global padrão do instalador** (DEC-70): 1,25 execução por vCPU, até 20 (4 vCPU: 5; 8 vCPU: 10; 16 vCPU: 20). Para cargas de CPU contínua, como a W3 de dados, usar cerca de 0,6 por vCPU. O alerta de CPU acima de 85% sustentada (DEC-63) indica quando reduzir o limite.
- **Antivírus:** recomendar a exclusão dos diretórios de dados e de trabalho do core e do agente; na rodada preliminar, a exclusão reduziu a CPU em até 15%.

## Decisões tomadas com a PoC-01

| Decisão | Conteúdo |
| --- | --- |
| DEC-56, DEC-62, DEC-69 | ADR-007 aceita (protocolo e contrato de etapa), com as regras 4, 8 e 9 ajustadas pelas medições |
| DEC-61, DEC-68 | ADR-004 aceita: SQLite |
| DEC-63, DEC-64, DEC-70 | RNF-014: limite global dimensionado, servidor de referência de 16 vCPU e 32 GB, metas de latência mantidas |
| DEC-66, DEC-67 | Trilha A com a equipe; rodada final na quota disponível |
| DEC-71 | PoC encerrada; testes de falhas injetadas permanentes; AP-02 a AP-05 aprovados |

## O que fica em aberto

| Item | Responsável | Quando |
| --- | --- | --- |
| ADR-006 (isolamento), com o custo de partida e a prioridade dos processos de etapa | Equipe | Antes da implementação do agente |
| Rampa mista com 20 simultâneas e teste de 24 h no servidor de referência, com o mecanismo da ADR-006 | Equipe | Antes da 1.0 (DEC-67) |
| Ciclo de trabalho das automações reais dos primeiros adotantes (R-17) | Equipe | Com os primeiros adotantes |
| Latência de eventos em tempo real (ADR-009) e atraso de disparo de agenda: não medidos, porque o protótipo não tem esses componentes | Projeto | Com a implementação |
| Script de análise para o CI noturno (resumo por patamar e guia): não entregue; os números deste relatório foram calculados direto dos CSV da PoC | Projeto | Com o teste de carga do CI |
| Branches da PoC (`poc/poc-01-track-b`, `poc/poc-01-track-c`) | Mantenedores | Ficam como registro; nunca são integradas (DEC-50, DEC-71) |
