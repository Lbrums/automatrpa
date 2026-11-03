# Documentação do AutomatRPA

> Estado em 2026-11-03 · Etapas 1 (Descoberta) e 2 (Requisitos) concluídas; Etapa 3 (Concepção) em andamento; PoC-01 encerrada.

Este diretório é a **fonte de verdade** do projeto a partir da criação do repositório (RNF-018, documentação como código). As versões anteriores em Claude Docs passam a ser apenas histórico; qualquer mudança é feita aqui, por pull request.

## Mapa de documentos

| Documento | Arquivo | Fonte de verdade de | Estado |
| --- | --- | --- | --- |
| Relatório de Descoberta | [`discovery-report.md`](discovery-report.md) | Problema, objetivos, público, escopo da v1, casos de uso, restrições, riscos | v1.0 |
| Especificação de Requisitos | [`requirements/specification.md`](requirements/specification.md) | RF-001 a RF-029, RNF-001 a RNF-020, critérios de aceitação (CA-xxx.n), matriz de rastreabilidade | Aprovada |
| Registro de decisões | [`decisions.md`](decisions.md) | DEC-01 a DEC-83 e índice de ADRs | Vigente |
| ADRs | [`adr/`](adr/) | Decisões arquiteturais (ADR-nnn) | ADR-001 a 012 aceitas |
| Arquitetura v0 e modelo de ameaças | [`architecture/architecture-v0.md`](architecture/architecture-v0.md) | Componentes, princípios AP-01 a AP-08, implantação, ameaças T-01 a T-15 | Proposta; princípios AP-01 a AP-08 aprovados (DEC-71) |
| Modelo de dados | [`architecture/data-model.md`](architecture/data-model.md) e [`architecture/schema/`](architecture/schema/) | Armazenamentos, tabelas, restrições, máquinas de estados, consistência, retenção e capacidade | Aceito (DEC-79) |
| Especificação da API | [`architecture/api-specification.md`](architecture/api-specification.md) e [`api/openapi.yaml`](api/openapi.yaml) | Convenções, permissões por operação, catálogo de rotas, eventos; o OpenAPI é a parte legível por máquina | Aceita (DEC-80) |
| Estratégia de testes | [`quality/test-strategy.md`](quality/test-strategy.md) | Níveis de teste, ambientes, quando cada teste roda, cobertura mínima do RNF-009, rastreabilidade dos testes | Aceita (DEC-82) |
| Plano de entregas (Etapa 6) | [`plan/delivery-plan.md`](plan/delivery-plan.md) | Marcos M0 a M8, protótipo (M3), requisitos por marco, pré-requisitos e riscos do plano | Aceito (DEC-83); equipe a confirmar (Q-E6.4) |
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

- Modelo de dados e especificação da API aceitos (DEC-79, DEC-80). Falta a ADR do canal de administração local entre a CLI e o core (Q-DM.2), que precisa estar aceita antes dos comandos locais do RF-018; a do cofre é a ADR-012 (DEC-81).
- Estratégia de testes aceita (DEC-82).
- Plano de entregas aceito (DEC-83): próximos passos são a revisão de coerência da Etapa 7 e o M0, com a ADR do canal de administração local em paralelo (necessária ao M2). O protótipo é o marco M3. Falta informar a equipe disponível (Q-E6.4).
- R-11: nome alterado para AutomatRPA (DEC-72); falta a busca nos mercados-alvo e o pedido de registro da marca antes de tornar o repositório público.
