# Relatório do marco M3 — Protótipo ponta a ponta

**Estado:** Entregue em 18/11/2026 (PR de fechamento, a partir da branch `claude/automatrpa-v1-delivery-e59o5g`). O CI do marco (DEC-90, DEC-111) passou na branch de fechamento em `0b566d7`, com base no fechamento do M2 (`ba9eebe`): `build` ([execução 122](https://github.com/Lbrums/automatrpa/actions/runs/44438123355)), com Linux, Windows Server 2022 e 2025, SDK Python, interface web, testes das vagas como SYSTEM, cadeia de suprimentos e cobertura combinada. Versão pré-lançamento **0.1** (Q-E6.5, DEC-46), sem garantia de compatibilidade e sem publicação.

**Issues do marco:** #100 (pré-requisitos da Etapa 5 e decisões provisórias), #102 (instalação dos serviços e manutenção 503), #103 (API, identidade, autorização e auditoria), #104 (interface, CLI e demonstração), #105 (aceite, N5 no host real e fechamento).

**PRs do marco:** #99 e #106 (contratos, política de compatibilidade e instalação mínima), #108 (abstração da guarda da chave TLS), #109 (identidade local, com o contrato do #107), convergidos na branch de fechamento (DEC-114), e o PR de fechamento, que traz o restante (instalador, rotas, CLI, interface, catálogo inicial, demonstração, N5 no host real e este relatório).

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| O cenário de demonstração roda sozinho no CI manual de fechamento no Windows Server 2022 e 2025 (N4, DEC-111) | **Cumprido.** `CA_013_1_the_demonstration_installs_publishes_triggers_and_follows_three_flows_on_installed_services` (`ServiceInstallerTests`): num executor sem nada instalado, instala o core e o agente como serviços, faz a configuração inicial e o cadastro do agente pelos canais locais, entra pela CLI, publica três fluxos (API `std.http.get_json`, dados `std.data.csv_sum`, web `std.web.page_title` com Chromium em segundo plano, sob conta de vaga), dispara, acompanha pelo `run show` e pelo fluxo de eventos, lê os logs e confere a interface servida com a CSP |
| A matriz de permissões passa para todas as rotas implementadas (CA-019.1, parcial) | **Cumprido** para sessão, fluxos, versões, pastas, execuções, logs e eventos: `CA_019_1_the_flow_routes_follow_the_permission_matrix_...` e `CA_019_1_the_run_and_event_routes_allow_and_refuse_by_the_permission_matrix` |
| Nenhuma rota responde sem credencial, exceto a verificação de vida (RNF-002) | **Cumprido:** `RNF_002_a_route_without_a_credential_answers_401_whether_it_exists_or_not` e os testes de sessão |
| O estado muda na interface em até 5 s (CA-015.1) | **Cumprido:** `CA_015_1_a_state_change_reaches_an_events_client_within_5_seconds` (core) e `CA_015_1_a_run_state_change_shows_within_5_seconds` (interface, Playwright, job `web`) |
| Eventos com autorização (CA-015.4) | **Cumprido:** `CA_015_4_a_user_without_a_role_in_a_folder_receives_no_notice_of_it` |
| CA-017.1 a 3, CA-018.2, CA-018.5, CA-023.2 e CA-023.3 | **Cumprido.** Cada critério tem teste com o seu nome (verificador de rastreabilidade com o M3 em `eng/milestones.json`) |
| Versão pré-lançamento 0.1 (Q-E6.5) | **Cumprido:** etiqueta `v0.1.0` no *merge* do fechamento, sem release de produção |

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Instalador mínimo do core e do agente (RNF-010, parte) | `automatrpa install\|uninstall core\|agent` (`src/AutomatRpa.Cli/InstallCommands.cs`); serviços do Win32, contas virtuais `NT SERVICE\…`, pastas protegidas, regra de entrada e contas de vaga em `src/AutomatRpa.Platform.Windows` (`WindowsService`, `ServiceInstaller`, `SlotAccounts`, `SlotWindowStation`); cadastro do agente pelo seu canal local (`AgentAdmin.EnrollAgent`, DEC-115). Procedimento: `docs/operations/installation.md` |
| API v1: sessão, fluxos, versões, execuções, logs e eventos (DEC-80, ADR-009) | `src/AutomatRpa.Core.Host/Api` (`FlowRoutes`, `RunRoutes`, `RunEventHub`, `WebUi`), `docs/api/openapi.yaml`; uma só chave de idempotência (`IdempotencyKeys`); `GET /folders` (DEC-117) |
| Usuários locais com senha, sessão e CSRF | `src/AutomatRpa.Core.Identity` (`LocalAuthentication`, DEC-112, DEC-113), tokens pessoais para a CLI; `GET, POST /users`, `GET /users/{id}`, `GET, POST /role-grants` e `DELETE /role-grants/{id}` (`src/AutomatRpa.Core.Host/Api/UserRoutes.cs`): o primeiro administrador cria as pessoas e concede os papéis, porque o papel Administrador não publica (RF-019) |
| Papéis por ambiente, nos modos Produção e Desenvolvimento (RF-019, parte) | Matriz de permissões em `src/AutomatRpa.Core.Identity`; pasta `default` em cada ambiente (DEC-117) |
| Auditoria das ações dessas rotas (RF-020, parte) | Trilha de auditoria do M2, chamada pelas rotas na mesma transação |
| Interface: entrada, lista de fluxos, lista e detalhe de execução, estado em tempo real e logs (RF-015 e RF-016, parte, ADR-008) | `web/` (React, TypeScript estrito, React Aria, FormatJS pt-BR, TanStack Query, cliente gerado do OpenAPI), servida pelo core com *nonce* por resposta; job `web` do CI (tipos, lint, cliente, testes, CSP e tamanho, Playwright com axe-core) |
| CLI de domínio: entrar, publicar, disparar e consultar (RF-018, parte) | `login`, `whoami`, `logout`, `flow publish\|list`, `run trigger\|show\|list`, com `--format json` (CA-018.5) |
| Navegador do catálogo inicial (RF-013, parte) | Catálogo inicial `catalog/` com `std.http.get_json`, `std.data.csv_sum` e `std.web.page_title` (DEC-116), carregado pelo core na partida (`InitialCatalog`) |

Também no marco:

- **Modo de manutenção com 503 na API** (pendência do M2, ADR-013 regra 7).
- **N5 no host real** (pendência do M2, R-15): `CoreRestartTests` matam e reiniciam o `AutomatRpa.Core.Host` do produto; o processo de teste `AutomatRpa.Integration.CoreProcess` saiu. A suíte achou um defeito real (transações aninhadas na conexão da fila, corrigido em `8928d33`).
- **Estação de janelas e área de trabalho compartilhadas com as vagas** (ADR-006 regra 3, achado F-10 do PoC-04): sem isso o Chromium não abre sob o serviço; coberto no Windows como SYSTEM.

## 3. Desvios

- **Decisões provisórias do marco**, tomadas pela opção mais conservadora coerente com o plano e registradas para confirmação dos mantenedores: DEC-112 a DEC-114 (sessão, renovação, convergência das linhas), **DEC-115** (instalador, contas virtuais e cadastro do agente pelo seu canal local, que muda como o cadastro da DEC-94 é feito), **DEC-116** (catálogo inicial) e **DEC-117** (pasta `default` e `GET /folders`), **DEC-118** (o instalador cria a chave protetora do cofre para a conta virtual do core, que não cria chaves CNG de máquina; nome da chave por pasta de dados) e **DEC-119** (a chave da credencial do agente fica no repositório de chaves da própria conta do serviço, pelo mesmo motivo e porque o agente cria uma chave nova a cada renovação). As duas vieram do CI da demonstração: a configuração inicial e o cadastro falhavam com "acesso negado" dentro dos serviços.
- **Regras das rotas de usuários e concessões sem documento que as fixe**, propostas: `users.manage` só vale com a concessão de Administrador no ambiente inteiro; a última concessão de Administrador de um ambiente não sai (409 `role_grant.last_administrator`); códigos novos `role_grant.exists` e `role_grant.last_administrator`; ids que não são UUID recusados antes da auditoria; campos desconhecidos ignorados, como nas demais rotas. Fora do M3: `PATCH /users/{id}`, usuários e grupos do AD, desbloqueio e redefinição de senha (M7).
- **Cancelar uma execução em andamento** responde 409: o motor ainda não interrompe uma tentativa em curso. Execuções na fila são canceladas na hora. Fica para o M4, com a retomada.
- **Agregação da auditoria de recusas e limite de 120 requisições por minuto** não estão no M3 (ficam com o *middleware* comum do M7, RF-020 e RF-019 completos).
- **Escopo dos tokens (CA-017.4)** não está no M3; o critério está no M7 no Plano de entregas.
- **Itens da interface fora do OpenAPI e da ADR-008**, para os mantenedores: `X-Arp-Background` não declarado em `/flows` e nas rotas de log; `Run` e `FlowPage` sem `position`; o roteador próprio e o `openapi-fetch` não estão na tabela da ADR-008.
- **Revisões de licença**: 22 pacotes npm só de desenvolvimento e o `greenlet` (dependência do Playwright da demonstração) têm revisão registrada com *hash*; pedem a confirmação dos mantenedores (RNF-012).
- **Valores sem documento que os fixe**, propostos pelo agente da API: intervalo de 100 ms do *hub* de eventos, revalidação da sessão nos fluxos a cada 2 s (o contrato pede até 5 s), `Retry-After: 5` em `stream.limit`, códigos de erro de parâmetros e filtro de `level` exato nos logs.

## 4. Demonstração

| Passo | Prova no teste da demonstração |
| --- | --- |
| Instalar o core como serviço | `install core` com código 0; canal local servido pelo processo do serviço |
| Configuração inicial e código de cadastro | `setup` e `agent enrollment-code` pelo pipe do core, como administrador elevado; impressão digital da chave TLS em `admin status` |
| Instalar o agente com duas vagas e cadastrá-lo | `install agent --slots 2 --python … --allow 127.0.0.1` e `agent enroll` pelo pipe do agente |
| Entrar e achar a pasta | `login --pin <impressão digital>` e `GET /folders` |
| Três fluxos, um por tipo de automação da v1 | `flow publish` e `run trigger`; `run show` até `succeeded`, com as saídas esperadas |
| Logs e eventos | logs de cada tentativa pela API; o sucesso de cada execução no fluxo `GET /events` |
| Interface | `GET /` com o cabeçalho CSP e o *nonce* da resposta no `index.html` |

## 5. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 1 132 no CI do marco, 0 falhas. Linux: 1 080 passam, 52 pulados (só do Windows). Windows Server 2022 e 2025: 888 passam, 244 pulados (transporte de desenvolvimento do Linux), entre eles a demonstração `CA_013_1_...`, que roda só no Windows. M2: 890 |
| Interface web | Tipos, lint, cliente gerado do OpenAPI, testes de unidade e de tela, CSP e tamanho, Playwright com axe-core em Chromium sem janela: job `web` verde |
| SDK Python | `ruff`, `mypy` estrito e `pytest` no Linux e no Windows Server 2025; cobertura 99% (mínimo 70%) |
| Cobertura das linhas alteradas no M3 | 91,5% (3 196 de 3 494), desde o fechamento do M2 (`ba9eebe`), com os relatórios do Linux e do Windows somados (mínimo 88,2%) |
| Cobertura por módulo (CI do marco) | Plataforma Windows: 79,0% de linhas (piso 60%). Agente: 91,5%. CLI: 91,6%. Host do core: 93,1%. Identidade: 97,2%. Orquestração: 96,9%. Agendamento: 98,4%. Cofre: 97,5%. Auditoria: 100%. Todos acima dos pisos da DEC-82 |
| Cadeia de suprimentos | Licenças NuGet, Python e npm aceitas (revisões registradas com *hash*); auditorias NuGet e npm sem vulnerabilidade; gitleaks 8.30.1 sem achados na mudança e na árvore; OpenAPI sem erro de *lint* |
| Duração do `build` | Cerca de 13 min (execução 122), a demonstração incluída |
| Revisão independente | Instalador: 2 bloqueios e 11 correções, feitas antes do CI. Interface: 2 bloqueios e correções, feitas. Rotas de usuários e concessões: sem bloqueio, 4 correções feitas (`0e02bf8`) |
| Achados da demonstração no Windows | Conta virtual sem permissão de criar chave CNG de máquina (DEC-118, DEC-119); SDK escrevendo no código de página do console; Chromium fora do pacote; falhas do canal local sem log; isolamento entre testes. Todos corrigidos antes da execução 122 |

## 6. Compatibilidade

- Windows Server 2022 e 2025: CI do `build` (serviços, contas virtuais, contas de vaga como SYSTEM, firewall, CNG, DPAPI, pipes, Chromium sob conta de vaga).
- Windows Server 2019: suportado, sem teste automatizado (DEC-87).
- Linux: plataforma de desenvolvimento (DEC-45); sem serviços, isolamento nem protetor CNG.
- Política de compatibilidade publicada (RNF-011): `docs/operations/compatibility.md`. A 0.1 é pré-lançamento, sem garantia (DEC-46).
- Protocolo `automatrpa.admin.v1`: só acréscimo compatível (`AgentAdmin.EnrollAgent`), registrado em `admin-v1.fields.txt`. Protocolo `automatrpa.agent.v1`: sem mudança de superfície. API pública `v1`: primeira publicação das rotas do M3.

## 7. Riscos

- **R-15**: a N5 agora roda contra o host do produto e já achou um defeito; segue permanente.
- **Lacuna herdada do M1** (agente que nunca reconecta depois de um reinício do core): continua para o M4.
- **R-11**: o repositório continua privado; nada foi publicado.
- **Chaves de teste**: a demonstração usa certificado autoassinado e senhas obviamente falsas; nenhuma chave real de assinatura existe.

## 8. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| A DEC-94 descreve o cadastro do agente feito pelo administrador no servidor do agente; o instalador o faz pelo canal local do próprio agente | DEC-115, provisória, para os mantenedores |
| `POST /flows` exige `folderId`, mas a administração de pastas é do M7 | DEC-117: pasta `default` e `GET /folders` |
| O plano pede "navegador do catálogo inicial" sem definir o catálogo | DEC-116, provisória |
| Máquinas de estado do modelo de dados e enums do OpenAPI | Conferidas por `CA_023_3_the_published_state_machines_are_the_ones_the_database_enforces` |
| O plano pede usuários locais e papéis por ambiente no M3, mas nenhuma rota criava pessoas nem concedia papéis: numa instalação nova ninguém publicava | Rotas de usuários e concessões da especificação entregues no M3, com revisão independente (sem bloqueios; quatro correções feitas antes do CI do marco) |
| As ADRs 010 e 012 e a DEC-94 pedem chaves CNG de máquina com DACL para a conta do serviço, mas uma conta virtual não cria chave de máquina | DEC-118 (chave do cofre criada pelo instalador) e DEC-119 (chave do agente no repositório da conta), provisórias |
| O `CLAUDE.md`, o mapa da documentação e o registro de continuidade diziam que o M3 é o próximo | Corrigidos no PR de fechamento |

## 9. Conclusão

O critério de saída do M3 está cumprido e comprovado pelo CI do marco (seções 1 e 5), e o M3 está em `eng/milestones.json`. A versão 0.1 é o protótipo do produto. Continuam com os mantenedores: as decisões provisórias DEC-112 a DEC-117, as revisões de licença npm e `greenlet`, os itens da interface fora do OpenAPI e da ADR-008 e as ações humanas da missão (servidor de referência, instalação por pessoa externa, Windows Server 2019, TPM em hardware real).
