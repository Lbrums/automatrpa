# ADR-003 — C# sobre .NET 10 no core, no agente e na CLI

**Estado:** Aceita em 20/10/2026 (DEC-48).

**Contexto.** A equipe domina Python e C#. Core, agente e CLI rodam em Windows Server 2019, 2022 e 2025 (DEC-45), com meta de 20 execuções simultâneas em um servidor (DEC-49). O SDK e as etapas da v1 são em Python (DEC-13), independentemente desta decisão.

**Alternativas:**

| Opção | A favor | Contra |
| --- | --- | --- |
| C# sobre .NET | Serviço Windows, controle de processos, Active Directory e IIS nativos; desempenho; tipagem estática; prepara SDK C# e executor desktop | Projeto passa a ter três linguagens (C#, Python, frontend) |
| Python | Mesma linguagem do SDK; permitiria DBOS Transact | Integração com Windows menos direta; desempenho e tipagem mais fracos no núcleo |

**Decisão.** Core, agente e CLI em C# sobre .NET 10, a versão LTS vigente, lançada em novembro de 2025 e com suporte até novembro de 2028.

**Consequências.**

- Núcleo durável de implementação própria (ADR-002).
- Contribuidores precisam de C#, Python e da tecnologia da interface (ADR-008); a documentação para contribuidores deve separar as trilhas.
- O suporte do .NET 10 termina antes do Windows Server 2019 (janeiro de 2029): a migração para a LTS seguinte entra no roteiro da v1.
- Toda dependência NuGet passa pelas mesmas verificações de licença e vulnerabilidade (RNF-012).

---
Fonte: migrado do Registro de decisões ([`../decisions.md`](../decisions.md)) em 2026-10-20.
