# Documentação do AutomatOS

> Estado em 2026-10-20 · Etapas 1 (Descoberta) e 2 (Requisitos) concluídas; Etapa 3 (Concepção) em andamento.

Este diretório é a **fonte de verdade** do projeto a partir da criação do repositório (RNF-018, documentação como código). As versões anteriores em Claude Docs passam a ser apenas histórico; qualquer mudança é feita aqui, por pull request.

## Mapa de documentos

| Documento | Arquivo | Fonte de verdade de | Estado |
| --- | --- | --- | --- |
| Relatório de Descoberta | [`discovery-report.md`](discovery-report.md) | Problema, objetivos, público, escopo da v1, casos de uso, restrições, riscos | v1.0 |
| Especificação de Requisitos | [`requirements/specification.md`](requirements/specification.md) | RF-001 a RF-029, RNF-001 a RNF-020, critérios de aceitação (CA-xxx.n), matriz de rastreabilidade | Aprovada, exceto RF-001 (aguarda ADR-005) |
| Registro de decisões | [`decisions.md`](decisions.md) | DEC-01 a DEC-65 e índice de ADRs | Vigente |
| ADRs | [`adr/`](adr/) | Decisões arquiteturais (ADR-nnn) | ADR-001, 002, 003 aceitas; ADR-004 proposta, com direção aprovada (DEC-61); ADR-007 Parte 1 aceita, Parte 2 proposta |
| Arquitetura v0 e modelo de ameaças | [`architecture/architecture-v0.md`](architecture/architecture-v0.md) | Componentes, princípios AP-01 a AP-08, implantação, ameaças T-01 a T-14 | Proposta (AP-02 a AP-05 aprovados como base da PoC, DEC-54) |
| Avaliação DP-06 | [`evaluations/dp-06-build-vs-extend.md`](evaluations/dp-06-build-vs-extend.md) | Análise construir ou estender | Concluída (ADR-002) |
| Plano da PoC-01 | [`poc/poc-01-plan.md`](poc/poc-01-plan.md) | Trilhas A, B e C, critérios de sucesso, entregáveis | Aprovado (DEC-50 a DEC-52) |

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

- ADR-004, 005, 006, 008, 009 e 010 (ver `decisions.md`).
- Modelo de dados, especificação da API, estratégia de testes, arquivos de governança e plano da Etapa 6.
- R-11: verificação de conflito do nome AutomatOS antes de tornar o repositório público.
