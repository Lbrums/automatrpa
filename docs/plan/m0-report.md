# Relatório do marco M0 — Fundação do código e do CI

**Estado:** Entregue em 04/11/2026, com os desvios da seção 3. O fechamento do marco é registrado em `eng/milestones.json` no mesmo PR deste relatório, que pede a aprovação dos mantenedores (Plano de entregas, seção 8).
**PRs:** #29 (solução e regras de módulos), #30 (persistência e migrações), #31 (rastreabilidade e cobertura), #32 (cadeia de suprimentos) e #34 (DEC-87). O #31, o #32 e o #34 chegaram à `main` pelo #35. O #33 (execução noturna no Windows Server 2019) foi fechado sem merge pela DEC-87.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Um PR de exemplo é bloqueado por cada verificação do N0 | **Cumprido nas verificações que já se aplicam**, com as provas feitas localmente e descritas em cada PR. Cada uma das violações abaixo foi recusada: referência proibida entre módulos; código específico do Windows fora do módulo de plataforma; teste que cita um critério inexistente; marco fechado com critério sem teste; cobertura zerada; licença GPL; tokens falsos. A formatação e as advertências de compilação (tratadas como erro) bloqueiam o build por construção. Não se abriu um PR de exemplo para cada caso (seção 3) |
| O esquema sobe vazio no Windows Server 2022 e 2025 (DEC-87) | **Cumprido.** Os testes de migração passam no CI nas duas versões e no Linux, a cada PR. No 2019, as duas execuções manuais no Azure também passaram (27 de 27 testes), antes da DEC-87 |
| O verificador de rastreabilidade roda | **Cumprido.** Ele roda em todo PR, dentro dos testes, e falha nos casos previstos pela Estratégia de testes, seção 7 |

O M0 não tem critérios de aceitação de requisito: os primeiros são do M1.

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Estrutura de módulos com verificação automática de dependências (RNF-020) | `eng/modules.json` e `tests/AutomatRpa.Architecture.Tests` (#29) |
| N0 completo (RNF-012, RNF-019) | Formatação, analisadores, advertências como erro, regras de módulos e de plataforma (#29), licenças, vulnerabilidades, segredos e lint do OpenAPI (#32). Parcial: ver a seção 3 |
| Linux, Windows Server 2022 e 2025 por PR | `.github/workflows/build.yml` (#29) |
| Windows Server 2019 na noturna | Retirado pela DEC-87 (#34). O roteiro validado fica na branch `m0/nightly-ws2019` |
| Verificador de rastreabilidade | `tests/AutomatRpa.Architecture.Tests/TraceabilityTests.cs` e `eng/milestones.json` (#31) |
| Cobertura das linhas alteradas | `eng/coverage_gate.py` e o job `coverage` (#31), com os pisos por módulo da DEC-82 |
| Esqueleto do módulo de persistência com as migrações do `platform.sql` (DEC-79) | `src/AutomatRpa.Core.Persistence` (#30). A migração 1 é o próprio `docs/architecture/schema/platform.sql`, embutido no build |

## 3. Desvios

- **Windows Server 2019 sem testes automatizados** (DEC-87). Ele continua suportado (DEC-45). O risco aceito é um defeito que só aparece no 2019.
- **N0 parcial.** Ficam para quando houver o que verificar:
  - a conferência do vocabulário dos esquemas publicados (ADR-011), com o primeiro esquema do produto, no M1;
  - `tsc`, ESLint, Ruff e mypy, com o primeiro código da interface (M3) e do SDK (M1).
- **Provas do N0 feitas localmente**, e não com PRs de exemplo abertos e fechados no GitHub. Elas estão descritas, com a saída real, em cada PR.
- **Renomeação do repositório para `automatrpa`** (DEC-84): adiada pelos mantenedores. O M0 começou antes dela.
- **Executor de testes.** Os testes rodam no Microsoft Testing Platform, e não no VSTest, porque o SDK do .NET 10 não roda mais o xUnit v3 pelo VSTest. A cobertura usa o `coverlet.MTP`, do mesmo projeto coverlet da DEC-82.
- **Auditoria do NuGet** em todas as severidades, mais estrita que o mínimo do RNF-012, que pede bloquear só as críticas.
- **PRs empilhados.** O #31, o #32 e o #34 foram mesclados nas branches intermediárias, porque o GitHub não os reapontou. O conteúdo chegou à `main` sem mudança pelo #35. A partir do M1, cada PR sai direto da `main`.

## 4. Medições

| Medida | Valor |
| --- | --- |
| Testes | 27, todos passando no Linux, no Windows Server 2022 e no 2025 (e no 2019, nas duas execuções manuais) |
| Cobertura das linhas alteradas no M0 | 96,4% (108 de 112) |
| Cobertura por módulo com código | Persistência: 95,7% de linhas e 78,6% de ramos. Hosts: 100% de linhas e 80% de ramos |
| Duração do CI por PR | Cerca de 1 min no Linux e de 1 a 1,5 min no Windows. Cobertura: menos de 10 s. Cadeia de suprimentos: cerca de 1 min |
| Dependências NuGet resolvidas | 34, todas MIT ou Apache-2.0, sem vulnerabilidade conhecida |
| Execução manual no Windows Server 2019 (Azure) | De 20 a 25 min por execução, com criação e remoção da VM |

## 5. Tamanho

O plano estimava de 2 a 3 semanas para duas pessoas. O M0 foi implementado num dia, por um agente de IA com revisão e merge dos mantenedores. Esse ritmo não vale para os marcos seguintes, que têm lógica de domínio, testes no Windows e revisão humana mais longa. A recalibração continua prevista para depois do M1 (DEC-86).

## 6. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O mapa da documentação e o `CLAUDE.md` ainda diziam "próximo passo: o M0" | Corrigido neste PR |
| A Estratégia de testes (seção 4) ainda dá como "a confirmar" se os executores hospedados do Windows servem ao N3 | Continua em aberto: depende do primeiro código de isolamento, no M2 (Q-TS.8) |
| A lista de comandos do `CLAUDE.md`, seção 8, cobre todos os portões do CI | Conferido; nada a mudar |
| O verificador de rastreabilidade lê os critérios de saída do Plano de entregas. Todo critério da especificação está num marco | Conferido pelo próprio verificador, que passa |

## 7. Pré-requisitos do M1 (Plano de entregas, seção 6)

- Esquema `.proto` versionado do protocolo entre agente e core, a partir da ADR-007 e da Trilha B.
- Manifesto do tipo de etapa e esquema das saídas tipadas (RF-004).

Os dois são documentação da Etapa 5 e entram como os primeiros PRs do M1, antes do código que depende deles.
