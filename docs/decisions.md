# AutomatRPA — Registro de decisões e ADRs

> Atualizado em 2026-10-31 · Autor: Luciano Brum Silva

## Como usar este registro

Este registro é a fonte de verdade de todas as decisões do projeto: substitui as tabelas de decisões do Relatório de Descoberta e das especificações, que passam a apontar para cá.

- **DEC-nn** registra uma decisão aprovada pelos mantenedores, em uma linha, com a referência de onde foi discutida.
- **ADR-nnn** documenta uma decisão arquitetural significativa no formato contexto, alternativas, decisão, justificativa e consequências.
- Uma decisão nunca é apagada: quando muda, recebe estado "Substituída por" e a nova decisão aponta para a antiga.
- Estados de ADR: Proposta, Aceita, Substituída, Rejeitada.
- Este registro está em `docs/decisions.md`; os ADRs ficam em `docs/adr/ADR-nnn-titulo.md`, a partir do modelo `docs/adr/TEMPLATE.md` (RNF-018).

## Registro de decisões

Setenta e oito decisões aprovadas: DEC-01 a DEC-54 em 20/10/2026, DEC-55 a DEC-60 em 21/10/2026, DEC-61 a DEC-65 em 22/10/2026, DEC-66 a DEC-71 em 25/10/2026, DEC-72 a DEC-75 em 30/10/2026 DEC-76 e DEC-77 em 31/10/2026 e DEC-78 em 03/11/2026, agrupadas por tema. As DEC-66 a DEC-71 foram tomadas por delegação dos mantenedores (24/10/2026: liberdade de decisão sobre as questões e ADRs restantes da PoC-01, com conferência no pull request). A DEC-51 foi substituída pela DEC-55 e a DEC-14 pela DEC-72; a DEC-02 e a DEC-33 foram complementadas por decisões posteriores.

| ID | Decisão | Referência |
| --- | --- | --- |
| DEC-01 | Plataforma independente; o produto de referência é só referência funcional | Relatório de Descoberta |
| DEC-02 | Criação híbrida: formato declarativo como fonte única, SDK de etapas, edição visual opcional; público principal são desenvolvedores (complementada pela DEC-25) | Relatório de Descoberta |
| DEC-03 | Prioridade: formato e SDK, interface de operação, visualização somente leitura, editor visual | Relatório de Descoberta |
| DEC-04 | Automação de interface gráfica abrange web e desktop | Relatório de Descoberta |
| DEC-05 | Contrato de etapa neutro em linguagem, com SDKs para Python e C# | RF-004 |
| DEC-06 | Execução desktop na v2 | Relatório de Descoberta |
| DEC-07 | Migração de procedimentos do produto de referência fora do escopo, no momento | Relatório de Descoberta |
| DEC-08 | Core sem interface gráfica, operado por CLI; usuários pela interface web | Arquitetura v0 |
| DEC-09 | Core em Windows Server na v1 | RNF-001 |
| DEC-10 | Interface acessada pela rede interna por vários usuários | RF-016 |
| DEC-11 | Escopo da v1 conforme o Relatório de Descoberta, seção 3 | Relatório de Descoberta |
| DEC-12 | Uma organização por instalação | Relatório de Descoberta |
| DEC-13 | SDK Python na v1; SDK C# depois | RF-005 |
| DEC-14 | Nome AutomatOS, sujeito a verificação de conflito (R-11) (**Substituída por DEC-72**) | Relatório de Descoberta |
| DEC-15 | Código e documentação técnica em inglês; interface internacionalizada, v1 em pt-BR | RNF-017 |
| DEC-16 | Desenvolvimento do zero, sem nada derivado do produto de referência | Relatório de Descoberta |
| DEC-17 | Licença Apache-2.0 com DCO, sem CLA | ADR-001 |
| DEC-18 | Governança por mantenedores fundadores; diferenciação comercial pela marca e pela autoria | ADR-001 |
| DEC-19 | Só construções estruturadas de controle, sem saltos arbitrários | RF-002 |
| DEC-20 | Subfluxo síncrono na v1, com profundidade máxima | RF-002 |
| DEC-21 | Retomada manual a partir da etapa que falhou | RF-009 |
| DEC-22 | Etapa sem declaração de idempotência é não idempotente | RF-003, RF-009 |
| DEC-23 | Bibliotecas Python só por catálogo homologado, gerido pela CLI | RF-024 |
| DEC-24 | Prioridade de fila estrita | RF-008 |
| DEC-25 | IDE web como caminho principal; SDK local opcional, só em desenvolvimento | RF-025 |
| DEC-26 | Modo da instalação na configuração inicial: Produção, Desenvolvimento ou Misto | RF-026 |
| DEC-27 | Promoção exige aprovador; autoaprovação permitida e auditada | RF-027 |
| DEC-28 | Histórico de versões interno, exportável em texto compatível com Git | RF-025, RF-027 |
| DEC-29 | Disparo de agenda perdido: executar uma vez dentro da tolerância, senão ignorar; sempre registrar | RF-007 |
| DEC-30 | Calendários de dias úteis e feriados como P0 | RF-022 |
| DEC-31 | Cofres externos fora da v1, com interface de provedor prevista | RF-011 |
| DEC-32 | Agendas por ambiente, fora do pacote de promoção | RF-007 |
| DEC-33 | Saídas de etapas imutáveis; valores comuns em configurações por ambiente (complementada pela DEC-41) | RF-010 |
| DEC-34 | Lista de fluxos autorizados por segredo; livre em desenvolvimento | RF-011 |
| DEC-35 | Mudança de modo só pela CLI local, auditada | RF-026 |
| DEC-36 | Active Directory via LDAP na v1; OIDC e SAML depois | RF-019 |
| DEC-37 | Pastas de fluxos com papéis por pasta | RF-019 |
| DEC-38 | Navegador só em segundo plano na v1 | RF-013 |
| DEC-39 | Dados tabulares em SQLite por execução; banco da plataforma só com metadados; etapa SQL local | RF-010, RF-014 |
| DEC-40 | Etapa SQL com SQL Server e PostgreSQL na v1 | RF-014 |
| DEC-41 | Estado persistente opcional por fluxo, incluindo variáveis globais | RF-028 |
| DEC-42 | Variáveis persistentes P0, tabelas P1; globais graváveis só por fluxos autorizados | RF-028 |
| DEC-43 | Notificação nativa por e-mail em falha (P0) | RF-015 |
| DEC-44 | Diagrama somente leitura do fluxo na v1 | RF-015 |
| DEC-45 | Windows Server 2019, 2022 e 2025; cada versão sai com o fim do suporte da Microsoft | RNF-001 |
| DEC-46 | Sem garantia de compatibilidade em 0.x; a partir da 1.0, duas versões menores e seis meses | RNF-011 |
| DEC-47 | Construir o AutomatRPA como produto próprio | ADR-002 |
| DEC-48 | Core, agente e CLI em C# sobre .NET 10 LTS; núcleo durável próprio | ADR-003 |
| DEC-49 | Meta de 200 fluxos e 20 execuções simultâneas em um servidor | RNF-014 |
| DEC-50 | Código da PoC-01 descartável | Plano da PoC-01 |
| DEC-51 | PoC em máquinas Windows Server sob demanda na AWS (**Substituída por DEC-55**) | Plano da PoC-01 |
| DEC-52 | PoC compara SQLite e PostgreSQL | Plano da PoC-01 |
| DEC-53 | Propostas P-01 a P-05 do modelo de ameaças aprovadas | Arquitetura v0 |
| DEC-54 | Princípios AP-02 a AP-05 como base da PoC-01, sujeitos às medições | Arquitetura v0 |
| DEC-55 | PoC em máquinas Windows Server sob demanda no Azure, provisionadas e operadas pelo Azure CLI; substitui a DEC-51. Não altera a restrição de implantação do produto (C-07) | Plano da PoC-01; aprovada pelos mantenedores em 21/10/2026 |
| DEC-56 | ADR-007: Parte 1 (agente–core) aceita, com regras de lease, recusa de despacho e conexão; HTTP/2 com TLS verificado no Windows Server 2019, sem necessidade da contingência WebSocket. Parte 2 segue proposta até a medição da Trilha A | ADR-007; PoC-01 Trilha B (Q-B1, Q-B2, Q-B6 a Q-B9); aprovada em 21/10/2026 |
| DEC-57 | Nomes em inglês dos estados da execução: queued, running, succeeded, failed, cancelled, expired | RF-023; PoC-01 Trilha B (Q-B3); aprovada em 21/10/2026 |
| DEC-58 | Na falha de um ramo paralelo, irmãos aguardando retentativa contam como em andamento e são cancelados | RF-002; PoC-01 Trilha B (Q-B4); aprovada em 21/10/2026 |
| DEC-59 | Resultado recusado por chegar após a reatribuição aparece no detalhe da tentativa, sem estado nem notificação novos | RF-015, RF-009; PoC-01 Trilha B (Q-B5); aprovada em 21/10/2026 |
| DEC-60 | Trilha A da PoC-01 fica pendente, com a equipe; a preparação da Trilha C pode começar antes, mas sua medição final espera o mecanismo da Trilha A | Plano da PoC-01; aprovada em 21/10/2026; alterada pela DEC-66 |
| DEC-61 | Banco da plataforma: SQLite na v1, atrás de uma interface do módulo de persistência (direção aprovada da ADR-004; aceitação formal após a medição final da Trilha C) | ADR-004; PoC-01 Trilhas B e C; aprovada em 22/10/2026; concluída pela DEC-68 |
| DEC-62 | ADR-007, regra 8: o core só trata uma tentativa como desconhecida pelo agente quando o sinal de vida comprova que o despacho foi recebido; o agente registra a tentativa ao receber o despacho e encerra a tentativa antiga ao receber uma nova da mesma etapa | ADR-007; PoC-01 Trilha C (Q-C1, defeito C-5); aprovada em 22/10/2026 |
| DEC-63 | O limite global de concorrência de cada instalação vem da capacidade do servidor (padrão do instalador a partir do guia de dimensionamento), com alerta quando a CPU passa de 85% de forma sustentada; a prioridade dos processos de etapa em relação ao core e ao agente é insumo da ADR-006 | RNF-014, RF-008; PoC-01 Trilha C (Q-C2); aprovada em 22/10/2026; valor padrão na DEC-70 |
| DEC-64 | Dimensionamento pelo ciclo de trabalho (fração do tempo de uma execução usando CPU) de cada tipo de carga. Premissa inicial, a validar com os primeiros adotantes (R-17): navegador 30%, API 10%, dados 90% (carga mista cerca de 40%). Servidor de referência provisório: 16 vCPU e 32 GB, até a medição final da Trilha C | RNF-014; PoC-01 Trilha C (Q-C3); aprovada em 22/10/2026; servidor de referência confirmado pela DEC-70 |
| DEC-65 | Rodada final da Trilha C: assinatura com quota regional de pelo menos 40 vCPU em família de uso geral, máquina de Apoio não burstable de 2 vCPU, patamares de 15 minutos e teste de 24 horas; a obtenção da assinatura é providência da equipe | Plano da PoC-01; PoC-01 Trilha C (Q-C4); aprovada em 22/10/2026; complementada pela DEC-67 |
| DEC-66 | Trilha A da PoC-01 considerada concluída pelos mantenedores; as evidências e a proposta da ADR-006 ficam com a equipe e não constam deste repositório. A medição final da Trilha C deixa de esperar o mecanismo de isolamento (altera a DEC-60) e o custo dele entra como margem no guia de dimensionamento até a ADR-006 | Plano da PoC-01; mantenedores em 24/10/2026 |
| DEC-67 | Rodada final da Trilha C na quota disponível: perfil Mínimo (4 vCPU) nas três versões do Windows Server, Apoio não burstable de 2 vCPU, patamares de 15 minutos na carga mista e teste longo no 2022 (20 h; previsto 24 h, interrompido pelo limite da tarefa agendada da PoC); perfis Base, de referência e de alto desempenho por cálculo. A assinatura de 40 vCPU da DEC-65 não foi obtida; antes da 1.0, a meta é confirmada no servidor de referência (R-18) | Plano da PoC-01; relatório da PoC-01; delegação de 24/10/2026 |
| DEC-68 | ADR-004 aceita: SQLite como banco da plataforma na v1, atrás de uma interface do módulo de persistência | ADR-004; PoC-01 Trilhas B e C; delegação de 24/10/2026 |
| DEC-69 | ADR-007 Parte 2 (contrato agente–etapa) aceita, validada nas Trilhas B e C nas três versões; o custo do mecanismo de isolamento no início da tentativa fica com a ADR-006. Padrões da regra 4: sinal de vida 2 s, lease 7 s, perda 10 s | ADR-007; PoC-01 Trilhas B e C; delegação de 24/10/2026 |
| DEC-70 | RNF-014 com valores finais: metas de latência mantidas; servidor de referência de 16 vCPU e 32 GB (confirma a DEC-64); limite global padrão do instalador de 1,25 execução por vCPU, até 20 (DEC-63); prioridade abaixo do normal para as etapas não adotada, por não ter efeito medido | RNF-014; relatório da PoC-01; delegação de 24/10/2026 |
| DEC-71 | PoC-01 encerrada; o código das branches da PoC não é integrado (DEC-50); os testes de falhas injetadas e de reconciliação viram testes permanentes do produto (RNF-005, R-15); os princípios AP-02 a AP-05 passam de base da PoC (DEC-54) a aprovados | Relatório da PoC-01; delegação de 24/10/2026 |
| DEC-72 | Nome do projeto passa a ser AutomatRPA (substitui a DEC-14): "Automatos" tem marca registrada no INPI e "AutomatRPA" não tem registro, segundo busca dos mantenedores. Os repositórios GitHub, o domínio e os nomes de pacotes seguem o novo nome; o R-11 continua aberto até a busca nos mercados-alvo e o registro da marca | R-11; mantenedores em 30/10/2026 |
| DEC-73 | ADR-005 aceita: fluxo em YAML num subconjunto restrito, com JSON Schema publicado; estrutura em árvore de blocos; expressões em CEL com extensões da plataforma (decimal, datetime com fuso, calendários) e limite de custo; validador único em C#, chamado pelo SDK Python por meio da CLI; versões exatas de tipos de etapa e subfluxos; concorrência e sobreposição na configuração do fluxo por ambiente. Responde a Q-01 e aprova o RF-001 | ADR-005; protótipo PoC-02; mantenedores em 30/10/2026 (recomendações Q-05.1 a Q-05.6) |
| DEC-74 | ADR-008 aceita: interface em React com TypeScript, empacotada como arquivos estáticos sem recursos externos; editor da IDE em CodeMirror 6; validação sempre pela API do core (validador único da ADR-005); interface e API na mesma origem, servidas pelo core, com o IIS na frente como proxy opcional; CSP sem `unsafe-inline` e `unsafe-eval` em scripts e com *nonce* de estilos; rastros do Playwright só para download na v1; só realce de sintaxe para Python na v1; base comum aprovada (Vite, React Aria, FormatJS, TanStack Query, cliente gerado da OpenAPI, Vitest, Playwright, axe-core) | ADR-008; protótipo PoC-03 (Windows Server 2025 com Edge e Firefox); mantenedores em 30/10/2026 (recomendações Q-08.1 a Q-08.6) |
| DEC-75 | ADR-006 aceita: cada tentativa roda num Job Object, sob uma conta local por vaga (logon de lote), com o token rebaixado a integridade baixa, num diretório próprio com rótulo baixo e permissões explícitas, e com regra do Firewall do Windows por conta de vaga para o RF-029; o fim da tentativa encerra o Job, varre a conta da vaga e remove o diretório. Validada pela suíte de contenção dos onze casos da Trilha A, contidos em M2 nas três versões, com o controle M0 contendo 5 de 11. Responde a Q-06.1 a Q-06.5: M2 adotado; *sandbox* do Chromium ligado, sem as restrições de interface do Job; padrões de 2 GB de memória do Job e 64 processos, sem teto de CPU, configuráveis; contêineres Windows fora da v1; rotação das senhas de vaga pela CLI local, sem rotação automática | ADR-006; suíte de contenção no PoC-04 (Windows Server 2019, 2022 e 2025); RNF-004, RF-029, CA-024.3; mantenedores em 30/10/2026 |
| DEC-76 | ADR-009 aceita: o canal de eventos em tempo real é *Server-Sent Events* sobre a API pública (`GET /api/v1/events` e um fluxo de logs por tentativa), com avisos publicados depois da gravação, identificador época-sequência, *buffer* em memória com `reset`, autorização por evento, fluxo que não renova a sessão e consulta a cada 3 s como modo degradado. Validada pelo PoC-05 no Linux e no Windows Server 2019, 2022 e 2025. Responde a Q-09.1 a Q-09.7 com as recomendações. Com o IIS na frente, exige ARR com `bufferChunkedResponses="false"`, HTTP/2 desligado no http.sys e `text/event-stream` fora da compressão; o core servindo direto é a instalação recomendada para o canal | ADR-009; PoC-05; RF-015, RF-017, CA-015.1, CA-015.4, CA-017.4; mantenedores em 31/10/2026 |
| DEC-77 | ADR-010 aceita: pacote de promoção em ZIP com manifesto (SHA-256 de cada arquivo e hash do conteúdo), assinado num envelope DSSE com ECDSA P-256 e SHA-256; algoritmo dado pela versão do formato e pela chave cadastrada; chave CNG da máquina, não exportável, com controle total só para a conta de serviço do core (que apaga as chaves aposentadas), TPM ou HSM como opção e sem cópia de segurança; origens cadastradas pela CLI local por chave pública, com conferência da impressão digital; importação defensiva na ordem estrutura, assinatura, manifesto e arquivos, validações do RF-027, idempotente; sem assinatura na promoção interna do modo Misto. Validada pelo PoC-06 no Linux e no Windows Server 2019, 2022 e 2025, com TPM. Responde a Q-10.1 a Q-10.7 com as recomendações; limites de 100 MB, 10 000 arquivos, 200 MB descompactados e 8 MB de manifesto, configuráveis. Altera o RF-018 (comandos da chave e das origens) e o RF-020 (eventos da chave, das origens e das importações) | ADR-010; PoC-06; RF-027, CA-027.2, CA-027.4, RF-018, RF-020, T-05; mantenedores em 31/10/2026 |
| DEC-78 | ADR-011 aceita: o validador de JSON Schema do produto é o `Corvus.Text.Json.Validator` (Apache-2.0), fixado com hash e atualizado só por PR, atrás de uma interface do módulo de validação; esquemas publicados no draft 2020-12 com vocabulário restrito de palavras-chave conferido no CI; `pattern` no subconjunto comum ao ECMA-262 e ao .NET e avaliados só pelo validador; mensagens da plataforma a partir de códigos e locais; ramo de `oneOf` escolhido pelo esquema; suíte oficial e corpus de fluxos como barreira de atualização. Validação estrutural própria como alternativa. Validada pelo PoC-07 no Linux. Responde a Q-11.1 a Q-11.7 com as recomendações | ADR-011; PoC-07; ADR-005; RF-001, CA-001.2, CA-001.3, CA-025.2, RNF-012, RNF-017; mantenedores em 03/11/2026 |
| DEC-79 | Modelo de dados aceito: nenhum dado de execução no banco da plataforma (cada execução tem o seu `run.db`); uma transação por mudança de estado, com histórico e auditoria; dados gravados antes do estado; imutabilidade e máquinas de estados garantidas por gatilhos; três níveis de retenção com padrões de 30 dias (dados da execução), 90 dias (histórico detalhado) e 365 dias (resumo), configuráveis por ambiente; pastas planas; autorização pela pasta atual do fluxo; transições de etapa e de tentativa aprovadas; rascunhos só no navegador e publicação idêntica sem versão nova; arquivos de tipos de etapa endereçados por conteúdo; UUIDv7 e milissegundos inteiros; Identidade e Configuração como módulos; execuções antigas lidas pelo código da versão delas. Abre uma ADR para o cofre (ADR-012) e outra para o canal de administração local, ainda não aberta. Responde a Q-DM.1 a Q-DM.11 com as recomendações | Modelo de dados; RF-010, RF-019, RF-023, RF-025, RNF-016, RNF-020; mantenedores em 03/11/2026 |
| DEC-80 | Especificação da API aceita: `/api/v1` com ambiente como parâmetro e identificadores únicos na instalação; sessão por cookie com `X-CSRF-Token` e tokens `Bearer` para CLI (12 h, configurável) e contas de serviço; erros RFC 9457, paginação por cursor até 200 itens, `Idempotency-Key`, ETag, descontinuação por cabeçalhos; 404 para recurso fora do alcance e 403 para permissão que falta; durações em milissegundos e horários RFC 3339 com `Z`. Altera o RF-019: dez permissões novas na matriz, Desenvolvedor cancela e retoma as execuções que disparou em desenvolvimento, Administrador de qualquer ambiente cria usuários e o de cada ambiente concede papéis nele, contas de serviço sem papéis, com escopo limitado a disparo, status, dados e métricas, importação de pacote pelo Aprovador. Altera o RNF-002: `GET /health/live` sem credencial, só com o estado. Responde a Q-AP.1 a Q-AP.12 com as recomendações | Especificação da API; RF-017, RF-019, RNF-002, ADR-009, ADR-010; mantenedores em 03/11/2026 |
| DEC-81 | ADR-012 aceita: cofre em envelope de dois níveis com AES-256-GCM (chave de dados por versão de segredo, cifrada pela chave mestra AES-256; dados associados prendem cada bloco ao cofre, segredo, versão, ambiente, tipo e chave); valores em `vault.db` com `secure_delete`; chave mestra protegida por chave RSA CNG da máquina, não exportável, com DACL só para o serviço do core e o SYSTEM (RSA-3072 no provedor de software, RSA-2048 no TPM ou HSM como opção); DPAPI recusado; cópia de recuperação de cada chave mestra cifrada com um par de chaves de recuperação criado na configuração inicial, cuja chave privada sai uma vez num PKCS#8 cifrado por frase secreta (PBKDF2-HMAC-SHA256, 600 000 iterações, mínimo de 16 caracteres) e fica fora do servidor; rotação e troca de protetor feitas pelo core numa transação, sem indisponibilidade; restauração pela CLI local com a chave de recuperação; sem dependência nova. Validada pelo PoC-08 no Linux e no Windows Server 2019, 2022 e 2025, com TPM. Responde a Q-12.1 a Q-12.7 com as recomendações. Altera o RF-018 (comandos da chave de recuperação, do protetor e da restauração) e o RF-020 (eventos correspondentes). Os comandos de rotação e de protetor esperam a ADR do canal de administração local | ADR-012; PoC-08; RF-011, CA-011.2, CA-011.5, CA-018.4, RF-018, RF-020, RNF-003, RNF-015, T-12; mantenedores em 03/11/2026 |
| DEC-82 | Estratégia de testes aceita (plano de testes do RNF-009): níveis N0 a N10; testes por área de risco a partir dos PoC; Linux e Windows Server 2022 e 2025 em executores hospedados por PR, Windows Server 2019 em VM do Azure na noturna e antes de cada versão; cobertura mínima de 80% das linhas alteradas por PR, pisos por módulo (85% de linhas e 75% de ramos nos módulos críticos, 70% nos demais, 60% nos de plataforma) e cobertura de requisitos; ferramentas base (xUnit v3, coverlet, CsCheck, SharpFuzz, Stryker.NET em P1, pytest, Redocly, oasdiff), fixadas no PR que as introduzir; falhas injetadas por pontos de injeção e por encerramento forçado; teste instável é defeito com prazo de cinco dias úteis; verificador de rastreabilidade bloqueia o PR desde o primeiro marco. Responde a Q-TS.1 a Q-TS.8 com as recomendações | Estratégia de testes; RNF-009, RNF-001, RNF-005, RNF-012, RNF-014; mantenedores em 03/11/2026 |
| DEC-83 | Plano de entregas aceito: marcos M0 a M8 nesta ordem, com o M3 como protótipo ponta a ponta (versão 0.1); o que falta da Etapa 5 entra como pré-requisito de cada marco, e a Etapa 7 faz uma rodada completa antes do M0 e uma curta no fim de cada marco; ADR do canal de administração local aberta já, necessária ao M2; uma versão pré-lançamento por marco a partir do M3; repositório único (`automatos-core`) para o core, o agente, a CLI, a interface, o SDK e a documentação; RF-029 entra na v1 e os demais P1 são decididos no fim do M7; coluna Marco na matriz de rastreabilidade; relatório curto no fim de cada marco. A equipe disponível (Q-E6.4) segue em aberto: tamanhos como ordem de grandeza para duas pessoas, sem datas. Responde a Q-E6.1 a Q-E6.3 e Q-E6.5 a Q-E6.9 | Plano de entregas; RNF-009, RNF-018; mantenedores em 03/11/2026 |

## ADRs registrados

Cada ADR vive em um arquivo próprio em `docs/adr/`.

| ADR | Título | Estado |
| --- | --- | --- |
| [ADR-001](adr/ADR-001-license-apache-2-dco.md) | Licença Apache-2.0 com DCO | Aceita em 20/10/2026 |
| [ADR-002](adr/ADR-002-build-own-product.md) | Construir o AutomatRPA como produto próprio | Aceita em 20/10/2026 |
| [ADR-003](adr/ADR-003-csharp-dotnet-10.md) | C# sobre .NET 10 no core, no agente e na CLI | Aceita em 20/10/2026 |
| [ADR-004](adr/ADR-004-platform-database.md) | Banco da plataforma: SQLite ou PostgreSQL | Aceita em 25/10/2026 (DEC-68): SQLite |
| [ADR-005](adr/ADR-005-flow-format-and-expressions.md) | Formato do fluxo e linguagem de expressões | Aceita em 30/10/2026 (DEC-73), confirmada pelo PoC-02 |
| [ADR-006](adr/ADR-006-windows-execution-isolation.md) | Mecanismo de isolamento de execução no Windows | Aceita em 30/10/2026 (DEC-75), validada pela suíte de contenção no PoC-04 |
| [ADR-007](adr/ADR-007-agent-core-protocol-and-step-contract.md) | Protocolo agente–core e contrato de etapa | Parte 1 aceita em 21/10/2026 (DEC-56), regra 8 revisada em 22/10/2026 (DEC-62); Parte 2 aceita em 25/10/2026 (DEC-69) |
| [ADR-008](adr/ADR-008-web-ui-and-ide-editor.md) | Tecnologia da interface web e do editor da IDE | Aceita em 30/10/2026 (DEC-74), confirmada pelo PoC-03 |
| [ADR-009](adr/ADR-009-real-time-events-channel.md) | Canal de eventos em tempo real | Aceita em 31/10/2026 (DEC-76), confirmada pelo PoC-05 |
| [ADR-010](adr/ADR-010-promotion-package-signing.md) | Assinatura dos pacotes de promoção e gestão das chaves | Aceita em 31/10/2026 (DEC-77), confirmada pelo PoC-06 |
| [ADR-011](adr/ADR-011-json-schema-validator.md) | Validador de JSON Schema do produto | Aceita em 03/11/2026 (DEC-78), confirmada pelo PoC-07 |
| [ADR-012](adr/ADR-012-vault-cipher-and-master-key.md) | Cifra do cofre e proteção da chave mestra | Aceita em 03/11/2026 (DEC-81), confirmada pelo PoC-08 |

## ADRs pendentes

Nenhuma em 03/11/2026: as ADR-001 a ADR-012 estão aceitas. Falta abrir a ADR do canal de administração local entre a CLI e o core, aprovada pela DEC-79 (Q-DM.2 do Modelo de dados).
