# Relatório do marco M1 — Núcleo de execução durável

**Estado:** Entregue em 06/11/2026. O CI do marco (DEC-90) passou na `main` em `91f4b0a`: `build` ([execução 63](https://github.com/Lbrums/automatos-core/actions/runs/42258778682)), com Linux, Windows Server 2022 e 2025, SDK Python, cadeia de suprimentos e cobertura combinada, e `docs` ([execução 98](https://github.com/Lbrums/automatos-core/actions/runs/42258784182)). A primeira execução, na `main` em `7e9b6dc`, falhou no Windows. Ela achou três defeitos do produto e dois de testes, corrigidos no #69 (seção 3). Essa `main` já inclui os primeiros PRs do M2 (#58 a #68).

**PRs:**

- documentação: #37 e #39 (pré-requisitos), #40 (DEC-88 e DEC-89) e #57 (DEC-90);
- máquinas de estados e fila: #41 e #42;
- validador de fluxo: #43, #44 e #45;
- protocolo agente–core: #46, #47 e #48;
- contrato de etapa e SDK: #49, #50 e #51;
- loja da execução, avaliador CEL, motor e despacho: #52, #53, #54 e #55;
- falhas injetadas: #56;
- limpeza: #38.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| CA-009.1 a CA-009.5, CA-004.1, CA-004.3 a CA-004.6, CA-023.1, CA-001.1 a CA-001.3 e CA-008.1 passam no Linux e no Windows Server 2022 e 2025 | **Cumprido.** Cada critério tem ao menos um teste com o seu nome, conferido pelo verificador de rastreabilidade. O CI do marco passou no Linux e no Windows Server 2022 e 2025 em `91f4b0a`, com 724 testes .NET (20 deles pulados no Windows por serem do transporte de desenvolvimento do Linux) |
| CA-012.2 e CA-012.3 (protocolo do agente) e CA-023.2 na parte do histórico de estados (DEC-84) | **Cumprido**, nas mesmas condições da linha anterior |
| A suíte de falhas injetadas não repete nenhuma etapa concluída | **Cumprido no Linux e no Windows Server 2022 e 2025** (CI do marco, depois do #69). O core roda como processo separado e é encerrado à força três vezes no meio de seis execuções de três etapas não idempotentes. Nenhuma etapa concluída roda de novo, e todas as execuções terminam com sucesso: 30 de 30 repetições depois da correção do #56. Antes da correção, cerca de 1 execução em 7 falhava por um defeito de reconciliação (seção 3) |

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Máquinas de estados de execução, etapa e tentativa (RF-023, DEC-79) | `src/AutomatRpa.Core.Orchestration/StateMachines`, com o histórico de estados (#41) |
| Fila com prioridade estrita e limite global (RF-008, parte) | `src/AutomatRpa.Core.Orchestration/Queue` e `src/AutomatRpa.Core.Scheduling/Dispatch/RunDispatcher.cs` (#42) |
| Protocolo agente–core em gRPC com TLS mútuo, sinal de vida, lease, ficha de posse, caixa de saída e reconciliação (ADR-007 Parte 1) | Contrato `automatrpa.agent.v1` (#37, DEC-88). Lado do core: `src/AutomatRpa.Core.Scheduling/Agents` (#46). Transporte: #47. Agente: `src/AutomatRpa.Agent` (#47, #48) |
| Contrato de etapa por stdin e stdout (ADR-007 Parte 2) | Esquemas em `schemas/` (#39, DEC-89). Lado do agente: `src/AutomatRpa.Agent/Steps` (#49). Conferência das saídas pelo manifesto (#51, CA-004.6) |
| Execução das etapas do SDK Python (RF-004, parte) | `sdk/python` e a suíte de conformidade, com SDK e sem SDK (#50, CA-004.1 e CA-004.2) |
| Carregador e validador de fluxo com sequência de etapas e expressões CEL (ADR-005, ADR-011) | `src/AutomatRpa.Flow`: carregador YAML restrito e validação estrutural (#43), fase semântica com CEL (#44), versões imutáveis e `validate` na CLI (#45), avaliação das expressões na execução (#53) |
| Certificados de teste gerados pelo próprio teste | `tests/AutomatRpa.Integration.Tests/CoreServer.cs` (#47) |
| Falhas injetadas (N5) | `tests/AutomatRpa.Integration.Tests/CoreRestartTests.cs` e `tests/AutomatRpa.Integration.CoreProcess` (#56) |
| Execução de ponta a ponta sem interface | Loja da execução (#52), motor (#54), despacho das etapas e laço de agendamento (#55), com testes de ponta a ponta sobre o transporte real, o agente e processos de etapa reais |

## 3. Desvios

- **O CI do marco atrasou e achou defeitos no Windows** (DEC-90). Até 05/11, o GitHub Actions recusava as execuções (`startup_failure`, por cobrança). Resolvida a cobrança, a primeira execução na `main` falhou no Windows Server 2022 e 2025, e as seguintes, no ramo do #69, acharam mais defeitos. Todos foram corrigidos no #69, cada um com um teste que falha sem a correção:
  - **Do produto, achados pelo Windows.** (1) O agente parava em vez de reconectar quando o core morria: no Windows, a escrita no *stream* falha com `IOException`, não com `RpcException`. (2) Uma tentativa cujo processo ainda iniciava não era informada como em andamento: um sinal de vida nessa janela levava o core a interromper a etapa (regra 8). Como o processo demora mais a iniciar no Windows, a janela é maior, e isso derrubava, de forma intermitente, o CA-009.1, o CA-011.6 e o RF-023.
  - **Do produto, achado também no Linux.** (3) As credenciais de agente e o hub de sessões usavam a mesma conexão SQLite com travas separadas, e duas transações podiam começar juntas. Agora há uma trava por conexão (`PlatformDatabase.Gate`).
  - **Dos testes.** A leitura de arquivos abertos pelo SQLite e a exportação do certificado de teste falhavam só no Windows.
  - **Lição.** Sem CI por PR, o Windows só é verificado no fechamento do marco. No M2 isso é mitigado pela DEC-93 (CI manual nos PRs com código só do Windows). Os componentes que ainda não usam a trava por conexão (auditoria do canal de administração, cofre, motor) devem adotá-la quando o host do core for montado.
- **Defeito de recuperação achado pelo N5 e corrigido no #56.** Se o core parava entre gravar uma tentativa e entregá-la, um despacho posterior fazia a regra 8 interromper uma etapa que nunca começou. A correção devolve à fila, num Hello, a tentativa que o agente nunca recebeu, como numa recusa (regra 9). A ADR-007 não cobre esse caso: a correção é uma **proposta** que espera a aprovação dos mantenedores. Com ela aprovada, uma frase entra na regra 8 da ADR-007 e no `agent-protocol.md`.
- **O host do core ainda é o esqueleto do M0.** O laço de agendamento, o canal dos agentes e o motor são montados pelos testes de integração e pelo processo de teste do N5, não pelo serviço instalado. A composição no host vem com a API, no M3.
- **Fora do M1, recusado ou adiado no código:**
  - blocos (`choose`, `parallel`, `foreach`, `try`) e a ação final são recusados pelo validador (M4);
  - o `retry` de uma etapa é aceito pelo validador, mas não aplicado: cada etapa tem uma tentativa. Fica para o M4, com o RF-003; a recomendação no #54 é o validador recusá-lo até lá;
  - credenciais não são entregues às etapas (cofre, M2).
- **N5 parcial.** Há só o encerramento forçado de fora. Os pontos de injeção dentro do core, a outra metade da Q-TS.4, ainda não existem.
- **Lacuna conhecida.** Depois de um reinício do core, um agente que nunca reconecta não é dado como perdido: o silêncio só é medido em memória, a partir da sessão. Pertence ao caminho de perda do agente (CA-009.2) e precisa considerar `agents.last_seen_at` na partida.
- **Valores padrão propostos, sem documento que os fixe**, à espera de decisão nos PRs:
  - limites do CEL: 100 000 nós avaliados e resultado de 1 MiB (#53);
  - prazo padrão de uma etapa: 1 h (#54);
  - prazo do sinal de vida da etapa: 30 s; tolerância do cancelamento: 10 s (#55);
  - regra de compatibilidade de `agent_version`, limite de repetição da etapa idempotente interrompida e credencial vencida tratada como revogada (#46);
  - execução sem `run.db` e erros da plataforma gravados como código (#52).
- **Datas e horas produzidas por expressões saem em UTC** e perdem o fuso nomeado. A proposta no #53 é corrigir no M4, com os calendários.
- **CI por PR retirado** (DEC-90) a partir do #57, para economizar minutos do GitHub Actions. Em cada PR, os passos do Linux rodam localmente.

## 4. Medições

Os números do Linux são da `main` em `00c7cfe`, medidos neste ambiente, salvo onde indicado. O CI do marco é da `main` em `91f4b0a`.

| Medida | Valor |
| --- | --- |
| Testes .NET | 602 no fim do M1, todos passando no Linux (M0: 27). No CI do marco, em `91f4b0a` (com o início do M2): 724, todos passando no Linux e no Windows Server 2022 e 2025, com 20 pulados no Windows (transporte de desenvolvimento do Linux) |
| Testes do SDK Python | 60, com 100% de cobertura de linhas (piso de 70%). Ruff e mypy estrito sem achados |
| Cobertura das linhas alteradas no M1 | 95,7% (2 979 de 3 112), desde o fechamento do M0 (`2c40bdd`) |
| Cobertura por módulo | Orquestração: 97,8% de linhas e 87,9% de ramos. Agendamento: 95,8% e 85,6%. Fluxo: 93,2% e 82,9%. Agente: 95,2% e 82,2%. Persistência: 97,5% e 83,3%. Todos acima dos pisos da DEC-82 |
| Avaliação de uma expressão CEL | p99 de cerca de 240 µs (#53) |
| N5: core encerrado à força três vezes, seis execuções | Cerca de 9 s por rodada. 30 de 30 rodadas sem falha depois da correção; cerca de 1 em 7 com falha antes |
| Duração do CI por PR, até o #55 | Cerca de 3,5 min por rodada completa |
| Duração do CI do marco (`build`) | Cerca de 4 min (execução 63) |
| Cadeia de suprimentos | Licenças NuGet e Python aceitas; gitleaks 8.30.1 sem achados nos 27 commits do M1 e na árvore |

## 5. Tamanho

O plano estimava de 6 a 8 semanas para duas pessoas. O M1 foi implementado em pouco mais de um dia, de 04/11 a 05/11/2026, por um agente de IA, com revisão e merge dos mantenedores. Como no M0, esse ritmo não vale para uma equipe humana, e o M2 tem código que só pode ser verificado no Windows. A recalibração dos tamanhos prevista para depois do M1 (Q-E6.4, DEC-86) fica com os mantenedores. Este relatório não a decide.

## 6. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O mapa da documentação e o `CLAUDE.md` ainda diziam "próximo passo: o M1" | Corrigido neste PR |
| A regra 8 da ADR-007 não diz o que fazer com um despacho que o agente nunca recebeu | Proposta no #56, à espera dos mantenedores (seção 3) |
| A Estratégia de testes, seção 5, ainda tem a linha da execução noturna na `main`, que nunca foi criada no GitHub Actions e não combina com a DEC-90 | Em aberto: os mantenedores decidem se a noturna continua prevista ou se o fechamento do marco a substitui |
| A Estratégia de testes, seção 4, ainda dá como "a confirmar" se os executores hospedados do Windows servem ao N3 (Q-TS.8) | Continua em aberto: depende do primeiro código de isolamento, no M2 |
| O verificador de rastreabilidade com `M1` fechado em `eng/milestones.json` | Conferido: todo critério de saída do M1 tem teste, e os testes de arquitetura passam |

## 7. Antes e durante o M2

- **Pré-requisitos:** a ADR-013, do canal de administração local, já está aceita (DEC-85). O M2 não tem documento pendente da seção 6 do Plano de entregas.
- **Risco da DEC-90 no M2.** Job Objects, contas de vaga, integridade baixa e regras de firewall só existem no Windows e não podem ser verificados neste ambiente Linux. Sem CI por PR, um erro nesse código só aparece no fechamento do marco. Uma alternativa é disparar o CI à mão nos PRs do M2 que tocam o módulo de plataforma do Windows. A decisão é dos mantenedores.
- **Decisões pendentes** que afetam o M2: credencial vencida tratada como revogada (#46) e a proposta da reconciliação (#56).
