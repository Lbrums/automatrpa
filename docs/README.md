# Documentação do AutomatRPA

> Estado em 2026-11-18 · Etapas 1 a 4 e 6 concluídas. Etapa 5 completada marco a marco (DEC-83). Primeira revisão de coerência da Etapa 7 respondida (DEC-84). M0 a M3 entregues; o M3 é o protótipo (versão 0.1). M4 é o próximo marco.

Este diretório é a **fonte de verdade** do projeto a partir da criação do repositório (RNF-018, documentação como código). As versões anteriores em Claude Docs passam a ser apenas histórico; qualquer mudança é feita aqui, por pull request.

## Mapa de documentos

| Documento | Arquivo | Fonte de verdade de | Estado |
| --- | --- | --- | --- |
| Relatório de Descoberta | [`discovery-report.md`](discovery-report.md) | Problema, objetivos, público, escopo da v1, casos de uso, restrições, riscos | v1.0 |
| Especificação de Requisitos | [`requirements/specification.md`](requirements/specification.md) | RF-001 a RF-029, RNF-001 a RNF-020, critérios de aceitação (CA-xxx.n), matriz de rastreabilidade | Aprovada |
| Registro de decisões | [`decisions.md`](decisions.md) | DEC-01 a DEC-162 e índice de ADRs | Vigente |
| ADRs | [`adr/`](adr/) | Decisões arquiteturais (ADR-nnn) | ADR-001 a 013 aceitas |
| Arquitetura v0 e modelo de ameaças | [`architecture/architecture-v0.md`](architecture/architecture-v0.md) | Componentes, princípios AP-01 a AP-08, implantação, ameaças T-01 a T-15 | Proposta; princípios AP-01 a AP-08 aprovados (DEC-71) |
| Modelo de dados | [`architecture/data-model.md`](architecture/data-model.md) e [`architecture/schema/`](architecture/schema/) | Armazenamentos, tabelas, restrições, máquinas de estados, consistência, retenção e capacidade | Aceito (DEC-79) |
| Protocolo agente–core | [`architecture/agent-protocol.md`](architecture/agent-protocol.md) e o `.proto` em `src/AutomatRpa.Protocol` | Mensagens, campos e regras do protocolo v1 da ADR-007 | Aceito (DEC-88) |
| Contrato de etapa | [`architecture/step-contract.md`](architecture/step-contract.md) e os esquemas em `schemas/` | Manifesto do tipo de etapa, codificação dos valores tipados e mensagens entre agente e etapa (RF-004, ADR-007 Parte 2) | Aceito (DEC-89) |
| Especificação da API | [`architecture/api-specification.md`](architecture/api-specification.md) e [`api/openapi.yaml`](api/openapi.yaml) | Convenções, permissões por operação, catálogo de rotas, eventos; o OpenAPI é a parte legível por máquina | Aceita (DEC-80) |
| Segurança da API M3 | [`architecture/api-security.md`](architecture/api-security.md) | Sessão, token, CSRF, limites, erros e auditoria (DEC-112 provisória) | Contrato; implementação pendente |
| Estratégia de testes | [`quality/test-strategy.md`](quality/test-strategy.md) | Níveis de teste, ambientes, quando cada teste roda, cobertura mínima do RNF-009, rastreabilidade dos testes | Aceita (DEC-82) |
| Plano de entregas (Etapa 6) | [`plan/delivery-plan.md`](plan/delivery-plan.md) | Marcos M0 a M8, protótipo (M3), requisitos por marco, pré-requisitos e riscos do plano | Aceito (DEC-83); equipe de duas pessoas (DEC-86) |
| Relatório do marco M0 | [`plan/m0-report.md`](plan/m0-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M0 | Entregue em 04/11/2026 |
| Relatório do marco M1 | [`plan/m1-report.md`](plan/m1-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M1 | Entregue em 06/11/2026, com o CI do marco (DEC-90) |
| Relatório do marco M2 | [`plan/m2-report.md`](plan/m2-report.md) | Critério de saída, entregas, testes do cofre do PoC-08, desvios, medições e revisão curta do M2 | Entregue em 12/11/2026 (PR #98) |
| Relatório do marco M3 | [`plan/m3-report.md`](plan/m3-report.md) | Critério de saída, entregas, demonstração, desvios, medições e revisão curta do M3 (protótipo, versão 0.1) | Entregue em 18/11/2026 |
| Relatório do marco M4 | [`plan/m4-report.md`](plan/m4-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M4 (linguagem de fluxo e dados, versão 0.2) | Entregue em 27/11/2026 |
| Relatório do marco M5 | [`plan/m5-report.md`](plan/m5-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M5 (agenda, calendários, monitoramento e telas de operação, versão 0.3) | Entregue em 28/11/2026 |
| Relatório do marco M6 | [`plan/m6-report.md`](plan/m6-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M6 (IDE web, catálogo de bibliotecas, SDK e biblioteca padrão, versão 0.4) | Entregue em 28/11/2026 |
| Relatório do marco M7 | [`plan/m7-report.md`](plan/m7-report.md) | Critério de saída, entregas, desvios, medições e revisão curta do M7 (ambientes, promoção, identidade e auditoria completas, lista de destinos de rede, versão 0.5) | Entregue em 29/11/2026 |
| Relatório do marco M8 | [`plan/m8-report.md`](plan/m8-report.md) | Critério de saída, PRs, critérios de publicação da v1, validação no Windows, desvios e as ações que continuam com os mantenedores no M8 (operação e candidata à v1) | Entregue em 03/12/2026 (DEC-152, DEC-154) |
| Política de compatibilidade | [`operations/compatibility.md`](operations/compatibility.md) | Plataformas e contratos públicos, versões e descontinuação (RNF-011) | Publicada para o M3 |
| Instalação segura e guarda da recuperação | [`operations/installation-security.md`](operations/installation-security.md) | Sequência mínima, endurecimento, custódia e limites do que foi validado | Regras do instalador do M3 |
| Instaladores para Windows | [`operations/installer.md`](operations/installer.md), [`operations/code-signing.md`](operations/code-signing.md) | Programa de instalação, pacotes MSI, modos, atualização, reparo, remoção, instalação silenciosa, requisitos, problemas, geração e assinatura (RNF-010, ADR-014) | Escrita em 04/12/2026; ADR-014 proposta |
| Instalação da 0.1 | [`operations/installation.md`](operations/installation.md) | Comandos do instalador, configuração inicial, agente, uso e remoção (RNF-010, DEC-115 a DEC-119) | Escrita para o M3; validação por pessoa externa pendente |
| Backup e restauração | [`operations/backup-restore.md`](operations/backup-restore.md) | O que o backup guarda, restauração em modo de manutenção, RPO e RTO (RF-018, RNF-015, CA-018.4, DEC-145) | Escrita no M8; restauração entre servidores Windows pendente |
| Artefatos de release | [`operations/release.md`](operations/release.md) | Build reproduzível, SBOM, assinatura e verificação (RNF-012, DEC-150) | Escrita no M8; chave no Azure Key Vault (DEC-153); publicação pelo mantenedor (DEC-161) |
| Notas da versão 1.0.0 | [`releases/1.0.0.md`](releases/1.0.0.md) | O que a versão traz, os arquivos e como verificá-los | Escrita em 03/12/2026 (DEC-161) |
| Guias de uso | [`guides/README.md`](guides/README.md) | Índice dos guias (instalação, operação, fluxos, etapas, API, segurança e privacidade) e a documentação de uso de cada requisito (RNF-018) | Escritos no M8, em inglês (DEC-15) |
| Revisão de acessibilidade | [`quality/accessibility-review.md`](quality/accessibility-review.md) | Revisão WCAG 2.2 AA das telas principais, achados, correções e o que falta a uma pessoa (RNF-013) | Feita no M8; passagem de leitor de tela pela árvore de acessibilidade em 03/12/2026 (DEC-161), escuta com NVDA ainda de uma pessoa |
| Teste de carga | [`quality/load-test.md`](quality/load-test.md) | Teste do RNF-014 em escala de CI, medições e o que falta no servidor de referência (DEC-151) | Escrito no M8; servidor de referência dispensado (DEC-152) |
| Validação no Windows | [`quality/windows-validation.md`](quality/windows-validation.md) | Cenários W-1 a W-9 em VMs do Azure, achados V-1 a V-9 e as propostas que saíram deles (DEC-154) | Escrita no M8; executada em 02 e 03/12/2026 |
| Estado consolidado em 16/11 | [`plan/delivery-status-2026-11-16.md`](plan/delivery-status-2026-11-16.md) | Merges, PRs preparados, testes, decisões e orçamento do Actions bloqueando CI | M3 parcial, M8 não entregue |
| Preparação do M3 | [`plan/m3-preparation-report.md`](plan/m3-preparation-report.md) | Verificações, entregas preparadas, bloqueio de merge e ações humanas | Preparação; M3 não encerrado |
| Estado da execução autônoma | [`plan/autonomous-execution-state.md`](plan/autonomous-execution-state.md) | Auditoria, matriz da missão, propostas a confirmar, subagentes e próxima tarefa (em inglês) | Registro de trabalho, não fonte de verdade |
| Revisão de coerência da Etapa 7 | [`plan/stage-7-coherence-review.md`](plan/stage-7-coherence-review.md) | Achados da rodada completa antes do M0, correções feitas e questões Q-R7 | Primeira rodada em 04/11/2026; questões respondidas (DEC-84) |
| Avaliação DP-06 | [`evaluations/dp-06-build-vs-extend.md`](evaluations/dp-06-build-vs-extend.md) | Análise construir ou estender | Concluída (ADR-002) |
| Plano da PoC-01 | [`poc/poc-01-plan.md`](poc/poc-01-plan.md) | Trilhas A, B e C, critérios de sucesso, entregáveis | Concluído (DEC-71) |
| Relatório da PoC-01 | [`poc/poc-01-report.md`](poc/poc-01-report.md) | Resultados das Trilhas B e C, guia de dimensionamento, conclusão | Final (DEC-67 a DEC-71) |

Nos textos, os documentos são citados pelo nome (por exemplo, "Especificação de Requisitos"); a tabela acima faz a correspondência com os arquivos.

## Regras de manutenção

- Uma informação tem uma única fonte de verdade; os demais documentos apontam para ela, sem repetir conteúdo.
- Decisões nunca são apagadas: recebem estado "Substituída por DEC-nn/ADR-nnn".
- Novo ADR: copiar [`adr/TEMPLATE.md`](adr/TEMPLATE.md) para `adr/ADR-nnn-titulo-curto.md` e incluí-lo no índice de `decisions.md`.
- Requisitos mudam só com aprovação dos mantenedores; a mudança atualiza a matriz de rastreabilidade na mesma pull request.
- Diagramas são escritos em Mermaid, dentro do próprio Markdown.

## Idioma

A DEC-15 determina documentação técnica em inglês. Estes documentos de concepção foram produzidos em pt-BR e permanecem assim até uma tradução planejada; código, comentários, mensagens de commit, nomes de identificadores e documentação nova de código são escritos em inglês. **Pendência registrada:** definir quando e como traduzir os documentos de concepção.

## Pendências principais

- Modelo de dados e especificação da API aceitos (DEC-79, DEC-80). O cofre segue a ADR-012 (DEC-81) e o canal de administração local, a ADR-013 (DEC-85).
- Estratégia de testes aceita (DEC-82).
- Plano de entregas aceito (DEC-83), com equipe de duas pessoas (DEC-86). A rodada completa da revisão de coerência da Etapa 7 foi respondida (DEC-84). Os marcos M0 a M3 foram entregues; o M3 é o protótipo (versão 0.1). O repositório atual é `Lbrums/automatrpa`. O próximo marco é o M4.
- R-11: nome alterado para AutomatRPA (DEC-72); falta a busca nos mercados-alvo e o pedido de registro da marca antes de tornar o repositório público.
