# ADR-001 — Licença Apache-2.0 com DCO

**Estado:** Aceita em 20/10/2026 (DEC-17, DEC-18).

**Contexto.** O AutomatRPA precisa ser adotado por empresas sem patrocinador nem piloto (C-04, C-05). Os mantenedores pretendem oferecer suporte e consultoria. Nenhuma licença open source permite reservar esses serviços a uma empresa.

**Alternativas:**

| Licença | A favor | Contra |
| --- | --- | --- |
| Apache-2.0 | Adoção corporativa ampla; concessão explícita de patentes; compatível com a maioria das dependências | Terceiros podem oferecer o software como serviço sem devolver mudanças |
| MIT | Máxima simplicidade | Sem concessão explícita de patentes |
| AGPL-3.0 | Obriga quem oferece o software pela rede a publicar mudanças | Algumas empresas vetam por política interna; reduz adoção, o principal objetivo agora |
| MPL-2.0 | Copyleft por arquivo, meio-termo | Menos familiar às áreas jurídicas corporativas |

**Decisão.** Apache-2.0. Contribuições com DCO (assinatura em cada commit), sem CLA.

**Justificativa.** Adoção pesa mais que proteção enquanto não há usuários. O DCO tem pouca fricção para contribuidores; um CLA só seria necessário para preservar a possibilidade de relicenciar o projeto, o que não é objetivo.

**Consequências.**

- Qualquer empresa pode oferecer suporte e serviços sobre o AutomatRPA; a diferenciação dos mantenedores vem da marca registrada, da autoria técnica e de um eventual programa de certificação (DEC-18).
- A marca precisa ser registrável, o que torna a verificação do nome (R-11) pré-requisito da publicação.
- Toda dependência distribuída precisa de licença compatível; o CI verifica (RNF-012).
- Sem CLA, relicenciar o projeto no futuro exigiria a concordância de cada contribuidor.

---
Fonte: migrado do Registro de decisões ([`../decisions.md`](../decisions.md)) em 2026-10-20.
