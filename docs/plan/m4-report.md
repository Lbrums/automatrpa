# Relatório do marco M4 — Linguagem de fluxo e dados completos

**Estado:** Entregue em 27/11/2026. O código do marco entrou na `main` pelo PR #116 (*merge* `c7ba515`). O CI do marco (DEC-90, DEC-111) passou na cabeça desse PR (`b27ae0c`), com base no fechamento do M3 (`8c49fd2`): `build` ([execução 124](https://github.com/Lbrums/automatrpa/actions/runs/46007631602)), com Linux, Windows Server 2022 e 2025, SDK Python, interface web, cadeia de suprimentos e cobertura combinada, e `docs` ([execução](https://github.com/Lbrums/automatrpa/actions/runs/46005995201)). Versão pré-lançamento **0.2** (Q-E6.5, DEC-46), sem garantia de compatibilidade e sem publicação.

**Issues do marco:** #111 (blocos, políticas e retomada), #112 (fila por fluxo e espera máxima), #113 (variáveis persistentes), #114 (configuração, retenção, tabelas e artefatos), #115 (aceite, agente ausente após reinício, fuso nomeado e fechamento).

**PRs do marco:** #116 (todo o código e a documentação do marco) e o PR de fechamento, com este relatório e o M4 em `eng/milestones.json`.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-001.1 a 6 | **Cumprido.** Cada critério tem teste com o seu nome (`FlowLanguageTests`, `EvaluatorTests`, `CliValidateTests`, `FlowRoutesTests`) |
| Passam CA-002.1 a 6 | **Cumprido** (`BlockEngineTests`: `choose`, `parallel`, `foreach`, `try`, `stop`, subfluxo, `finally`, retomada pelo mesmo caminho) |
| Passam CA-003.1 a 6 | **Cumprido** (`BlockEngineTests`, `StepConformanceTests`: retentativa com intervalo, categorias, prazo da etapa e da execução, mensagens mascaradas) |
| Passam CA-008.1 a 7 | **Cumprido** (`RunQueueTests`, `RunRoutesTests`, `FlowRoutesTests`: prioridade, limite por fluxo, políticas `allow`, `queue` e `drop`, espera máxima, fila que sobrevive ao reinício) |
| Passam CA-010.1 a 6 | **Cumprido.** CA-010.3 ponta a ponta: `CA_010_3_a_table_written_with_the_sdk_above_the_message_limit_reaches_the_run_store_end_to_end` (gRPC com mTLS, etapa do SDK, 30 000 linhas). CA-010.5: `RetentionTests`. CA-010.6: `CA_010_6_changing_a_configuration_needs_the_administrator_and_is_audited` |
| Passam CA-028.1 a 6 | **Cumprido** (`FlowStateTests` e `StateRoutesTests`; CA-028.6 com a correção auditada sem o valor) |
| Versão 0.2 (Q-E6.5) | **Cumprido:** etiqueta `v0.2.0` no *merge* do fechamento, sem release de produção |

O verificador de rastreabilidade (`TraceabilityTests`) confere, com o M4 em `eng/milestones.json`, que todo critério da saída tem teste com o seu nome.

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Blocos `choose`, `parallel`, `foreach`, `try`, `stop`, `finally` e subfluxo (RF-002, DEC-19, DEC-20, DEC-58) | `src/AutomatRpa.Core.Orchestration/Runs/RunEngine.cs`, `FlowTree.cs`; DEC-120 |
| Políticas de erro, retentativas, tempo limite e retomada manual (RF-003, CA-009.6) | `RetryPolicy.cs`, `StepRetries`, `run.timeout`, `run.on_failure.retry_run`; cancelamento de execução em andamento pelo despachante (`StepDispatcher`, pendência do M3) |
| Dados entre etapas, arquivos, `run.db` e retenção em três níveis (RF-010, DEC-79) | Valores de configuração `config.<nome>` (`src/AutomatRpa.Core.Configuration/ConfigValues.cs`, rotas `/configs` e `/settings`); expurgo `RunPurge` no laço de manutenção do core (DEC-123); tabelas e artefatos pela chamada `PutAttemptFile` do `automatrpa.agent.v1`, carregados no `run.db` e registrados (`AttemptFileIntake`, `RunStoreFiles`, `AttemptFileCollector` no agente; DEC-124) |
| Limites por fluxo e espera máxima (RF-008) | `RunQueue` com `flow_settings`, `GET, PUT /flows/{id}/settings`; DEC-122 |
| Variáveis persistentes (RF-028) | `src/AutomatRpa.Core.Orchestration/State/FlowState.cs`; `StepResult.state_json`; `ctx.set_state` no SDK; `state.globals` no esquema `automatrpa/flow/v1`; rotas `/state/variables`; DEC-121 |

Também no marco:

- **Lacuna herdada do M1 fechada:** um agente que não volta depois de um reinício do core é dado como perdido e as tentativas dele são interrompidas (CA-009.2); o agente sem tentativas que o banco dava como conectado passa a desconectado (`AgentSessionHub.LoseAbsent`).
- **Fuso nomeado (DEC-92 item 6, RNF-007):** uma data e hora que sai inalterada de uma expressão mantém o fuso IANA do RFC 9557; uma calculada continua em UTC. A aritmética no fuso e os calendários são do RF-022 (M5).

## 3. Desvios

- **Decisões provisórias do marco**, tomadas pela opção mais conservadora coerente com os documentos aceitos e registradas para a confirmação dos mantenedores: **DEC-120** (execução dos blocos e padrões do motor), **DEC-121** (gravação do estado persistente, que nenhum documento especificava, com o campo compatível `state_json = 10` e o membro `state.globals` do esquema do fluxo), **DEC-122** (fila por fluxo), **DEC-123** (configuração e retenção) e **DEC-124** (tabelas e artefatos de uma tentativa, com a chamada compatível `PutAttemptFile`).
- **Existência do subfluxo conferida na execução, não na publicação** (DEC-120 item 4): conferir na publicação faria a validação local da CLI divergir da publicação (CA-001.3).
- **Códigos de pré-condição:** as rotas seguem a seção 2.5 da Especificação da API (`concurrency.stale`, `concurrency.required`); `api-security.md` ainda cita `precondition.failed` e `precondition.required`. A divergência já existia e fica para os mantenedores.
- **Fora do M4, registrado na DEC-124:** tabelas e artefatos como entrada de etapas seguintes (falta o *download* pelo agente; o valor chega às expressões e às saídas do fluxo), carga de `list<table>` no `run.db`, leitura pelo agente dos limites do Welcome e limpeza das pastas de tentativas que nunca devolvem resultado (hoje no expurgo da execução).
- **`GET /settings` e `PUT /settings/{key}`** entregam só as três chaves de retenção; limites, prazos e autoaprovação ficam para os marcos que os usam.
- **Listas sem paginação:** `GET /configs` e `GET /state/variables` devolvem `items` sem cursor.

## 4. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 1 279 no CI do marco, 0 falhas. Linux: 1 227 passam, 52 pulados (só do Windows). Windows Server 2022 e 2025: 1 021 passam, 258 pulados (transporte de desenvolvimento do Linux). M3: 1 132 |
| Interface web | Tipos, lint, cliente gerado do OpenAPI (rotas novas incluídas), testes, CSP e tamanho, Playwright com axe-core: job `web` verde |
| SDK Python | `ruff`, `mypy` estrito e `pytest` no Linux e no Windows Server 2025; cobertura 99% (mínimo 70%) |
| Cobertura das linhas alteradas no M4 | 92,1% (2 873 de 3 119), desde o fechamento do M3 (`8c49fd2`), com os relatórios do Linux e do Windows somados (mínimo 88,2%) |
| Cobertura por módulo (CI do marco) | Plataforma Windows: 79,0%. Agente: 90,9%. CLI: 91,6%. Host do core: 93,3%. Orquestração: 93,0%. Agendamento: 95,2%. Fluxo: 94,5%. Todos acima dos pisos da DEC-82 |
| Cadeia de suprimentos | Sem dependência nova; licenças NuGet, Python e npm aceitas; auditorias sem vulnerabilidade; gitleaks 8.30.1 sem achados; OpenAPI sem erro de *lint* |
| Duração do `build` | Cerca de 14 min (execução 124) |
| Achado do CI no Windows | Na primeira execução (46005990113), um teste do *outbox* do agente falhou no Windows Server 2022 e 2025: o próprio teste abria um segundo `AgentStateStore` na mesma pasta, que varre os arquivos de um resultado ainda não gravado. Corrigido no teste (`b27ae0c`); o produto abre uma só loja por pasta |

## 5. Compatibilidade

- Windows Server 2022 e 2025: CI do `build`. Windows Server 2019: suportado, sem teste automatizado (DEC-87). Linux: plataforma de desenvolvimento (DEC-45).
- Protocolo `automatrpa.agent.v1`: só acréscimos compatíveis (`StepResult.state_json`, `files`, `artifacts_json`, `spilled_outputs`, `Limits.max_attempt_file_bytes`, `max_attempt_files_bytes`, chamada `PutAttemptFile`), registrados em `agent-v1.fields.txt`.
- Contrato de etapa: `result.state` opcional em `step-protocol/v1`; esquema `automatrpa/flow/v1` com `state.globals` opcional.
- API pública `v1`: rotas novas `/flows/{id}/settings`, `/configs`, `/settings` e `/state/variables`. A 0.2 é pré-lançamento, sem garantia (DEC-46).

## 6. Riscos

- **R-15:** a N5 e os testes do motor cobrem os blocos novos, a retomada e o agente ausente após reinício; seguem permanentes.
- **R-11:** o repositório continua privado; nada foi publicado.
- **Arquivos de tentativa são entrada não confiável (T-09):** regra de caminho conferida no agente e no core, nomes dados pela plataforma, tamanho e SHA-256 conferidos antes de guardar, cada célula de tabela conferida contra o tipo; limites de 1 GiB por arquivo e por tentativa (DEC-124). Sem teste ainda sob contas de vaga no Windows com arquivos grandes.

## 7. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| A gravação do estado persistente (RF-028) não estava em nenhum contrato | DEC-121, provisória |
| O tráfego de tabelas e artefatos entre agente e core (Q-AG.1) não tinha mensagem no protocolo | DEC-124, provisória, com acréscimo compatível |
| A DEC-92 item 6 pede o fuso nomeado no M4 "com os calendários", mas o Plano de entregas põe os calendários no M5 | Fuso preservado no M4 para valores que passam inalterados; aritmética no fuso e calendários no M5 |
| `api-security.md` e a Especificação da API divergem nos códigos de pré-condição | Código segue a Especificação; divergência registrada para os mantenedores |
| O `CLAUDE.md`, o mapa da documentação e o registro de continuidade diziam que o M4 é o próximo | Corrigidos no PR de fechamento |

## 8. Conclusão

O critério de saída do M4 está cumprido e comprovado pelo CI do marco (seções 1 e 4), e o M4 está em `eng/milestones.json`. Continuam com os mantenedores as decisões provisórias DEC-120 a DEC-124, a divergência dos códigos de pré-condição e as ações humanas da missão (limite de gasto no Azure, servidor de referência, Windows Server 2019, instalação por pessoa externa).
