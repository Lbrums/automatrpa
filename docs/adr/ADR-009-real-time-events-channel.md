# ADR-009 — Canal de eventos em tempo real

**Estado:** Proposta em 31/10/2026. A aceitação depende das respostas às questões Q-09.1 a Q-09.7 e do protótipo PoC-05 (seção "Validação").
**Decisões relacionadas:** DEC-43, DEC-50, DEC-54, DEC-59, DEC-68, DEC-70, DEC-74
**Requisitos afetados:** RF-015 (CA-015.1, CA-015.4), RF-016, RF-017 (CA-017.1, CA-017.4), RF-019, RF-023, RNF-002, RNF-003, RNF-011, RNF-012, RNF-014, RNF-016

## Contexto

O RF-015 exige que cada transição de estado (RF-023) chegue à interface sem recarregar a página, com 95% delas em até 5 segundos (CA-015.1, RNF-014), e que os logs possam ser acompanhados ao vivo. O RF-017 diz que esses eventos saem por um canal da própria API pública. A ADR-008 deixou a interface pronta para isso: ela consome eventos por uma camada própria, sem conhecer o transporte, que esta ADR escolhe.

Restrições já aprovadas, que esta ADR não reabre:

- **Mesma origem e CSP** (ADR-008, DEC-74). Interface e API ficam no mesmo esquema, nome e porta, e a CSP tem `connect-src 'self'`. O core serve os dois, e o IIS na frente, como proxy reverso, é opcional.
- **Sessão da interface** (RF-016, RNF-002). Cookie inacessível a scripts, restrito ao site e com proteção contra CSRF. A sessão expira por inatividade. Sistemas externos e a CLI usam token (RF-017).
- **Uma só API pública** (RF-016, RF-017). Não existem rotas privadas, e a especificação publicada é verificada contra a implementação no CI (CA-017.1). Um token restrito a um fluxo só vê esse fluxo (CA-017.4).
- **Autorização por recurso** (RF-019, T-08). Um usuário sem papel na pasta não recebe eventos dos fluxos dela (CA-015.4).
- **Conteúdo não confiável** (T-09, RNF-003, RNF-016). Logs vêm do código das etapas. Eventos não levam saídas, parâmetros nem segredos.
- **Um serviço, um servidor** (AP-02, DEC-49, DEC-54). O core é um monólito modular num único processo. Não há broker de mensagens nem cache externo.
- **Estado gravado antes de ser confirmado** (AP-05). O banco é SQLite com um só gravador (ADR-004, DEC-68), e cada gravação a mais disputa esse gravador.
- **Capacidade** (RNF-014, DEC-70). São 20 execuções simultâneas e picos de 200 disparos no mesmo minuto, com a memória do core estável em 24 horas.
- **Licenças e dependências** (RNF-012). Cada dependência nova precisa de licença compatível e justificativa.

O que a especificação não fixa: o número de pessoas com a interface aberta ao mesmo tempo. Esta ADR usa como alvo de projeto **50 fluxos de eventos abertos** (por exemplo, 25 pessoas com duas abas cada). É uma proposta (Q-09.6).

## Alternativas

### Transporte

| Opção | A favor | Contra |
| --- | --- | --- |
| A. *Server-Sent Events* (SSE): `GET` com resposta `text/event-stream` | Nativo nos navegadores (`EventSource`), sem biblioteca no cliente nem no core; é HTTP comum, então passa pela mesma autenticação, autorização, auditoria e limite de taxa das outras rotas; reconexão automática com `Last-Event-ID`; com HTTP/2 vários fluxos dividem uma conexão; um `GET` sem efeito colateral não precisa de proteção contra CSRF, e sem CORS outra origem não lê a resposta; qualquer cliente HTTP lê o fluxo, inclusive sistemas externos e a CLI | Só do servidor para o cliente; o `EventSource` não envia cabeçalhos próprios (na interface, a autenticação é o cookie); em HTTP/1.1 o navegador limita a 6 conexões por origem; proxies e compressão podem acumular a resposta e atrasar os eventos (no IIS com ARR, a verificar) |
| B. WebSocket | Bidirecional; muito difundido | A direção cliente → servidor não é necessária, porque as ações já são rotas da API; o navegador não aplica CORS ao WebSocket, então o servidor precisa conferir o `Origin` contra sequestro entre sites; reconexão e recuperação de eventos perdidos ficam por nossa conta; no IIS exige o recurso *WebSocket Protocol*; descrever na especificação OpenAPI é mais difícil |
| C. ASP.NET Core SignalR | Do próprio .NET, licença MIT; escolhe sozinho entre WebSocket, SSE e *long polling*; grupos e reconexão prontos | Protocolo próprio (negociação e *hub*) fora do modelo de rotas da API e da OpenAPI, o que complica o RF-017; sistemas externos precisariam do cliente SignalR; a reconexão não recupera eventos perdidos (a reconexão com estado cobre só quedas curtas), então o modelo de sequência abaixo continua necessário; uma dependência a mais na interface (`@microsoft/signalr`) |
| D. Consulta periódica da API | Nada novo: a interface já consulta a API (TanStack Query); funciona em qualquer rede | A latência mínima é o intervalo; a carga cresce com cada aba aberta e disputa as leituras do SQLite; acompanhar logs ao vivo fica ruim |
| E. gRPC-Web, por *streaming* do servidor | Reaproveitaria Protocol Buffers da ADR-007 | Exige tradução gRPC-Web; fora da OpenAPI; ruim para sistemas externos. Descartada |
| F. WebTransport | Moderno, sobre HTTP/3 | Suporte incompleto nos navegadores e no Kestrel; HTTP/3 no Windows Server 2019 indisponível. Descartada |

### Recuperação de eventos perdidos

| Opção | A favor | Contra |
| --- | --- | --- |
| I. Eventos como avisos, com a API como fonte de verdade: identificador sequencial, *buffer* em memória e evento `reset` quando há falha na sequência | Nenhuma gravação a mais no SQLite; o estado correto vem sempre das rotas de leitura, que já existem e já autorizam; a perda de eventos só atrasa a atualização, nunca a deixa errada | Depois de reiniciar o core, ou de uma queda longa, a interface recarrega os dados da tela |
| II. Tabela de eventos persistida, com recuperação exata após qualquer queda | Nenhum `reset`, mesmo após reiniciar | Uma gravação a mais por transição, disputando o único gravador do SQLite (ADR-004); retenção e limpeza da tabela; o RF-023 já guarda o histórico de estados, então duplicaria dados |

## Decisão

**A + I**, com a consulta periódica (D) como modo degradado.

1. **Transporte.** *Server-Sent Events* sobre a API pública, em HTTPS, com HTTP/2 quando o cliente aceita. Nenhuma biblioteca nova: o core escreve `text/event-stream` direto, e a interface usa o `EventSource` do navegador.
2. **Rotas** (nomes ilustrativos; a especificação da API os fixa):
   - `GET /api/v1/events`: transições de execuções, de execuções de etapa e de tentativas, mudanças da fila e estado dos agentes, filtradas pela autorização de quem pede e pelos filtros opcionais da rota (pasta, fluxo, execução).
   - `GET /api/v1/attempts/{id}/logs/stream`: linhas de log de uma tentativa, a partir de uma posição.
3. **Modelo dos eventos.** Cada evento é um aviso pequeno: tipo, identificador e pasta do recurso, novo estado, horário em UTC e versão do recurso. Nunca leva saídas, parâmetros, valores de variáveis nem segredos. A interface aplica o aviso ao cache do TanStack Query ou recarrega a consulta afetada. O estado correto vem sempre da API.
4. **Sequência e recuperação.** O identificador do evento é `<época>-<sequência>`. A época muda a cada partida do core, e a sequência cresce a cada evento. O core guarda os eventos recentes num *buffer* em memória. Na reconexão, o `Last-Event-ID` retoma a partir do último evento recebido. Se a época mudou ou o evento já saiu do *buffer*, o core envia `reset`, e a interface recarrega os dados da tela.
5. **Logs ao vivo.** Os logs já ficam gravados pelo core. O fluxo de logs lê a partir de uma posição (deslocamento), então a retomada é exata, sem depender do *buffer* de eventos.

### Regras do canal

- **Publicação depois da gravação.** O evento sai só depois de a transação que gravou a mudança ser confirmada (AP-05). Uma transação desfeita não gera evento.
- **Distribuição dentro do processo.** O publicador é um módulo do core, sem broker (AP-02). Os módulos publicam por uma interface. O transporte SSE fica na API, e nenhum módulo conhece o transporte.
- **Autorização por evento** (CA-015.4, T-08). Cada evento passa pelo mesmo critério de pasta e escopo de token das rotas de leitura (CA-017.4), contra uma cópia em memória das permissões de quem está conectado. A cópia é invalidada quando papéis, grupos ou tokens mudam. Uma revogação deve valer em até 5 segundos (proposta, Q-09.6). Fim de sessão, saída ou revogação de token fecham o fluxo.
- **Sessão.** O fluxo aberto não conta como atividade para a expiração por inatividade (RNF-002). Quando a sessão expira, o core envia `session-expired` e fecha o fluxo (Q-09.5).
- **Formato contra injeção** (T-09). O campo `data` de cada evento é um único JSON numa só linha, gerado pelo serializador. Assim, uma linha de log com quebras de linha ou com o texto `event:` não forja um evento. A interface continua exibindo logs como texto.
- **Limites** (valores provisórios, Q-09.6):
  - fluxos abertos por identidade e no total;
  - fila de envio por fluxo com tamanho fixo. Um cliente lento demais recebe `reset` e o fluxo é fechado; o core não acumula memória por ele;
  - logs enviados em lotes curtos, com tamanho máximo de linha e marca de truncamento;
  - comentário de *heartbeat* periódico para detectar conexões mortas e não cair no tempo ocioso de proxies;
  - valor `retry` do SSE com variação aleatória no cliente, para que a volta do core não traga todas as reconexões no mesmo instante.
- **Agregação.** Mudanças que afetam muitos recursos de uma vez são resumidas num só aviso, com frequência máxima. É o caso da posição na fila, que muda para todas as execuções enfileiradas a cada despacho (`queue.changed`, no máximo um por segundo, proposta). A interface então recarrega a página da fila que está mostrando (CA-015.2).
- **Sem compressão.** A resposta `text/event-stream` não passa pela compressão do core nem do IIS, que acumulariam os eventos.
- **Modo degradado.** Se o fluxo falhar repetidas vezes (por exemplo, um proxy que acumula a resposta), a camada de eventos da interface passa a consultar a API a cada 3 segundos, e a tela indica a atualização reduzida.
- **Especificação.** As rotas de eventos e o catálogo de tipos de evento entram na especificação OpenAPI e seguem as regras de versão da API (RNF-011). Um tipo novo de evento é mudança compatível. Mudar um tipo existente exige nova versão.

## Justificativa

- **Só uma direção é necessária.** As ações (disparar, cancelar, retomar) já são rotas da API, com autenticação, idempotência e auditoria. O canal só precisa levar avisos do core para a interface, e o SSE é exatamente isso.
- **É a API, não um canal à parte.** O SSE é uma rota `GET` comum. Autenticação, autorização por recurso, limite de taxa, registro e especificação OpenAPI valem do mesmo jeito. O RF-017 pede o canal "da própria API", e um sistema externo com token lê o fluxo com qualquer cliente HTTP. O WebSocket e o SignalR ficam ao lado do modelo de rotas, e o WebSocket ainda exige a conferência do `Origin`.
- **Nenhuma dependência nova** (RNF-012). O `EventSource` vem do navegador e o Kestrel escreve a resposta. O SignalR resolveria a escolha de transporte, mas não a recuperação de eventos perdidos, que é a parte difícil, e traria um protocolo próprio.
- **A correção não depende do canal.** Com os eventos como avisos e a API como fonte de verdade, perder um evento atrasa a tela, mas nunca a deixa errada. Isso também evita gravar cada evento no SQLite e disputar o único gravador (ADR-004). Pelo histórico de estados do RF-023, a API já responde qualquer recarga.
- **A meta tem folga.** A meta é de 5 segundos no p95 (CA-015.1). Um evento publicado depois da gravação, num processo local, deve levar bem menos de um segundo. O PoC-05 mede isso.
- **A carga é pequena.** Uma estimativa grosseira, a medir no PoC-05: no pico de 200 disparos por minuto, com uns dez passos por execução e três transições por passo, são cerca de 100 eventos por segundo. Com uns 300 bytes por evento, dá cerca de 30 KB/s por fluxo, ou 1,5 MB/s para 50 fluxos. É pouco para o core, e os filtros por pasta, fluxo e execução reduzem esse volume.
- **A consulta periódica fica como rede de segurança.** Ela já existe na interface, então o modo degradado custa pouco código. Uma rede que acumule respostas deixa a tela mais lenta, mas não parada.

## Consequências

- **Positivas.**
  - O RF-015 (tempo real e logs ao vivo) e o canal do RF-017 têm um desenho único.
  - Nenhuma dependência nova no core nem na interface.
  - Sistemas externos e a CLI podem acompanhar execuções pelo mesmo canal, dentro do escopo do token.
  - O CA-015.4 é verificável com o mesmo teste da matriz de permissões (CA-019.1).
- **Negativas e custos assumidos.**
  - Publicação depois da gravação, épocas, *buffer*, filtro de autorização, filas por fluxo e agregação são código da casa e precisam de testes, inclusive de concorrência (R-15).
  - Depois de reiniciar o core, as telas abertas recarregam os dados.
  - No navegador, o fluxo só se autentica pelo cookie de sessão, porque o `EventSource` não envia cabeçalhos próprios.
  - Sem HTTP/2, o limite de 6 conexões por origem pesa com várias abas abertas. A interface usa um fluxo de eventos por aba e no máximo um fluxo de logs.
  - Com o IIS na frente, o guia de instalação precisa documentar a configuração que evita o acúmulo da resposta (a confirmar no PoC-05).
- **O que precisa ser feito em decorrência.**
  - API: as rotas de eventos e de logs, o catálogo versionado de tipos de evento e a descrição de ambos na OpenAPI. Falta confirmar que o gerador do cliente (`openapi-typescript`, ADR-008) aceita respostas `text/event-stream`. Se não aceitar, a camada de eventos da interface tipa os eventos à parte, a partir do mesmo catálogo.
  - Core: a interface do publicador entre os módulos e a API, com publicação depois da confirmação da transação.
  - Interface: a camada de eventos da ADR-008, com o `EventSource`, a aplicação dos avisos ao cache, o tratamento de `reset` e `session-expired` e o modo degradado.
  - Testes: o CA-015.1 no teste de carga noturno (RNF-014), o CA-015.4 na matriz de permissões e testes de reconexão, de `reset`, de cliente lento e de injeção por log.
  - Implantação: com o IIS na frente, desligar o acúmulo de resposta do ARR e a compressão dinâmica para `text/event-stream`, e ajustar o tempo limite do proxy acima do intervalo de *heartbeat*.

## Validação

Antes da aceitação, um protótipo descartável (DEC-50), fora do `main`, numa branch `poc/poc-05-events`:

1. **Host .NET 10** (Kestrel com TLS e HTTP/2) com as duas rotas, mais um gerador que simula a máquina de estados do RF-023 na carga mista do RNF-014 (20 execuções simultâneas, picos de 200 disparos no mesmo minuto). Cada mudança é gravada num SQLite e publicada depois da confirmação.
2. **Latência.** Medir do momento da confirmação até a entrega na página, com 50 fluxos abertos (clientes HTTP mais Edge, Chrome e Firefox reais pelo Playwright). Meta proposta: p95 abaixo de 1 segundo, com folga sobre os 5 segundos do CA-015.1.
3. **CSP e hospedagem.** A CSP de referência da ADR-008 sem nenhuma violação. Com o IIS e o ARR na frente, os eventos chegam sem acúmulo, e o *heartbeat* mantém a conexão aberta além do tempo limite do proxy.
4. **Recuperação:**
   - uma queda de rede é retomada pelo `Last-Event-ID` sem perda nem duplicação;
   - o core reiniciado gera `reset` e a recarga da tela;
   - um cliente lento recebe `reset` e a memória do core fica limitada;
   - o fluxo de logs é retomado na posição certa.
5. **Autorização:**
   - um usuário sem papel na pasta não recebe nenhum evento dela (CA-015.4), conferido pela contagem do que chegou;
   - um papel removido com o fluxo aberto deixa de receber eventos em até 5 segundos;
   - a sessão expirada fecha o fluxo, e o fluxo aberto não renova a sessão;
   - um token restrito a um fluxo só recebe eventos dele (CA-017.4).
6. **Injeção.** Uma linha de log com quebras de linha e com o texto `event:` não forja nenhum evento (T-09).
7. **Memória.** Uma hora de carga com fluxos abrindo e fechando, sem crescimento contínuo da memória do core. O teste de 24 horas continua sendo do RNF-014.
8. **Windows Server 2019, 2022 e 2025**, com o Kestrel direto e com o IIS na frente.

Execução: host, gerador e testes de navegador no Linux. Os itens 3 (IIS) e 8 exigem o Windows Server e só serão declarados verificados se executados lá.

O que reabriria a decisão:

- o IIS com ARR acumular a resposta SSE sem nenhuma configuração que resolva (aí o IIS na frente deixaria de ser opção para quem usa eventos, ou o transporte seria revisto);
- a latência não atingir a meta, ou a memória crescer com a carga;
- os mantenedores preferirem o SignalR ou o WebSocket (Q-09.1).

## Questões para os mantenedores

| ID | Questão | Recomendação |
| --- | --- | --- |
| Q-09.1 | Transporte: SSE, WebSocket ou SignalR? | SSE, pelas razões da "Justificativa"; o SignalR é a segunda opção se a equipe preferir transporte automático e aceitar um protocolo fora da OpenAPI |
| Q-09.2 | Sistemas externos e a CLI usam o mesmo canal, descrito na OpenAPI, com token restrito ao escopo (CA-017.4)? E *webhooks* (o core chamando URLs externas)? | Sim para o mesmo canal, que é o que o RF-017 pede. *Webhooks* ficam fora da v1: não constam dos requisitos e exigiriam RF próprio (saída de rede do core, novas tentativas, assinatura) |
| Q-09.3 | Recuperação de eventos: *buffer* em memória com `reset` ou tabela de eventos no banco? | *Buffer* em memória com `reset`, com a API como fonte de verdade; tabela só se aparecer um requisito de recuperação exata após reiniciar |
| Q-09.4 | Logs ao vivo: fluxo próprio por tentativa, retomado pela posição no log gravado, ou dentro do fluxo geral de eventos? | Fluxo próprio por tentativa, aberto só no detalhe da execução, com envio em lotes de até 250 ms, linhas exibidas até 8 KB com marca de truncamento e no máximo 500 linhas por segundo por fluxo (o restante fica no log gravado e aparece na tela de histórico) |
| Q-09.5 | O fluxo de eventos aberto renova a sessão por inatividade? | Não: uma tela de operação aberta não deve manter a sessão viva para sempre (RNF-002). Na expiração, o core envia `session-expired` e a interface volta para o login |
| Q-09.6 | Limites provisórios do canal? | Alvo de projeto de 50 fluxos abertos; até 8 fluxos por identidade e 200 no total; *heartbeat* a cada 15 s; *buffer* dos últimos 10 minutos ou 10 000 eventos, o que vier primeiro; fila de 1 000 eventos por fluxo; revogação em até 5 s; todos configuráveis e revistos com as medições do PoC-05 |
| Q-09.7 | Modo degradado por consulta periódica quando o fluxo falha repetidas vezes? | Sim, a cada 3 s, com aviso na tela; mantém a meta de 5 s no pior caso, ao custo de mais leituras |
