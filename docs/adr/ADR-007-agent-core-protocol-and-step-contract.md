# ADR-007 — Protocolo agente–core e contrato de etapa

**Estado:** Parte 1 **aceita** em 21/10/2026 (DEC-56), validada pela PoC-01 Trilha B no Linux e no Windows Server 2019, 2022 e 2025 (DEC-55); regra 8 revisada em 22/10/2026 (DEC-62) e complementada em 05/11/2026 (DEC-91) e padrões da regra 4 definidos em 25/10/2026 (DEC-69). Parte 2 **aceita** em 25/10/2026 (DEC-69), validada nas Trilhas B e C nas três versões; o custo do mecanismo de isolamento no início da tentativa fica com a ADR-006.

**Contexto.** Há duas interfaces distintas. Entre agente e core: o agente inicia a conexão, com autenticação mútua (AP-03), e a conversa é contínua nos dois sentidos (despacho, logs, sinal de vida, cancelamento, resultados com ficha de posse). Entre agente e etapa: o contrato precisa ser neutro em linguagem, implementável sem SDK (CA-004.2), sem abrir portas de rede e compatível com o isolamento por processo (RNF-004).

## Parte 1: agente–core

| Opção | A favor | Contra |
| --- | --- | --- |
| gRPC com fluxo bidirecional sobre HTTP/2 e TLS mútuo | Contrato tipado e versionado; fluxo contínuo nos dois sentidos; suporte nativo no .NET | Exige HTTP/2 com TLS no Windows Server 2019 — verificado na PoC-01: funciona no 2019, 2022 e 2025 |
| WebSocket com mensagens JSON | Funciona em qualquer versão do Windows; simples de depurar | Contrato sem tipagem forte; versionamento e validação manuais |
| HTTP com consulta periódica | Mais simples | Latência e carga maiores; ruim para logs ao vivo e cancelamento rápido |

**Decisão:** gRPC com fluxo bidirecional, TLS mútuo e contrato em Protocol Buffers versionado. A contingência WebSocket com JSON, prevista para o caso de limitação no Windows Server 2019, não foi necessária.

**Regras do protocolo:**

1. **Versão.** A primeira mensagem do agente declara a versão do protocolo; versão incompatível é recusada com motivo (CA-012.2).
2. **Sinal de vida e perda.** O agente envia sinal de vida periodicamente; o core o confirma devolvendo o horário de envio do agente. O core dá o agente como perdido após `perda` ms sem sinal de vida e só então reatribui as tentativas dele. A confirmação sai assim que o sinal de vida é lido, à frente das mensagens que ainda esperam tratamento, nos dois lados (DEC-155).
3. **Lease do agente.** O agente só inicia ou mantém tentativas dentro de uma lease de `lease` ms (`lease < perda`), contada a partir do horário de envio do último sinal de vida confirmado. Fora da lease, encerra as tentativas e recusa despachos. Durações em relógio monotônico; não exige relógios sincronizados. Motivo: mensagens retidas no TCP durante uma queda de rede podem chegar depois da reatribuição.
4. **Valores configuráveis.** `perda`, `lease` e o intervalo do sinal de vida são configuráveis por instalação. Padrões (DEC-69): sinal de vida a cada 2 s, `lease` de 7 s, `perda` de 10 s. Com o limite global dentro da capacidade do servidor (DEC-63, DEC-70), a rodada final da Trilha C não teve nenhuma tentativa encerrada por lease nem agente dado como perdido; com o servidor sobrecarregado (20 simultâneas em 4 vCPU), as proteções agiram sem perda nem duplicação, mas com tentativas encerradas e execuções esgotando tentativas. Por isso o limite global, e não estes tempos, é a proteção de capacidade. Reinícios planejados usam drenagem: o core para de despachar e espera as tentativas terminarem.
5. **Keepalive.** Ping HTTP/2 nos dois lados, para detectar quedas silenciosas da conexão.
6. **Ficha de posse.** O core só aceita um resultado da tentativa atual da etapa, em execução, no agente para o qual foi despachada. Resultados recusados são registrados.
7. **Resultados duráveis.** Cada resultado tem identificador estável e é gravado numa fila local do agente antes do envio; o agente reenvia até a confirmação. O core responde aceito, duplicado ou obsoleto pelo identificador. O agente nunca acessa o banco (AP-04).
8. **Reconciliação.** A mensagem inicial e os sinais de vida carregam as tentativas em andamento do agente, inclusive as já terminadas com resultado ainda não confirmado, e o número de sequência do último despacho que o agente recebeu. O core cancela as que o agente não possui mais (CA-009.4). Só trata uma tentativa como desconhecida pelo agente, e a interrompe, quando o sinal de vida comprova que o agente já tinha recebido aquele despacho e mesmo assim não a lista. O agente registra a tentativa ao receber o despacho, antes de iniciar o processo; se receber uma tentativa nova de uma etapa que ainda executa, encerra primeiro a antiga. Motivo: sob CPU saturada, um sinal de vida montado antes de o despacho ser processado fazia o core interromper e reatribuir uma tentativa em execução, e as duas rodavam ao mesmo tempo (PoC-01 Trilha C, defeito C-5; DEC-62). No `Hello`, uma tentativa viva cujo despacho está acima do último que o agente recebeu nunca vai chegar a ele, porque saiu numa conexão que terminou ou nem chegou a sair. O core a trata como um despacho recusado (regra 9): a etapa volta a pendente sem consumir tentativa. Os sinais de vida da mesma sessão continuam sem esse efeito, porque o despacho ainda pode estar a caminho. Motivo: deixada viva, um despacho posterior a fazia parecer recebida e perdida, e uma etapa que nunca começou era interrompida (falhas injetadas do M1, CA-009.1; DEC-91).
9. **Recusa de despacho.** Se o agente não puder iniciar um despacho (sem slot livre, lease vencida, falha ao iniciar o processo), envia `DispatchRefused` com o motivo; o core devolve a etapa a "Pendente" sem consumir tentativa. O agente só envia essa mensagem se não iniciou o processo, sempre antes de um sinal de vida que deixe de listar a tentativa, e só conta um slot como livre depois que o processo cancelado terminou. Validada na Trilha C: sem esta regra, uma recusa por lease vencida logo após a conexão falhava uma etapa não idempotente.
10. **Conexão.** O core escuta na família de endereços que divulga (ou nas duas). O agente usa prazo de conexão bem acima de 2 s por endereço, porque no Windows Server 2022 e 2025 uma conexão recusada leva cerca de 2 s, mesmo em loopback.

**Limites de tamanho** (RF-004 remete a esta ADR): decididos com o protocolo v1 (DEC-88), com padrões de 4 MiB por mensagem, 1 MiB de saídas em linha, 16 KiB por linha de log e 500 linhas por lote, configuráveis e enviados no `Welcome`. O contrato está em `docs/architecture/agent-protocol.md`; o da Parte 2, em `docs/architecture/step-contract.md` (DEC-89).

## Parte 2: agente–etapa

| Opção | A favor | Contra |
| --- | --- | --- |
| Entrada e saída padrão do processo, uma mensagem JSON por linha | Qualquer linguagem implementa; sem portas; herda naturalmente o isolamento do processo | Texto impresso pelo código do usuário pode se misturar ao protocolo |
| Pipe nomeado do Windows | Canal dedicado, separado da saída comum | Específico do Windows (fere AP-08); mais difícil sem SDK |
| gRPC em porta local | Tipado | Abre porta de rede; exige biblioteca gRPC em cada etapa |

**Decisão:** entrada e saída padrão, uma mensagem JSON por linha, com estas regras:

- A primeira mensagem de cada lado declara a versão do protocolo; versão incompatível encerra a tentativa antes de começar (CA-004.3).
- A primeira mensagem do agente, na primeira linha da entrada padrão, traz o marcador da tentativa, a versão do protocolo e as entradas.
- Cada linha do protocolo começa com um marcador aleatório gerado por tentativa; qualquer outra linha na saída é tratada como log comum. Assim, um print acidental do código do usuário vira log em vez de corromper o canal. O SDK redireciona os prints para log automaticamente.
- O fim da entrada padrão significa "pare agora": a etapa deve encerrar imediatamente. Isso não substitui o mecanismo de isolamento da ADR-006, que garante o encerramento dos processos se o agente morrer.
- A saída de erro é capturada como log não estruturado.
- Entradas e segredos chegam pela entrada padrão, nunca por variável de ambiente ou argumento de linha de comando, que outros processos podem ler.
- Dados volumosos trafegam como arquivos no diretório da tentativa, referenciados por caminho (RF-010).

**Consequências.**

- Os esquemas das mensagens viram API pública versionada (RNF-011), publicados no repositório com a suíte de conformidade (CA-004.1).
- A Trilha B implementou e validou a Parte 1 (8.000 falhas injetadas, 120 reinícios reais, zero violações das invariantes; resultados em `poc/poc-01-track-b/FINDINGS.md`, na branch da PoC). A Trilha C repetiu a campanha com a regra 8 revisada e, a partir da segunda rodada, com a regra 9 implementada, e exercitou a Parte 2 com navegador, chamadas de API e processamento de dados nas três versões (3.600 falhas injetadas, zero violações; resultados em `poc/poc-01-track-c/FINDINGS.md`). O custo de partida do mecanismo de isolamento fica com a ADR-006 (DEC-66).
- O SDK C# futuro reutiliza a Parte 2 sem mudanças.
- Os testes de injeção de falhas da PoC viram testes permanentes do produto (RNF-005, R-15).

---
Fonte: migrado do Registro de decisões ([`../decisions.md`](../decisions.md)) em 2026-10-20. Revisado em 2026-10-21 com os achados da PoC-01 Trilha B (Q-B1, Q-B2, Q-B6 a Q-B9; DEC-56), em 2026-10-22 com os da Trilha C preliminar (regra 8; Q-C1, DEC-62) e em 2026-10-25 com os da rodada final da Trilha C (regras 4 e 9, Parte 2 aceita; DEC-69).
