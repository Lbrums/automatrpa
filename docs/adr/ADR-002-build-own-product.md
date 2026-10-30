# ADR-002 — Construir o AutomatRPA como produto próprio

**Estado:** Aceita em 20/10/2026 (DEC-47). Análise completa em [`../evaluations/dp-06-build-vs-extend.md`](../evaluations/dp-06-build-vs-extend.md).

**Contexto.** Existem orquestradores e motores de execução open source maduros. A neutralidade tecnológica exige avaliar se o AutomatRPA pode reutilizá-los antes de construir.

**Alternativas.** (A) adotar e estender uma plataforma completa, como Kestra ou Prefect; (B) usar um motor durável como componente interno, como Temporal ou DBOS Transact; (C) construir o núcleo próprio.

**Decisão.** Construir o produto (C). n8n, Windmill e Airflow foram eliminados por licença ou por não rodarem nativamente no Windows; as plataformas restantes reservam RBAC, auditoria e SSO às edições pagas, exatamente os recursos que o AutomatRPA exige.

**Consequências.**

- Controle total da semântica aprovada (RF-009, RF-026, RF-027) e nenhuma dependência estratégica de terceiros.
- O projeto assume o risco de defeitos de concorrência e recuperação no núcleo (R-15), mitigado pela Trilha B da PoC-01 e por testes de falha injetada permanentes (RNF-005).
- Com a ADR-003, a opção DBOS deixou de existir; Temporal pode ser reavaliado se uma necessidade de escala futura justificar o peso operacional.

---
Fonte: migrado do Registro de decisões ([`../decisions.md`](../decisions.md)) em 2026-10-20.
