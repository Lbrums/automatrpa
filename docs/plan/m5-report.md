# Relatório do marco M5 — Agenda, calendários, monitoramento e notificações

**Estado:** Entregue em 28/11/2026. O código do marco entrou na `main` pelo PR #123 (*merge* `447c96c`). O CI do marco (DEC-90, DEC-111) passou na cabeça desse PR (`6238fc7`), com base no fechamento do M4 (`5f1b285`): `build` ([execução 129](https://github.com/Lbrums/automatrpa/actions/runs/46089519012)), com Linux, Windows Server 2022 e 2025, SDK Python, interface web, cadeia de suprimentos e cobertura combinada. O `docs` passou na cabeça anterior (`2d5738e`, [execução 111](https://github.com/Lbrums/automatrpa/actions/runs/46088901556)); a única mudança posterior em Markdown, `web/README.md`, passou no `markdownlint-cli2` local. Versão pré-lançamento **0.3** (Q-E6.5, DEC-46), sem garantia de compatibilidade e sem publicação.

**Issues do marco:** #118 (calendários), #119 (agendas), #120 (histórico, métricas, saúde e e-mail), #121 (telas de operação) e #122 (aceite, carga de referência e fechamento).

**PRs do marco:** #123 (todo o código e a documentação do marco) e o PR de fechamento, com este relatório e o M5 em `eng/milestones.json`.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-007.1 a 6, com as viradas de horário de verão | **Cumprido** (`FireCalculatorTests`, `SchedulerTests`, `FlowRoutesTests.Schedules`: sequência de disparos de cada regra, quatro viradas por seis tipos de regra, reinício sem disparo duplo, sobreposição, disparos perdidos da DEC-29, agenda pausada) |
| Passam CA-022.1 a 4 | **Cumprido.** N-ésimo dia útil e políticas de dia não útil (`FireCalculatorTests`, `SchedulerTests`), feriados móveis de 2020 a 2031 (`BrazilianHolidaysTests`), recálculo dos próximos disparos ao incluir ou remover feriado (`CA_022_4_adding_a_holiday_recalculates_the_next_fires_of_the_schedules_that_use_the_calendar`) |
| Passam CA-015.1 a 7 | **Cumprido.** CA-015.1 com carga de referência: `CA_015_1_under_the_reference_load_95_percent_of_the_transitions_reach_the_clients_within_5_seconds`. CA-015.5 ponta a ponta com agente real e SMTP com STARTTLS. CA-015.6: métricas iguais às contagens de `GET /runs`. Demais em `RunRoutesTests`, `NotificationTests` e nos testes da interface |
| Passam CA-016.1 a 5 | **Cumprido.** Varredura das chamadas da interface contra o OpenAPI e dos textos fixos (`web/tests/contract-scan.test.ts`), recusa pela API de ação oculta (`CA_016_2_...`), CSP (`CA_016_4_...`), axe-core em todas as telas novas (`CA_016_5_...`) |
| Versão 0.3 (Q-E6.5) | **Pendente de ação humana:** este ambiente não consegue enviar etiquetas (HTTP 403). A `v0.3.0` vai no *merge* do fechamento, junto com a `v0.2.0` (`5f1b285`) e, se desejado, a `v0.1.0`, sem release |

O verificador de rastreabilidade (`TraceabilityTests`) confere, com o M5 em `eng/milestones.json`, que todo critério da saída tem teste com o seu nome.

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Agendas com fusos nomeados e disparos perdidos (RF-007, DEC-29) | `src/AutomatRpa.Core.Scheduling/Schedules/` (`Recurrence`, `CronExpression`, `FireCalculator`, `Scheduler`, `ScheduleStore`); esquema `schemas/recurrence/v1.schema.json`; rotas `/schedules` (`ScheduleRoutes.cs`); DEC-127 |
| Calendários de dias úteis (RF-022) | `src/AutomatRpa.Core.Configuration/Calendars.cs`, `BrazilianHolidays.cs`; contrato `IBusinessCalendars`; funções `calendar.*` nas expressões; rotas `/calendars`; DEC-125 |
| Histórico, filtros, métricas, saúde e notificação por e-mail (RF-015, DEC-43, DEC-44, RNF-006) | `src/AutomatRpa.Core.Scheduling/Notifications/` (fila de saída, envio SMTP só com TLS), `MonitoringRoutes.cs` (`/metrics`, `/health`), filtro `schedule` em `GET /runs`, regras por fluxo, `/settings/notifications/mail`; DEC-126 |
| Telas de operação da interface (RF-016) | `web/src/pages/`: histórico com filtros, agendas, calendários, detalhe da tentativa, saúde e métricas, regras de notificação |

O diagrama somente leitura do fluxo (DEC-43) já estava no detalhe da execução desde o M3.

## 3. Desvios

- **Decisões provisórias do marco**, tomadas pela opção mais conservadora coerente com os documentos aceitos e registradas para a confirmação dos mantenedores: **DEC-125** (calendários, carga nacional e CSV), **DEC-126** (correio, métricas e saúde) e **DEC-127** (formato da regra de recorrência, que a seção 8 da Especificação da API dava como pendente, e regras do agendador).
- **Rotas novas além da Especificação da API**, todas registradas na seção 4 dela e no OpenAPI: `POST /calendars/{id}/seed`, `GET, PUT /flows/{id}/notifications`, `GET, PUT, DELETE /settings/notifications/mail` e o filtro `schedule` de `GET /runs`.
- **Grupos do AD nas regras de notificação** são recusados com 422 até o M7, que traz o AD.
- **Interface:** só o catálogo pt-BR (RNF-017); a tabela de papéis da interface copia a da Especificação e serve só para esconder ações, a API decide; o editor de regras de notificação pede o id do usuário quando quem edita não tem `users.manage`; as telas de agendas e calendários não usam o canal de eventos.
- **Carga de referência:** o CA-015.1 roda no CI do Linux (40 execuções em 10 vagas, 5 clientes de eventos). No Windows ele é pulado como o resto da classe, que depende do transporte de desenvolvimento do canal de administração. O servidor de referência (16 vCPU, DEC-70) continua uma ação humana.

## 4. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 1 450 no CI do marco, 0 falhas. Linux: 1 398 passam, 52 pulados (só do Windows). Windows Server 2025: 1 172 passam, 278 pulados (transporte de desenvolvimento do Linux); mais 22 testes de vagas como SYSTEM. Windows Server 2022 também verde. M4: 1 279 |
| Interface web | 129 testes Vitest, 10 Playwright com axe-core; tamanho 207 KB comprimido (limite 300 KB); job `web` verde |
| SDK Python | Job `python-sdk` verde no Linux e no Windows Server 2025 |
| Cobertura das linhas alteradas no M5 | 93,0% (2 304 de 2 477), desde o fechamento do M4 (`5f1b285`), com Linux e Windows somados (mínimo 88,2%) |
| Cobertura por módulo (CI do marco) | Agendamento: 94,0%. Configuração: 96,1%. Host do core: 92,7%. Orquestração: 93,7%. Fluxo: 94,7%. Plataforma Windows: 79,0%. Todos acima dos pisos da DEC-82 |
| Carga CA-015.1 (Linux local) | 3 000 avisos: p50 88 ms, p95 102 ms, máximo 410 ms (limite 5 s) |
| Cadeia de suprimentos | Sem dependência nova (NodaTime 3.3.3 passou a referência direta do agendamento, já estava no grafo); licenças e auditorias sem achados; gitleaks sem achados; OpenAPI sem erro |
| Achados do CI | A primeira execução falhou pelo aviso CA1859 num teste de calendário (o SDK local tinha o aviso rebaixado) e pela tabela da DEC-126, quebrada por um `\|` num trecho de código; ambos corrigidos em `2d5738e` |

## 5. Compatibilidade

- Windows Server 2022 e 2025: CI do `build`. Windows Server 2019: suportado, sem teste automatizado (DEC-87). Linux: plataforma de desenvolvimento (DEC-45).
- Protocolo `automatrpa.agent.v1` e contrato de etapa: sem mudança.
- API pública `v1`: rotas novas `/calendars`, `/schedules`, `/metrics`, `/health`, `/flows/{id}/notifications`, `/settings/notifications/mail`; `email` opcional no usuário. A 0.3 é pré-lançamento, sem garantia (DEC-46).

## 6. Riscos

- **T-13 e RNF-002 (e-mail):** o SMTP só sai com TLS 1.2 ou 1.3, certificado conferido pelo nome, AUTH só dentro do TLS; a senha fica no cofre, é liberada ao core com auditoria e zerada a cada passagem. Sem teste ainda contra um servidor SMTP real da organização.
- **R-15:** o agendador grava a execução e o disparo na mesma transação, guardado pela versão da agenda; o reinício sem disparo duplo tem teste. Os testes de falha seguem permanentes.
- **R-11:** o repositório continua privado; nada foi publicado.

## 7. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O formato da regra de recorrência estava pendente na Especificação da API | DEC-127, provisória, com esquema publicado |
| A configuração do servidor de correio não tinha rota nem chave | DEC-126, provisória, com `/settings/notifications/mail` |
| `GET /users` exige `users.manage`, e quem edita regras de notificação pode não tê-lo | Registrado; a tela aceita o id do usuário |
| O `CLAUDE.md`, o mapa da documentação e o registro de continuidade diziam que o M5 é o próximo | Corrigidos no PR de fechamento |

## 8. Conclusão

O critério de saída do M5 está cumprido e comprovado pelo CI do marco (seções 1 e 4), e o M5 está em `eng/milestones.json`. Continuam com os mantenedores:

- as decisões provisórias DEC-120 a DEC-127;
- as etiquetas `v0.2.0` e `v0.3.0`;
- a divergência dos códigos de pré-condição;
- as ações humanas da missão: limite de gasto no Azure, servidor de referência, Windows Server 2019 e instalação por pessoa externa.
