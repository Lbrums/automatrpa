# ADR-013 — Canal de administração local entre a CLI e o core

**Estado:** Aceita em 04/11/2026 (DEC-85). Os mantenedores aprovaram as recomendações Q-13.1 a Q-13.6. Proposta em 04/11/2026. A abertura foi aprovada pela DEC-79 (Q-DM.2 do Modelo de dados) e pedida para correr em paralelo com o M0 e o M1 (DEC-83, Q-E6.3). O protótipo PoC-09 confirmou a proposta no Linux e no Windows Server 2019, 2022 e 2025 (seção "Resultado do protótipo"). Ele está na branch `poc/poc-09-admin-channel`, nunca integrada (DEC-50).
**Decisões relacionadas:** DEC-85, DEC-84, DEC-08, DEC-23, DEC-26, DEC-35, DEC-50, DEC-75, DEC-77, DEC-79, DEC-80, DEC-81, DEC-83
**Requisitos afetados:** RF-018 (CA-018.1, CA-018.3, CA-018.5), RF-019 (CA-019.6), RF-020 (CA-020.4, CA-020.5), RF-024 (CA-024.1), RF-026 (CA-026.4), RNF-002, RNF-003

## Contexto

O RF-018 divide a CLI em dois grupos de comandos. Os de **domínio** usam a API pública, com as permissões e a auditoria da interface. Os de **administração local** rodam só no servidor do core, por um administrador do sistema operacional:

- configuração inicial;
- catálogo de bibliotecas;
- credenciais de agentes;
- chave mestra, protetor, chave de recuperação e restauração do cofre;
- chave e origens de promoção;
- modo da instalação;
- autoaprovação;
- backup e restauração;
- diagnóstico.

Nenhum documento diz como esses comandos chegam ao core (Q-DM.2). As restrições já aprovadas são:

- **Fora da API pública.** Não existem rotas para esses comandos, e a tentativa pela API é recusada e auditada (CA-024.1, CA-026.4, CA-019.6; Especificação da API, seção 1).
- **O core é o único gravador** (AP-04). A CLI não abre o `platform.db` nem o `vault.db`.
- **Só o core abre a chave mestra** (ADR-012, F-11 do PoC-08). A chave CNG do protetor dá acesso só à conta do serviço e ao SYSTEM, e o administrador é recusado. A rotação, a ativação do protetor e a restauração rodam dentro do core, a pedido da CLI. O mesmo vale para a chave de promoção (ADR-010).
- **Quem pode** (CA-018.1). O comando falha fora do servidor do core ou sem privilégio de administrador do sistema.
- **Auditoria** (CA-020.5). A trilha registra o usuário do sistema operacional que executou o comando.
- **Segredos** (RF-018, RNF-003). Nunca vão como argumento de linha de comando. Alguns comandos levam segredos ao core: a senha do primeiro administrador, a chave privada do certificado TLS e, na restauração, a chave mestra recuperada pela CLI com o arquivo de recuperação (ADR-012).
- **Contas de vaga** (ADR-006). Rodam na mesma máquina, com integridade baixa, e nunca podem alcançar o canal.
- **Administradores do Windows controlam a instalação por desenho** (T-14). O canal não tenta proteger o core de um administrador, só de todos os outros.
- **Plataforma** (AP-08, RNF-012). Código específico do Windows nos módulos de plataforma; cada dependência nova precisa de justificativa.

## Alternativas

| Opção | A favor | Contra |
| --- | --- | --- |
| A. A CLI grava direto nos arquivos, com o core parado | Nenhum canal novo | Fere o AP-04 e exige parar o core; não resolve o cofre nem a chave de promoção, que a CLI não abre (ADR-012, ADR-010); duas implementações da mesma regra |
| B. Rotas na API pública com um papel "administrador local" e restrição a `127.0.0.1` | Uma só pilha | Contradiz a Especificação da API e os CA-024.1, CA-026.4 e CA-019.6; a identidade seria um usuário da aplicação, não o do sistema operacional (CA-020.5); um proxy reverso na mesma máquina (IIS, ADR-008) faz toda requisição parecer local |
| C. HTTPS em `127.0.0.1` com autenticação integrada do Windows (Negotiate) | Identidade do sistema operacional | Porta TCP a mais, com o certificado, a política de autenticação e os ataques de reflexão do NTLM; a autenticação integrada fica ao lado do resto do produto, que não a usa |
| D. Arquivo de token legível só por Administradores, numa porta local | Simples | A identidade é de quem lê o arquivo, e não de quem executa (CA-020.5 fica sem garantia); o token pode vazar |
| E. Pasta de comandos com ACL, lida pelo core | Sem conexão | Identidade pelo dono do arquivo, que um administrador troca; resposta assíncrona e progresso difíceis; estado de pedidos pela metade |
| **F. Pipe nomeado do Windows servido pelo core, com a identidade do cliente lida do token** | Local por natureza (clientes remotos recusados); identidade do sistema operacional por conexão; DACL e rótulo de integridade do próprio Windows; sem porta TCP; o .NET 10 serve HTTP/2 e gRPC por pipe no Kestrel, a pilha da ADR-007 | Específico do Windows (fica no módulo de plataforma; no Linux, *socket* Unix só para desenvolvimento); exige conferir o servidor do pipe antes de enviar dados |

## Decisão

O canal de administração local é um **pipe nomeado do Windows servido pelo próprio core**, com HTTP/2 e gRPC por cima, num host separado do da API pública. Regras:

1. **Endereço.** `\\.\pipe\automatrpa-admin-<id da instalação>`, servido só enquanto o serviço do core está de pé, em qualquer estado dele (configuração inicial, manutenção, operação). O host do pipe é outro Kestrel no mesmo processo. Nenhuma rota dele existe nos *listeners* TCP, e nenhuma rota da API existe nele.
2. **DACL e rótulo.** O dono do pipe é a conta do serviço do core. A DACL dá controle total ao serviço e ao SYSTEM e só leitura e escrita a Administradores (Q-13.1). O rótulo obrigatório padrão (integridade média, sem escrita para cima) deixa de fora os processos de integridade baixa, como os das contas de vaga (ADR-006). O .NET cria o pipe recusando clientes remotos (`PIPE_REJECT_REMOTE_CLIENTS`).
3. **Autorização no core, a cada chamada.** O core lê o token do cliente do pipe e só aceita um token com o grupo Administradores **habilitado** (administrador elevado) e integridade alta, ou o SYSTEM, vindo da mesma máquina. Nenhum campo da mensagem diz quem é o chamador.
4. **Auditoria.** Cada chamada vai para a trilha do RF-020, aceita ou recusada. O registro leva o usuário e o SID do sistema operacional, o tipo de logon, a sessão, o processo cliente, a ação e o resultado (CA-020.5). O conteúdo das mensagens nunca é registrado.
5. **A CLI confere o servidor antes de enviar.** Ao conectar, a CLI compara o processo que serve o pipe com o processo do serviço do core informado pelo gerenciador de serviços. Se não for o mesmo, ela não envia nada e avisa. A CLI conecta no nível de personificação **identificação**: o servidor lê o token, mas não pode agir em nome do administrador.
6. **Protocolo.** Protocol Buffers versionados, como na ADR-007, com um serviço `LocalAdmin` por versão. Os comandos longos (rotação, restauração, backup) devolvem o progresso em *stream*. Os comandos exclusivos são recusados com `FAILED_PRECONDITION` enquanto outro roda. Segredos viajam em campos marcados como secretos: o core os zera depois do uso e nunca os registra.
7. **Core parado.** A CLI diz que o core não está rodando e para. Ela nunca cai para os arquivos. Para os comandos que exigem o core sem execuções (restauração, migração), o core sobe em **modo de manutenção**: só o canal local responde, a API devolve 503 e nada é despachado.
8. **Linux só para desenvolvimento.** O mesmo serviço sobre *socket* Unix num diretório 0700 da conta do core, com a identidade por `SO_PEERCRED` e só o `root` aceito. Não é plataforma suportada (DEC-45).
9. **Servidor do agente.** Com a Q-R7.3 aprovada (DEC-84), o agente serve um canal igual no próprio servidor, com os mesmos itens 2 a 6, para a rotação das senhas de vaga e o diagnóstico. A gravação na auditoria vai para o core pelo protocolo do agente.

## Justificativa

- **É o único caminho que dá a identidade do sistema operacional por conexão sem porta de rede.** O token do cliente do pipe é o que o Windows autenticou. O CA-020.5 e o CA-018.1 saem dele sem nada a mais.
- **Três barreiras independentes, todas do Windows:** a recusa de clientes remotos, a DACL e o rótulo de integridade. Por cima delas, a regra do core, que é a que se testa.
- **Mantém o AP-04 e as ADR-010 e ADR-012 como estão.** Quem grava e quem abre as chaves continua sendo o core.
- **Sem dependência nova.** O Kestrel do .NET 10 serve HTTP/2 em pipe nomeado, e o gRPC e o Protocol Buffers já são dependências da ADR-007.
- **As opções A a E** ferem uma restrição aprovada (A e B) ou entregam uma identidade mais fraca com mais superfície (C, D e E).

## Consequências

- **Positivas:**
  - Os comandos locais do RF-018, das ADR-010 e ADR-012 e da Q-06.5 ganham um caminho único, testável no CI (N3, Estratégia de testes).
  - A matriz de permissões da API não muda.
- **Negativas e custos assumidos:**
  - O canal é código de plataforma do Windows, com P/Invoke, e o Linux só tem a versão de desenvolvimento.
  - **Um administrador sem elevação é recusado.** Ele precisa abrir o terminal como administrador. A mensagem da CLI diz isso.
  - **O que o Windows recusa antes do core não chega à auditoria do produto.** Com a DACL estreita, um usuário comum nem abre o pipe (F-1 do PoC-09). A recusa só aparece no log de segurança do Windows, se a auditoria de acesso a objetos estiver ligada (Q-13.1).
  - A auditoria não tem o caminho do executável do cliente, só o processo e a sessão (F-7).
  - Sessões remotas de administração (WinRM, SSH) só funcionam com um token elevado. Para contas locais isso depende da política de UAC remoto (Q-13.3).
- **O que precisa ser feito:**
  - Um módulo de plataforma do canal no core e na CLI, com a interface do canal e as duas implementações: pipe e *socket* Unix.
  - O serviço `LocalAdmin` versionado no mesmo repositório de `.proto` da ADR-007.
  - O modo de manutenção do core.
  - Os casos de teste da seção Validação no N3.
  - Atualizar a Especificação da API (seção 1), o Modelo de dados (Q-DM.2) e a Arquitetura v0.

## Resultado do protótipo

O PoC-09 (04/11/2026) rodou no Linux, com *socket* Unix, e no Azure, no Windows Server 2019, 2022 e 2025, com o UAC ligado. Detalhes em `FINDINGS.md` na branch `poc/poc-09-admin-channel`. O resultado foi igual nas três versões do Windows.

O core do protótipo é um serviço com conta virtual que serve o pipe com HTTP/2 e gRPC (os pacotes e versões da ADR-007). O protótipo comparou duas DACLs:

- **estreita:** só Administradores e SYSTEM abrem o pipe;
- **larga:** qualquer usuário autenticado conecta, e o core decide.

| Quem chama | DACL estreita | DACL larga |
| --- | --- | --- |
| SYSTEM | Aceito | Aceito |
| Administrador elevado | Aceito | Aceito |
| Administrador em tarefa agendada com nível "limitado" | Aceito: o logon de lote não tem token dividido (F-2) | Aceito |
| Administrador com token filtrado (Administradores só para negação) | Recusado pelo Windows, sem chegar ao core | Recusado pelo core e auditado |
| Usuário comum | Recusado pelo Windows | Recusado pelo core e auditado |
| Processo de integridade baixa, mesmo de administrador | Recusado pelo Windows | Recusado pelo Windows |
| Cliente em outra VM, por SMB, com o token completo do administrador do alvo | Recusado pelo Windows; um pipe padrão do alvo abre na mesma sessão | Não medido |
| CLI no servidor por WinRM, a partir de outra VM (logon de rede, token completo) | Aceito, com o tipo de logon `network` na auditoria | Não medido |

- **Custo.** Conectar e fazer uma chamada leva de 1,6 a 2,3 ms no p50 e até 7,8 ms no p95. A primeira conexão de um processo leva até cerca de 0,3 s.
- **Comandos exclusivos e progresso.** Um segundo comando exclusivo em paralelo foi recusado com `FAILED_PRECONDITION`, e o progresso chegou em *stream*.
- **Segredo.** O valor falso enviado chegou ao core, que devolveu só o SHA-256, e não aparece em nenhuma linha de auditoria.
- **Core parado.** A CLI diz que o core não responde, depois do tempo limite de conexão, e não faz mais nada.
- **DACL aplicada.** O core leu do próprio pipe a DACL que o Windows aplicou. Administradores e usuários recebem leitura e escrita sem o direito de criar instâncias: só o serviço e o SYSTEM criam instâncias do pipe.
- **Conferência do servidor pela CLI.** O processo do pipe bateu com o do serviço, informado pelo gerenciador de serviços, em todas as chamadas de administradores e do SYSTEM. Um usuário comum não consegue consultar o serviço, e a CLI dele não envia nada. Não foi medido o caso de outro processo ocupar o nome do pipe com o core parado (F-5). Os testes do N3 do produto precisam cobri-lo.

Ajustes que o protótipo trouxe:

- **"Administrador do sistema operacional" é um token com o grupo Administradores habilitado, em qualquer tipo de logon.** Inclui tarefas agendadas e serviços, além do terminal elevado. Essa é a fronteira da T-14. Só o token filtrado pelo UAC fica de fora (F-2).
- **A recusa a clientes remotos vem do próprio pipe** (F-3). O .NET sempre cria o pipe com `PIPE_REJECT_REMOTE_CLIENTS`. O core confere também o nome do computador do cliente, como segunda barreira.
- **O core não lê o caminho do executável do cliente** (F-7): a conta do serviço não abre os processos de administradores nem do SYSTEM. A auditoria guarda o processo e a sessão, além do usuário que o CA-020.5 pede.

## Validação

Casos permanentes do N3, nas três versões do Windows Server:

- quem o core aceita e quem ele recusa: elevado, filtrado, comum, integridade baixa, SYSTEM e conta de vaga;
- cliente remoto recusado;
- a CLI recusa um servidor que não é o serviço do core;
- comando exclusivo recusado em paralelo;
- segredo ausente dos registros;
- core parado e modo de manutenção.

O que reabriria a decisão:

- uma versão suportada do Windows Server sem serviço de pipe no Kestrel;
- a necessidade de administrar o core de outra máquina, o que o RF-018 hoje proíbe.

## Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 04/11/2026 (DEC-85).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-13.1 | DACL estreita (só Administradores e SYSTEM abrem o pipe, e a recusa de outros usuários fica fora da trilha do produto) ou larga (usuários autenticados conectam, e o core recusa e audita)? | **Estreita.** O PoC-09 mostrou as duas funcionando. Com a estreita, nenhuma conta sem papel no canal chega ao código do core que interpreta HTTP/2 e gRPC. A recusa que fica fora da trilha é a de quem não é administrador, e a documentação de instalação mostra como registrá-la no log de segurança do Windows (auditoria de acesso a objetos). A larga é a alternativa se a auditoria de toda tentativa no produto pesar mais |
| Q-13.2 | Exigir o grupo Administradores habilitado (administrador elevado) ou o SYSTEM, e recusar o administrador com token filtrado? | Sim. É o que o CA-018.1 pede por "privilégio de administrador do sistema" |
| Q-13.3 | Aceitar comandos em sessões remotas de administração (WinRM, SSH), em que a CLI roda no servidor com um logon de rede elevado? | **Sim.** A CLI continua rodando no servidor, como pede o CA-018.1, e o PoC-09 mostrou o WinRM aceito com o token do administrador. A auditoria registra o tipo de logon. Para contas locais, o UAC remoto exige `LocalAccountTokenFilterPolicy=1`, o que é decisão de cada empresa; contas de domínio não precisam disso. O SSH não foi medido |
| Q-13.4 | Protocolo: gRPC com Protocol Buffers sobre o pipe, como na ADR-007? | Sim |
| Q-13.5 | Modo de manutenção do core para a restauração e as migrações, em vez de a CLI gravar com o core parado? | Sim |
| Q-13.6 | Aplicar o mesmo canal no servidor do agente, se a Q-R7.3 for aprovada? | Sim. A Q-R7.3 foi aprovada (DEC-84) |
