# Plano de entregas por marcos (Etapa 6)

**Estado:** Aceito em 03/11/2026 (DEC-83). Os mantenedores aprovaram as recomendações das questões Q-E6.1 a Q-E6.9 (seção 9) e escolheram um repositório único para o produto (Q-E6.6). A equipe é de duas pessoas (Q-E6.4, DEC-86): os tamanhos seguem como ordem de grandeza para duas pessoas, sem datas. A Revisão de coerência da Etapa 7 acrescentou critérios de saída aos marcos (DEC-84).
**Fontes:**

- Relatório de Descoberta: escopo da v1, critérios para publicar e as etapas 5 a 7;
- Especificação de Requisitos: prioridades e critérios de aceitação;
- ADR-001 a ADR-012;
- Modelo de dados (DEC-79), Especificação da API (DEC-80), Estratégia de testes (DEC-82) e Arquitetura v0;
- relatórios dos PoC-01 a PoC-08.

## 1. Objetivo

A Etapa 6 transforma os requisitos aprovados num plano de entregas por **marcos verificáveis**. Cada marco tem:

- um objetivo que se demonstra;
- os requisitos que entrega;
- os pré-requisitos (decisões e documentos que precisam estar aceitos antes);
- um critério de saída medido por testes automatizados no CI, com os nomes dos critérios de aceitação (Estratégia de testes, seção 7).

O plano também define o que é o **protótipo** do produto: o marco M3, a primeira instalação ponta a ponta no Windows Server (seção 3).

## 2. Situação das etapas

| Etapa | Situação em 03/11/2026 |
| --- | --- |
| 1. Descoberta e 2. Requisitos | Concluídas (20/10/2026) |
| 3. Concepção e 4. Decisões | ADR-001 a ADR-013 aceitas; PoC-01 a PoC-09 concluídos; Modelo de dados e API aceitos |
| 5. Documentação técnica completa | Em parte. O que falta está na seção 6 e entra como pré-requisito do marco que precisa dele (Q-E6.2) |
| 6. Plano de entregas | Este documento |
| 7. Revisão de coerência | Rodada completa antes do M0 feita em 04/11/2026 (DEC-84); uma revisão curta no fim de cada marco (Q-E6.2) |

## 3. Marcos

Os marcos são sequenciais: cada um parte do anterior e termina com o CI verde no critério de saída. Um marco só fecha quando os critérios de aceitação listados rodam e passam nas plataformas indicadas. O marco que não fecha não é declarado entregue.

O tamanho é uma ordem de grandeza para a equipe de duas pessoas em tempo integral (Q-E6.4, DEC-86). Ele será recalibrado depois do M1, com a velocidade medida.

### M0 — Fundação do código e do CI

- **Objetivo.** Repositório de produto com a solução .NET 10 dividida nos módulos do Modelo de dados e da Arquitetura v0, e o CI da Estratégia de testes funcionando antes da primeira funcionalidade.
- **Entrega:**
  - estrutura de módulos com a verificação automática de dependências (RNF-020);
  - N0 completo (RNF-012, RNF-019);
  - executores Linux, Windows Server 2022 e 2025 por PR;
  - verificador de rastreabilidade dos critérios de aceitação;
  - cobertura das linhas alteradas;
  - esqueleto do módulo de persistência com as migrações do `platform.sql` (DEC-79).
- **Pré-requisitos:** revisão de coerência da Etapa 7. O código fica no repositório único, ao lado da documentação (Q-E6.6), renomeado de `automatos-core` para `automatrpa` antes do M0 (DEC-84), e a Estratégia de testes está aprovada (DEC-82).
- **Saída:** um PR de exemplo é bloqueado por cada verificação do N0; o esquema sobe vazio no Windows Server 2022 e 2025 (o 2019 fica sem testes automatizados, DEC-87); o verificador de rastreabilidade roda.
- **Tamanho:** 2 a 3 semanas.

### M1 — Núcleo de execução durável

- **Objetivo.** Executar um fluxo em sequência, de ponta a ponta, sem interface, com recuperação a quedas. É o maior risco técnico (R-15) e por isso vem primeiro.
- **Entrega:**
  - máquinas de estados de execução, etapa e tentativa (RF-023, DEC-79);
  - fila com prioridade estrita e limite global (RF-008, parte);
  - protocolo agente–core em gRPC com TLS mútuo, sinal de vida, lease, ficha de posse, caixa de saída e reconciliação (ADR-007 Parte 1);
  - contrato de etapa por stdin e stdout (ADR-007 Parte 2);
  - execução das etapas do SDK Python (RF-004, parte);
  - carregador e validador de fluxo (ADR-005, ADR-011) com sequência de etapas e expressões CEL;
  - certificados de teste gerados pelo próprio teste;
  - falhas injetadas (N5).
- **Pré-requisitos:** nenhum além do M0. O ADR-007 e o ADR-005 já estão aceitos.
- **Saída:**
  - CA-009.1 a CA-009.5, CA-004.1, CA-004.3 a CA-004.6, CA-023.1, CA-001.1 a CA-001.3 e CA-008.1 passam no Linux e no Windows Server 2022 e 2025;
  - CA-012.2 e CA-012.3 (protocolo do agente) e CA-023.2 na parte do histórico de estados (DEC-84);
  - a suíte de falhas injetadas não repete nenhuma etapa concluída.
- **Tamanho:** 6 a 8 semanas.

### M2 — Isolamento e cofre no Windows

- **Objetivo.** As tentativas rodam isoladas e recebem segredos só se autorizadas.
- **Entrega:**
  - Job Object, contas de vaga com integridade baixa, diretório por tentativa e regra de firewall por vaga (ADR-006, RNF-004, RF-029 no mecanismo);
  - cofre (ADR-012) com entrega pela entrada padrão e mascaramento nos logs (RF-011);
  - canal de administração local no core e no agente (ADR-013);
  - emissão e revogação de credenciais de agente, rotação das senhas de vaga e configuração inicial pela CLI local (RF-012, RF-018, parte).
- **Pré-requisitos:** ADR do canal de administração local aceita: ADR-013 (DEC-85).
- **Saída:**
  - os onze casos da suíte de contenção passam no Windows Server 2022 e 2025;
  - passam CA-011.1 a CA-011.6, CA-004.7, CA-012.1 (credencial revogada), CA-012.4 a CA-012.6, CA-018.1 e CA-018.3;
  - os testes do cofre do PoC-08 passam como testes permanentes.
- **Tamanho:** 5 a 6 semanas.

### M3 — Protótipo ponta a ponta

- **Objetivo.** **O protótipo do produto.** Instalar o core e o agente como serviços num Windows Server limpo, entrar na interface, publicar um fluxo pela CLI, dispará-lo, acompanhar o estado em tempo real e ler os logs. Os três tipos de automação da v1 aparecem num cenário simples cada: web com Playwright em segundo plano, API e dados.
- **Entrega:**
  - instalador mínimo do core e do agente (RNF-010, parte);
  - API v1 nas rotas de sessão, fluxos, versões, execuções, logs e eventos (DEC-80, ADR-009);
  - usuários locais com senha, sessão e CSRF;
  - papéis por ambiente, só no modo Produção ou Desenvolvimento (RF-019, parte);
  - auditoria das ações dessas rotas (RF-020, parte);
  - interface com entrada, lista de fluxos, lista e detalhe de execução, estado em tempo real e logs (RF-015 e RF-016, parte, ADR-008);
  - CLI de domínio: entrar, publicar, disparar e consultar (RF-018, parte);
  - navegador do catálogo inicial (RF-013, parte).
- **Pré-requisitos:** M2.
- **Saída:**
  - o cenário de demonstração roda sozinho no CI manual de fechamento no Windows Server 2022 e 2025 (N4, DEC-111);
  - a matriz de permissões passa para todas as rotas implementadas (CA-019.1, parcial);
  - nenhuma rota responde sem credencial, exceto a verificação de vida (RNF-002);
  - o estado muda na interface em até 5 s (CA-015.1);
  - eventos com autorização (CA-015.4);
  - passam CA-017.1 a 3, CA-018.2, CA-018.5, CA-023.2 (evento de cada transição) e CA-023.3 (DEC-84);
  - versão pré-lançamento 0.1 (Q-E6.5).
- **Tamanho:** 6 a 8 semanas.

### M4 — Linguagem de fluxo e dados completos

- **Objetivo.** Todo o RF-001 a RF-003 e o RF-010 disponíveis.
- **Entrega:**
  - blocos `choose`, `parallel`, `foreach`, `try`, `stop`, `finally` e subfluxo (RF-002, DEC-19, DEC-20, DEC-58);
  - políticas de erro, retentativas, tempo limite e retomada manual (RF-003, CA-009.6);
  - dados entre etapas, arquivos, `run.db` e retenção em três níveis (RF-010, DEC-79);
  - limites por fluxo e espera máxima (RF-008);
  - variáveis persistentes (RF-028; as tabelas são P1).
- **Saída:**
  - passam CA-001.1 a 6, CA-002.1 a 6, CA-003.1 a 6, CA-008.1 a 7, CA-010.1 a 6 e CA-028.1 a 6 (exceto os de tabelas, se P1 ficar para depois);
  - versão 0.2.
- **Tamanho:** 6 a 8 semanas.

### M5 — Agenda, calendários, monitoramento e notificações

- **Entrega:**
  - agendas com fusos nomeados e disparos perdidos (RF-007, DEC-29);
  - calendários de dias úteis (RF-022);
  - histórico, filtros, diagrama somente leitura, métricas, saúde e notificação por e-mail (RF-015, DEC-43, DEC-44, RNF-006);
  - telas de operação da interface (RF-016).
- **Saída:**
  - passam CA-007.1 a 6 (incluindo as viradas de horário de verão), CA-022.1 a 4, CA-015.1 a 7 e CA-016.1 a 5;
  - versão 0.3.
- **Tamanho:** 4 a 6 semanas.

### M6 — Desenvolvimento: IDE, catálogo, SDK e biblioteca padrão

- **Entrega:**
  - IDE web com CodeMirror, diagnósticos pela API e execução no ambiente de desenvolvimento (RF-025, ADR-008);
  - catálogo de bibliotecas e navegadores pela CLI local, com aviso de vulnerabilidades (RF-024, P-03);
  - tipos de etapa versionados (DEC-79);
  - SDK Python local completo (RF-005);
  - biblioteca padrão: HTTP e REST, SQL Server e PostgreSQL, arquivos, CSV e Excel, e-mail (RF-014, DEC-40);
  - codificações (RNF-008);
  - automação de navegador completa (RF-013).
- **Saída:**
  - passam CA-025.1 a 6, CA-024.1 a 7, CA-005.1 a 4, CA-014.1 a 5, CA-013.1 a 5 e CA-004.2 (uma etapa em outra linguagem, sem SDK);
  - versão 0.4.
- **Tamanho:** 8 a 10 semanas. É o marco de maior risco de interface (R-12).

### M7 — Ambientes, promoção e segurança completa

- **Entrega:**
  - modos de instalação e o modo Misto (RF-026);
  - promoção com aprovação, alerta de autoaprovação e pacotes assinados entre instalações (RF-027, ADR-010, P-04);
  - identidade completa: AD via LDAPS com grupos, contas de serviço com escopo, pastas e segundo fator (RF-019);
  - auditoria completa com exportação (RF-020);
  - lista de destinos de rede por ambiente (RF-029, P1 que entra na v1, Q-E6.7).
- **Saída:**
  - passam CA-026.1 a 4, CA-027.1 a 5, CA-019.1 a 9 (com a matriz inteira) e CA-020.1 a 5;
  - passam CA-029.1 a 3 e CA-017.4;
  - versão 0.5.
- **Tamanho:** 8 a 10 semanas.

### M8 — Operação e candidata à v1

- **Entrega:**
  - instalador com atualização e drenagem, backup automático antes de migrar e migrações só para frente (RNF-010);
  - backup e restauração do banco, dos armazenamentos e do cofre (RF-018, RNF-015, ADR-012);
  - carga e duração no CI e no servidor de referência (RNF-014, DEC-67);
  - versão assinada, SBOM e *build* reproduzível (RNF-012);
  - revisão manual de acessibilidade (RNF-013);
  - guias de instalação, operação, desenvolvimento, referência da API e segurança e privacidade (RNF-016, RNF-018);
  - os P1 que os mantenedores mantiverem na v1 (Q-E6.7).
- **Saída:**
  - passam CA-018.4, CA-017.5 (com uma rota de teste descontinuada) e o teste de atualização com execuções em andamento;
  - o RNF-014 passa no servidor de referência;
  - os seis critérios do Relatório de Descoberta para publicar a v1 estão cumpridos;
  - o R-11 está resolvido antes de tornar o repositório público.
- **Tamanho:** 6 a 8 semanas.

Soma da ordem de grandeza: 51 a 67 semanas para duas pessoas, das quais 19 a 25 até o protótipo (M0 a M3).

## 4. Dependências entre marcos e decisões

```mermaid
flowchart LR
  E7["Revisão de coerência"] --> M0
  TS["Estratégia de testes aprovada"] --> M0
  M0 --> M1 --> M2 --> M3
  ADRL["ADR-013: canal de administração local"] --> M2
  M3 --> M4 --> M5 --> M6 --> M7 --> M8
  M3 -. "versão 0.1" .-> P["Protótipo"]
  R11["R-11: marca"] --> PUB["Repositório público"]
  M8 --> PUB
```

- O M4 e o M5 não dependem um do outro e podem trocar de ordem, ou correr em paralelo se a equipe crescer.
- O M6 pode começar a IDE em paralelo com o M5. A IDE só precisa do validador (M1) e da API (M3).

## 5. Requisitos por marco

A Especificação de Requisitos previa uma coluna de tarefas de implementação na matriz de rastreabilidade, a acrescentar nesta etapa. Ela virou a coluna Marco, com o marco abaixo (Q-E6.8, DEC-83). Quando um requisito aparece em dois marcos, a parte inicial vem primeiro, e o marco da direita fecha o requisito. Cada critério de aceitação aparece no critério de saída de um marco (seção 3), e é dali que o verificador de rastreabilidade tira quando ele passa a ser obrigatório (DEC-84).

| Requisito | Marco | Requisito | Marco |
| --- | --- | --- | --- |
| RF-001 | M1 → M4 | RF-018 | M2 → M3 → M8 |
| RF-002 | M4 | RF-019 | M3 → M7 |
| RF-003 | M4 | RF-020 | M3 → M7 |
| RF-004 | M1 → M6 | RF-022 | M5 |
| RF-005 | M6 | RF-023 | M1 → M3 |
| RF-007 | M5 | RF-024 | M6 |
| RF-008 | M1 → M4 | RF-025 | M6 |
| RF-009 | M1 → M4 | RF-026 | M7 |
| RF-010 | M4 | RF-027 | M7 |
| RF-011 | M2 | RF-028 | M4 |
| RF-012 | M1 → M2 | RF-029 | M2 (mecanismo) → M7 |
| RF-013 | M3 → M6 | RNF-001, RNF-009, RNF-019, RNF-020 | M0 em diante |
| RF-014 | M6 | RNF-002, RNF-003 | M3 em diante |
| RF-015 | M3 → M5 | RNF-004 | M2 |
| RF-016 | M3 → M5 | RNF-005 | M1 em diante |
| RF-017 | M3 em diante | RNF-006, RNF-007 | M5 |
| RNF-008 | M6 | RNF-010, RNF-015 | M3 → M8 |
| RNF-011 | M3 em diante | RNF-012 | M0 → M8 |
| RNF-013 | M3 → M8 | RNF-014 | M1 (medição) → M8 |
| RNF-016 | M4 → M8 | RNF-017 | M3 em diante |
| RNF-018 | M8 | | |

## 6. Documentação que falta (Etapa 5) e quando ela é necessária

| Documento ou decisão | Necessário antes de |
| --- | --- |
| Esquemas do OpenAPI das rotas restantes, catálogo completo de códigos de erro e de ações de auditoria (Especificação da API, seção 8) | Cada marco, para as rotas que ele entrega |
| Esquema `.proto` versionado do protocolo agente–core, a partir do ADR-007 e da Trilha B | M1 |
| Manifesto do tipo de etapa e esquema das saídas tipadas (RF-004) | M1 |
| Formato das regras de recorrência das agendas (RF-007) | M5 |
| Formato do pacote do catálogo de bibliotecas e da distribuição aos agentes (RF-024) | M6 |
| Procedimento de instalação, endurecimento do servidor e guarda da chave de recuperação (ADR-012, T-14) | M3 (mínimo) e M8 (completo) |
| Política de compatibilidade publicada (RNF-011) | M3 |

## 7. Riscos do plano

| Risco | Efeito no plano | Resposta |
| --- | --- | --- |
| R-15: defeitos de concorrência e recuperação no núcleo durável | Atraso do M1 e retrabalho depois | O M1 vem primeiro, com a suíte de falhas injetadas desde o início |
| R-12: IDE web é o componente de interface mais trabalhoso | Atraso do M6 | O M6 tem a maior margem; a IDE pode começar em paralelo com o M5 |
| Equipe de duas pessoas (DEC-86) | O calendário dobra se uma pessoa faltar | Os tamanhos são recalibrados depois do M1 (Q-E6.4) |
| Executores do Windows sem o que o N3 precisa | Isolamento testado só na noturna | Q-TS.8: VMs do Azure por PR, se necessário |
| R-18: meta de capacidade só confirmada no servidor de referência | Surpresa no M8 | Medições curtas desde o M1 (N6 noturno); servidor de referência reservado para o M8 |
| Fim do suporte do .NET 10 em novembro de 2028 | Migração obrigatória perto da v1 | Migração para a LTS seguinte depois do M8, no roteiro da v1 (ADR-003) |
| R-11: marca | Repositório público atrasa | Independente dos marcos; bloqueia só a publicação |

## 8. Como o plano é acompanhado

- Cada marco vira um *milestone* do GitHub, com um *issue* por entrega. Os PRs citam o *issue* e os requisitos.
- No fim de cada marco, um relatório curto em `docs/plan/` registra:
  - os critérios de aceitação que passaram;
  - as medições;
  - os desvios;
  - a recalibração do tamanho;
  - a revisão de coerência curta da Etapa 7.
- Mudar a ordem dos marcos ou tirar um requisito de um marco exige aprovação dos mantenedores. Tirar um requisito P0 da v1 é mudança de requisito (CLAUDE.md, regra 4).

## 9. Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 03/11/2026 (DEC-83). A Q-E6.4 foi respondida em 04/11/2026 (DEC-86).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-E6.1 | Aprovar os marcos M0 a M8, nesta ordem, com o M3 como protótipo? | Sim. O núcleo durável e o isolamento, os dois maiores riscos, vêm antes da interface |
| Q-E6.2 | O que falta da Etapa 5 entra como pré-requisito do marco que precisa dele (seção 6), em vez de terminar toda a documentação antes de codificar? A Etapa 7 faz uma rodada completa antes do M0 e uma curta no fim de cada marco? | Sim às duas. Documentar tudo antes adiaria o M1 sem reduzir o risco dele |
| Q-E6.3 | Abrir agora a ADR do canal de administração local, que o M2 precisa? | Sim, em paralelo com o M0 e o M1 |
| Q-E6.4 | Qual a equipe disponível? Os tamanhos assumem duas pessoas em tempo integral e são ordem de grandeza, a recalibrar depois do M1 | Duas pessoas (DEC-86). Os tamanhos ficam como estão, sem datas, e são recalibrados depois do M1 |
| Q-E6.5 | Cada marco a partir do M3 gera uma versão pré-lançamento (0.1 no M3, 0.2 no M4 e assim por diante), sem garantia de compatibilidade (DEC-46)? | Sim |
| Q-E6.6 | Onde fica o código do produto? Os repositórios `automatos-client` e `automatos-front` existem, vazios e com o nome antigo | Repositório único (`automatos-core`) para o core, o agente, a CLI, a interface, o SDK e a documentação, escolhido pelos mantenedores. Os repositórios vazios `automatos-client` e `automatos-front` não recebem código; arquivá-los é providência dos mantenedores. O repositório único passa a se chamar `automatrpa` antes do M0 (DEC-84) |
| Q-E6.7 | Quais P1 entram na v1: RF-029 (lista de destinos de rede), tabelas persistentes do RF-028, encadeamento por hash e envio para SIEM do RF-020, limite de taxa do RF-017, quotas de disco do RF-010, testes de mutação? | RF-029 entra, porque fecha o risco T-03. Os demais ficam como candidatos do M8, decididos no fim do M7 com a velocidade medida. **Respondida (DEC-146):** entram também as quotas de disco do RF-010 e o limite de taxa do RF-017 |
| Q-E6.8 | A coluna de tarefas da matriz de rastreabilidade recebe o marco da seção 5? | Sim, no PR que aprovar este plano |
| Q-E6.9 | Cada marco fecha com um relatório curto em `docs/plan/`? | Sim |
