# ADR-007 — Protocolo agente–core e contrato de etapa

**Estado:** Proposta. Será validada pela PoC-01 (Trilhas A e B) antes de ser aceita.

**Contexto.** Há duas interfaces distintas. Entre agente e core: o agente inicia a conexão, com autenticação mútua (AP-03), e a conversa é contínua nos dois sentidos (despacho, logs, sinal de vida, cancelamento, resultados com ficha de posse). Entre agente e etapa: o contrato precisa ser neutro em linguagem, implementável sem SDK (CA-004.2), sem abrir portas de rede e compatível com o isolamento por processo (RNF-004).

## Parte 1: agente–core

| Opção | A favor | Contra |
| --- | --- | --- |
| gRPC com fluxo bidirecional sobre HTTP/2 e TLS mútuo | Contrato tipado e versionado; fluxo contínuo nos dois sentidos; suporte nativo no .NET | Exige HTTP/2 com TLS no Windows Server 2019, a confirmar na PoC |
| WebSocket com mensagens JSON | Funciona em qualquer versão do Windows; simples de depurar | Contrato sem tipagem forte; versionamento e validação manuais |
| HTTP com consulta periódica | Mais simples | Latência e carga maiores; ruim para logs ao vivo e cancelamento rápido |

**Proposta:** gRPC com fluxo bidirecional, TLS mútuo e contrato em Protocol Buffers versionado. Plano de contingência: WebSocket com JSON, se a PoC encontrar limitação no Windows Server 2019.

## Parte 2: agente–etapa

| Opção | A favor | Contra |
| --- | --- | --- |
| Entrada e saída padrão do processo, uma mensagem JSON por linha | Qualquer linguagem implementa; sem portas; herda naturalmente o isolamento do processo | Texto impresso pelo código do usuário pode se misturar ao protocolo |
| Pipe nomeado do Windows | Canal dedicado, separado da saída comum | Específico do Windows (fere AP-08); mais difícil sem SDK |
| gRPC em porta local | Tipado | Abre porta de rede; exige biblioteca gRPC em cada etapa |

**Proposta:** entrada e saída padrão, uma mensagem JSON por linha, com estas regras:

- A primeira mensagem de cada lado declara a versão do protocolo; versão incompatível encerra a tentativa antes de começar (CA-004.3).
- Cada linha do protocolo começa com um marcador aleatório gerado por tentativa; qualquer outra linha na saída é tratada como log comum. Assim, um print acidental do código do usuário vira log em vez de corromper o canal. O SDK redireciona os prints para log automaticamente.
- A saída de erro é capturada como log não estruturado.
- Entradas e segredos chegam pela entrada padrão, nunca por variável de ambiente ou argumento de linha de comando, que outros processos podem ler.
- Dados volumosos trafegam como arquivos no diretório da tentativa, referenciados por caminho (RF-010).

**Consequências.**

- Os esquemas das mensagens viram API pública versionada (RNF-011), publicados no repositório com a suíte de conformidade (CA-004.1).
- A Trilha B implementa a Parte 1; a Trilha A mede o custo da Parte 2 no início de cada tentativa.
- O SDK C# futuro reutiliza a Parte 2 sem mudanças.

---
Fonte: migrado do Registro de decisões ([`../decisions.md`](../decisions.md)) em 2026-10-20.
