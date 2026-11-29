# Modelo de dados da plataforma

**Estado:** Aceito em 03/11/2026 (DEC-79). Os mantenedores aprovaram as recomendações das questões Q-DM.1 a Q-DM.11 (seção 12). O cofre segue a ADR-012 (DEC-81) e o canal de administração local, a ADR-013 (DEC-85).
**Fontes:** Especificação de Requisitos (RF-001 a RF-029, RNF-005, RNF-007, RNF-010, RNF-015, RNF-016, RNF-020), ADR-004 (banco da plataforma), ADR-005 (formato do fluxo), ADR-007 (protocolo), ADR-009 (eventos), ADR-010 (promoção), ADR-012 (cofre), DEC-39, DEC-57, DEC-59 e Arquitetura v0 (AP-04, AP-05, AP-07).
**Arquivos:** [`schema/platform.sql`](schema/platform.sql) (banco da plataforma), [`schema/run-store.sql`](schema/run-store.sql) (armazenamento de cada execução) e [`schema/check_schema.py`](schema/check_schema.py) (verificações). O SQL é a fonte de verdade das colunas, dos tipos e das restrições; este texto explica as escolhas e não repete as colunas.

## 1. Objetivo e escopo

Define onde cada dado da plataforma mora, que relações existem entre eles, que regras o próprio banco garante e como os dados são gravados, recuperados, retidos e apagados. O modelo respeita as decisões já aprovadas:

- SQLite como banco da plataforma, com o core como único gravador (ADR-004, AP-04);
- dados de execução em arquivos SQLite por execução, fora do banco da plataforma (AP-07, DEC-39);
- estado gravado antes de ser confirmado (AP-05);
- eventos como avisos, com a API como fonte de verdade (ADR-009).

**Fora deste modelo:**

- O cofre. As tabelas de metadados de segredos estão aqui, mas os valores, a cifra e a proteção da chave mestra ficam atrás de uma interface do módulo do cofre. A ADR-012 decide isso (Q-DM.1).
- Os esquemas dos arquivos de fluxo (ADR-005), do manifesto do tipo de etapa, das mensagens do protocolo (ADR-007) e do pacote de promoção (ADR-010).
- A tabela dinâmica de cada tabela persistente de fluxo (RF-028, P1): só o registro dela está no modelo.

## 2. Princípios do modelo

| ID | Princípio | Origem |
| --- | --- | --- |
| D1 | **O banco da plataforma não guarda dado de execução.** Parâmetros, entradas, saídas, mensagens de erro, linhas de log e nomes de artefatos moram só no armazenamento da execução. O banco da plataforma guarda identificadores, estados, categorias, horários, contadores e *hashes* | RF-010, CA-010.5, RNF-016, DEC-39 |
| D2 | **Uma mudança, uma transação.** A mudança de estado, a linha do histórico de estados e o registro de auditoria entram juntos no banco da plataforma. O aviso em tempo real só sai depois de confirmada a transação | AP-05, ADR-009, RF-020 |
| D3 | **Dados antes do estado.** Quando uma mudança toca dois armazenamentos, o dado vai primeiro para o armazenamento da execução e o estado é confirmado depois, no banco da plataforma. Toda gravação no armazenamento da execução é idempotente por um identificador que a plataforma já alocou | AP-05, ADR-007 regra 7 |
| D4 | **Imutável é imutável no banco.** Versões de fluxo, versões de tipo de etapa e saídas de etapa não aceitam `UPDATE`, por gatilho. A trilha de auditoria não aceita `UPDATE` nem `DELETE` | CA-001.1, CA-010.2, RF-020 |
| D5 | **Máquinas de estados são dados.** As transições permitidas ficam numa tabela, e gatilhos recusam qualquer outra. A mesma tabela é o que se publica na documentação e na API | RF-023, CA-023.1, CA-023.3 |
| D6 | **Ambiente e pasta em tudo que se autoriza.** Todo recurso de domínio pertence a um ambiente. Fluxo pertence a uma pasta, e a autorização de execuções, logs e artefatos segue a pasta atual do fluxo | RF-026, DEC-37, CA-019.7 |
| D7 | **Gravação proporcional ao valor.** Sinais de vida de agente não são gravados um a um. A última atividade de uma sessão é gravada no máximo uma vez por minuto | ADR-004 (escritor único), ADR-007 |
| D8 | **Segredo nunca entra por aqui.** Nenhuma coluna guarda o valor de um segredo. Tokens e cookies de sessão guardam só o *hash* | RF-011, RNF-003 |

## 3. Armazenamentos

| Armazenamento | Conteúdo | Quem grava | Arquivo |
| --- | --- | --- | --- |
| Banco da plataforma | Identidade, configuração, definições, versões, estados, fila, agendas, agentes, histórico de estados, auditoria, metadados de segredos, promoção | Core | `platform.db` (SQLite, WAL, `synchronous=FULL`) |
| Armazenamento da execução | Parâmetros, entradas, saídas (incluindo tabelas), erros, logs e metadados de artefatos de **uma** execução, mais os arquivos dos artefatos | Core | `runs/<aaaa>/<mm>/<id da execução>/run.db` e `artifacts/` |
| Cofre | Valores dos segredos | Módulo do cofre | `vault.db`; formato na ADR-012, esquema em [`schema/vault.sql`](schema/vault.sql) |
| Estado persistente | Uma tabela persistente por fluxo e ambiente (RF-028, P1) | Core | `state/<ambiente>/<id do fluxo>/tables.db` |
| Arquivos de tipos de etapa | Bytes dos arquivos, endereçados pelo SHA-256 | Core | `blobs/sha256/<ab>/<hash>` |

Os agentes nunca acessam nenhum deles (AP-04). Os diretórios de dados ficam inacessíveis para as contas das tentativas. O guia de instalação recomenda excluí-los da varredura do antivírus (ADR-004).

O armazenamento de uma execução é criado quando a execução entra na fila e apagado inteiro no fim da retenção dos dados. Um diretório por execução evita a mistura de dados de execuções diferentes (CA-012.6), e o apagamento passa a ser a remoção de um diretório (CA-010.5).

## 4. Convenções

| Assunto | Regra |
| --- | --- |
| Identificadores | `TEXT`, UUIDv7 em minúsculas, gerados pelo core. A ordem temporal dá boa localidade nos índices (Q-DM.9, DEC-79) |
| Tempo | `INTEGER`, milissegundos desde 1970, em UTC (RNF-007). A API os apresenta em RFC 3339 com `Z`. Agendas guardam o nome do fuso (IANA) em texto |
| Enumerações | `TEXT` com `CHECK`. Os estados usam os nomes em inglês da DEC-57 |
| JSON | `TEXT` com `CHECK (json_valid(...))` |
| Decimais | Nunca `REAL`. Valores decimais de fluxo viajam como texto em JSON |
| Versão do recurso | `version INTEGER` incrementado a cada mudança. Serve ao controle otimista (`If-Match`) e à versão por recurso dos eventos (ADR-009) |
| Tabelas | `STRICT`. Em cada conexão, `PRAGMA foreign_keys = ON`. Exige SQLite 3.37 ou posterior |
| Nomes | Tabelas e colunas em inglês, `snake_case`, plural nas tabelas (DEC-15) |

## 5. Visão geral

```mermaid
erDiagram
    environments ||--o{ folders : has
    folders ||--o{ flows : holds
    flows ||--o{ flow_versions : versions
    flows ||--o| flow_settings : configured_by
    flow_versions ||--o{ flow_version_refs : references
    flow_versions ||--o{ runs : executed_as
    flows ||--o{ schedules : triggered_by
    schedules ||--o{ schedule_fires : fires
    runs ||--o{ step_runs : contains
    step_runs ||--o{ attempts : tried_by
    agents ||--o{ attempts : runs
    runs ||--o{ state_transitions : history
    step_types ||--o{ step_type_versions : versions
    step_type_versions ||--o{ step_runs : used_by
    step_type_versions }o--o{ catalog_entries : depends_on
    users ||--o{ role_grants : holds
    folders ||--o{ role_grants : scopes
    secrets ||--o{ secret_flows : authorizes
    flow_versions ||--o{ promotion_requests : promoted_by
```

### Tabelas por módulo

A Arquitetura v0 nomeava os módulos de orquestração, fila e agenda, cofre, catálogo e auditoria. Identidade, configuração e promoção apareciam na API, mas não tinham módulo próprio ali. Este modelo os trata como módulos para que cada tabela tenha um dono (RNF-020: nenhum módulo lê o armazenamento de outro). Aprovado (Q-DM.10, DEC-79), e a Arquitetura v0 passou a listá-los (a Promoção desde a Revisão de coerência da Etapa 7). O módulo Plataforma guarda só o controle interno do banco (migrações, sequências e marcas de manutenção).

| Módulo | Tabelas |
| --- | --- |
| Identidade e acesso | `users`, `directory_memberships`, `service_accounts`, `api_tokens`, `token_scopes`, `sessions`, `role_grants`, `folders` |
| Configuração | `installation`, `environments`, `settings`, `config_values`, `network_allowlist`, `calendars`, `calendar_holidays` |
| Orquestração | `flows`, `flow_versions`, `flow_version_refs`, `flow_settings`, `flow_activations`, `runs`, `step_runs`, `attempts`, `attempt_rejected_results`, `run_resumes`, `state_transitions`, `state_machine`, `idempotency_keys`, `state_variables`, `state_variable_writers`, `state_tables`, `promotion_requests` |
| Fila e agenda | `schedules`, `schedule_fires`, `agents`, `agent_credentials`, `agent_enrollments`, `notification_rules`, `notification_outbox` |
| Catálogo | `catalog_entries`, `catalog_dependencies`, `catalog_vulnerabilities`, `step_types`, `step_type_versions`, `step_type_files`, `step_type_libraries` |
| Cofre | `secrets`, `secret_flows`, `connections` (metadados); valores no cofre |
| Promoção | `promotion_keys`, `promotion_origins`, `promotion_origin_keys`, `promotion_packages` |
| Auditoria | `audit_events`, `audit_anchors` |
| Plataforma | `schema_migrations`, `sequences`, `maintenance_flags` |

## 6. Decisões de modelagem por área

### 6.1 Instalação, ambientes e configuração

`installation` tem uma linha, com o modo (RF-026) e o identificador da instalação, o mesmo que identifica a origem nos pacotes de promoção (ADR-010). O modo só muda pela CLI local (DEC-35).

`environments` tem uma linha em Produção e em Desenvolvimento, e duas no Misto. Credenciais, agentes, filas, limites, artefatos e histórico são separados por ambiente porque cada linha de domínio carrega o `environment_id` (RF-026).

`settings` guarda as chaves tipadas que o core conhece (retenção, limites, prazos, autoaprovação), por ambiente ou da instalação. `config_values` guarda as configurações não secretas do RF-010, que os fluxos só leem.

### 6.2 Identidade e acesso (RF-019)

- **Papéis.** `role_grants` liga uma pessoa ou um grupo do AD a um dos seis papéis, num ambiente e, opcionalmente, numa pasta. Um índice único trata a pasta nula como valor, para que a mesma concessão não se repita. Contas de serviço não têm papéis: o token delas carrega o escopo (Q-AP.6).
- **Grupos do AD.** `directory_memberships` guarda os grupos vistos no último *login*, e os papéis passam a acompanhar o grupo no *login* seguinte (CA-019.8). Com o AD indisponível, o administrador local continua entrando (CA-019.9), porque ele é uma linha local com senha.
- **Tokens.** `api_tokens` guarda o prefixo, que localiza a linha, e o SHA-256 da parte secreta. A parte secreta tem 256 bits aleatórios, então o *hash* simples basta. Senhas de pessoas usam o algoritmo próprio para senhas do RF-019 (`password_hash`). Todo token expira, e a revogação vale na hora (CA-019.4). O escopo de um token fica em `token_scopes`: uma lista de (permissão, ambiente, fluxo ou pasta). O token de uma conta de serviço precisa de ao menos uma linha, e só aceita as permissões de execução e leitura (Q-AP.6). Sem linhas, o token de uma pessoa vale as permissões dela (CA-017.4, CA-019.5).
- **Sessões.** `sessions` guarda o *hash* do valor do cookie. A atividade é gravada no máximo uma vez por minuto, e os fluxos de eventos e as recargas em segundo plano não a renovam (ADR-009).
- **Segundo fator.** O segredo do código temporário é um valor secreto: fica cifrado pelo módulo do cofre (`second_factor_secret`), no formato da ADR-012.

### 6.3 Fluxos e versões (RF-001, RF-025, RF-027)

- Um fluxo é único por ambiente e identificador (`flow_key`, o `id` do arquivo YAML). **Em Misto, o fluxo de desenvolvimento e o de produção são linhas diferentes**, cada uma com as próprias versões. A promoção copia o conteúdo para uma nova versão do fluxo de produção, com o mesmo *hash* (CA-027.4).
- `flow_versions` guarda o texto normalizado do arquivo (UTF-8, LF), o *hash* do conteúdo e a origem (IDE, SDK, CLI, API ou promoção). Uma versão é imutável por gatilho e nunca é apagada. Publicar um conteúdo idêntico ao da última versão não cria uma versão nova (Q-DM.7).
- `flow_version_refs` guarda o que o validador encontrou na publicação: tipos de etapa e subfluxos com versão exata, credenciais, conexões, configurações e variáveis de estado, por nome. Com isso o RF-027 verifica o destino sem reinterpretar o arquivo, e as perguntas "quem usa este segredo?" e "quem depende desta biblioteca?" são consultas simples.
- `flows.active_version_id` aponta a versão que agendas e disparos executam. `flow_activations` guarda o histórico, de modo que reativar a versão anterior é uma operação (CA-027.5). Em desenvolvimento, salvar uma versão a ativa.
- `flow_settings` guarda, por fluxo e ambiente, o limite de simultâneas, a política de sobreposição, a espera máxima e a prioridade padrão. A ADR-005 já separou isso do arquivo do fluxo, para que a operação os ajuste sem criar uma versão.
- **Rascunhos não são persistidos no servidor.** O que o desenvolvedor ainda não salvou fica no navegador. Toda execução aponta para uma versão imutável (Q-DM.7).

### 6.4 Tipos de etapa e catálogo (RF-004, RF-024)

- `step_type_versions` guarda o manifesto, o contrato, a idempotência (padrão: não idempotente, Q-05), as capacidades e dois *hashes*: o do manifesto e o do conjunto de arquivos, calculado com os bytes versionados definidos na [seção 4.1 do protocolo agente–core](agent-protocol.md#41-hash-do-conteúdo-do-tipo-de-etapa-dec-108-provisória), conforme DEC-108 provisória. O hash do manifesto usa os bytes UTF-8 do JSON armazenado, sem normalização; o hash de conteúdo inclui esse hash e a lista ordinal de arquivos, hashes e tamanhos. O prefixo do hash de conteúdo é `sha256:`. Não se altera o esquema SQL.
- `step_type_files` lista os arquivos com SHA-256 e tamanho. Os bytes ficam no armazenamento endereçado por conteúdo, o que evita duplicar arquivos entre versões e permite que o core e o agente verifiquem o *hash* (CA-024.4) (Q-DM.8, DEC-79).
- O catálogo é da instalação e não do ambiente, porque a produção valida contra o catálogo dela (RF-027). A tabela `catalog_dependencies` guarda o fecho resolvido de dependências (CA-024.7). Uma biblioteca de que um tipo de etapa publicado depende não pode ser removida: a chave estrangeira usa `RESTRICT`.
- O catálogo cobre também interpretadores Python e navegadores (`kind`), porque o RF-024 os submete ao mesmo controle.

### 6.5 Execuções, etapas e tentativas (RF-008, RF-009, RF-023)

```mermaid
flowchart LR
    R[runs] -->|1..n| S[step_runs]
    S -->|0..n| A[attempts]
    S -.->|subfluxo| R2[runs filha]
    R -->|dados| RS[(run.db)]
    A -->|logs, erros| RS
```

- **Fila.** Não há tabela de fila. A fila é o conjunto das execuções em `queued`, e o índice parcial `runs_dispatch (ambiente, prioridade, chegada)` devolve a próxima na ordem exata do CA-008.1. A chegada vem de um contador alocado na mesma transação. A prioridade é estrita, sem envelhecimento (DEC-24).
- **Retomada manual.** A execução volta a `running` com o mesmo identificador (Q-04), e cada retomada fica em `run_resumes`. A única saída de um estado final é essa.
- **Cancelamento.** Pedir o cancelamento de uma execução em curso grava `cancel_requested_at`. A execução só vira `cancelled` quando as tentativas terminam, e a API mostra o pedido enquanto isso. É assim que o modelo representa a espera sem criar um sétimo estado, que o RF-023 não prevê.
- **Subfluxo.** Uma etapa do tipo `subflow` aponta para a execução filha (`child_run_id`), e a filha aponta de volta (`parent_step_run_id`). Uma retentativa da execução inteira (RF-003) cria outra execução, ligada por `retry_of_run_id`.
- **Etapas.** `step_runs` tem uma linha por instância de etapa **ou de bloco**, e o diagrama do detalhe (DEC-44) vem delas. Iterações de laço são linhas distintas, pelo `iteration_path` (`3`, `3.1`), o que dá saídas próprias a cada iteração (CA-010.4). Os ramos não escolhidos de uma condição recebem linhas já em `skipped`.
- **Tentativas.** `attempts` guarda a ficha de posse como `dispatch_seq`, um contador único e crescente, que também serve à reconciliação (ADR-007 regras 6 e 8). `number` é a ordem da tentativa e só conta as que consumiram uma tentativa: uma recusa de despacho a devolve (`number` fica nulo), conforme a regra 9. O índice único parcial `attempts_one_live` garante **no máximo uma tentativa viva por etapa**, a invariante do AP-05, no próprio banco.
- **Resultados recusados.** Um resultado que chega depois da reatribuição fica em `attempt_rejected_results`, com o horário de recebimento, e aparece no detalhe da tentativa (DEC-59, CA-015.7).
- **Capacidade ausente.** `pending_reason` explica a espera: dependências, vaga ou capacidade ausente (CA-008.4). A posição na fila é calculada na leitura.
- **Idempotência de criação.** `idempotency_keys` guarda a chave junto da execução criada, na mesma transação. A mesma chave com outro corpo é um erro (CA-017.2).
- **Histórico de estados.** `state_transitions` tem uma linha por transição de execução, etapa, tentativa e agente, escrita junto da mudança (D2). É o que a API consulta para atender a uma recarga (ADR-009) e o que CA-023.2 pede.

### 6.6 Agendas e calendários (RF-007, RF-022)

- `schedules` guarda a recorrência em JSON validado por esquema, o fuso nomeado, os parâmetros, o calendário, a política para dia não útil e a tolerância para disparos perdidos. O `next_fire_at` calculado fica gravado: é ele que a tela exibe (CA-007.2) e o que um índice parcial usa para achar as agendas vencidas.
- `schedule_fires` tem uma linha por horário nominal, com a restrição `(agenda, horário)` única. Assim, um horário dispara uma vez mesmo com reinícios e viradas de horário de verão (CA-007.3), e os disparos perdidos ficam sempre registrados (DEC-29, CA-007.5), com o desfecho: execução criada, criada com atraso, descartada por sobreposição, ignorada por atraso ou pulada por dia não útil.
- Agendas pertencem ao ambiente e não viajam no pacote de promoção (DEC-32).
- `calendars` guarda os dias úteis como máscara de bits (segunda é o bit 0) e `calendar_holidays` guarda as datas. A semente de feriados nacionais é dado importado por arquivo.

### 6.7 Agentes (RF-012)

- `agents` guarda o ambiente fixo, as capacidades, o número de vagas e a versão. **As vagas e as contas por vaga (ADR-006) ficam no servidor do agente.** O core só conhece o total e conta as tentativas vivas por agente. A drenagem é um indicador separado do estado de conexão, porque um agente pode estar conectado e em drenagem.
- `agent_credentials` guarda a impressão da chave pública da credencial de máquina emitida pela CLI local. A revogação vale na hora (CA-012.1). `agent_enrollments` guarda o código de cadastro de uso único, com validade (T-01).
- O último sinal de vida não é gravado a cada 2 s (D7). Ficam gravadas as mudanças de estado do agente e uma atividade grosseira.

### 6.8 Cofre (RF-011)

`secrets` guarda o nome, o tipo, a revisão do valor e se a lista de fluxos é livre (só em desenvolvimento). `secret_flows` guarda os fluxos autorizados (CA-011.3). `connections` guarda os parâmetros não secretos e a referência ao segredo. O valor mora no cofre.

A entrega de cada segredo a uma tentativa vai para a trilha de auditoria, sem o valor (CA-011.6). O "uso" que o RF-011 mostra vem de `flow_version_refs` e da auditoria.

### 6.9 Estado persistente (RF-028)

`state_variables` guarda variáveis pequenas do fluxo ou globais, por ambiente, com a revisão do valor para a gravação condicional (CA-028.3). As variáveis globais só aceitam gravação dos fluxos de `state_variable_writers` (CA-028.4). `state_tables` registra as tabelas persistentes (P1), que ficam em um arquivo SQLite por fluxo e ambiente. Nada disso viaja no pacote de promoção.

### 6.10 Notificações (RF-015, DEC-43)

`notification_rules` liga um fluxo a pessoas ou grupos para falha, expiração e agenda perdida. `notification_outbox` guarda cada e-mail a enviar, com tentativas e próxima tentativa, para que uma queda do servidor de e-mail ou do core não perca avisos. O corpo não leva dados das saídas (CA-015.5).

### 6.11 Promoção (RF-027, ADR-010)

- `promotion_keys` guarda a chave pública registrada na criação (a CLI não abre a chave) e o estado: ativa, aposentada ou apagada. Um índice parcial garante uma só chave ativa.
- `promotion_origins` e `promotion_origin_keys` guardam as origens fixadas pela CLI local e suas chaves. Remover uma chave a revoga na hora, sem afetar versões já importadas (ADR-010).
- `promotion_packages` guarda cada exportação e cada tentativa de importação, aceita ou recusada, com o motivo. Um índice único parcial garante a importação **idempotente por identificador do pacote**.
- `promotion_requests` guarda o pedido de promoção, o resultado das validações do RF-027 e a decisão. A importação de um pacote só deixa a versão disponível, e a ativação continua dependendo da aprovação (DEC-27). `self_approved` registra a autoaprovação, que gera o alerta e a auditoria (DEC-53).

### 6.12 Auditoria (RF-020)

`audit_events` fica **no mesmo banco** que o resto, para que uma mudança e o registro dela confirmem juntos. Gatilhos recusam `UPDATE` e `DELETE`. O expurgo por retenção, que o RF-020 permite e manda registrar, levanta uma marca de manutenção dentro da transação do expurgo. Essa marca não é uma barreira de segurança: o arquivo só é acessível pelo core. A proteção contra adulteração direta é o encadeamento por *hash* (P1, padrão provisório), e `audit_anchors` guarda o último *hash* expurgado para o encadeamento continuar.

Os campos seguem o RF-020: momento, identidade, ação, alvo, ambiente, origem, resultado e correlação. O rótulo do autor é uma cópia, para sobreviver à exclusão do usuário.

Recusas de permissão também são registradas (RF-019). Um cliente que insiste em acessos recusados enche a trilha: o limite de taxa por identidade (RF-017) e a agregação de recusas repetidas na mesma janela valem para a auditoria também, como diz a Especificação da API (seção 2.4, regra 5).

## 7. Armazenamento da execução

Um arquivo `run.db` por execução (`schema/run-store.sql`), com estas tabelas:

| Tabela | Conteúdo |
| --- | --- |
| `run_meta`, `run_parameters`, `run_result` | Identificação, parâmetros validados no disparo e resultado final (estado, mensagem de parada, saídas do fluxo) |
| `step_inputs` | Entradas resolvidas de cada etapa, **sem segredos**, para reexecutar uma etapa com entradas capturadas (CA-025.4) |
| `step_outputs`, `output_tables` | Saídas imutáveis por gatilho (CA-010.2) e as tabelas das saídas tabulares, uma por saída (RF-010) |
| `attempt_errors` | Mensagem de erro de cada tentativa, depois do mascaramento de segredos (CA-003.6) |
| `artifacts` | Nome, tipo, tamanho e *hash* de cada artefato. Os bytes são arquivos no diretório, nomeados pelo identificador |
| `logs`, `logs_fts` | Linhas de log, com índice de texto (FTS5) para a busca do RF-015 |

Regras de segurança, porque tudo o que uma tentativa envia é não confiável (T-09, RNF-016):

- Os valores entram sempre como parâmetros de consulta. Os **nomes das tabelas dos resultados tabulares são gerados** (`t_<n>`), e nunca os que a etapa informa. Os nomes originais ficam no registro.
- Uma linha de log com quebras de linha ou com o texto `event:` é uma linha. O fluxo de logs a entrega num único JSON de uma linha (ADR-009).
- Linhas longas são cortadas e marcadas. A interface as exibe como texto.
- O `seq` do log é a **posição** do fluxo de logs (ADR-009): retomar é exato e independe do *buffer* de eventos.

## 8. Consistência e recuperação

### 8.1 Ordem das gravações

Com dois armazenamentos, cada operação segue o mesmo padrão (D3):

| Operação | 1º, no armazenamento da execução | 2º, no banco da plataforma |
| --- | --- | --- |
| Disparo | Cria o diretório e o `run.db`, e grava os parâmetros | Confirma a execução em `queued`, o histórico e a chave de idempotência |
| Resultado de tentativa | Grava saídas, erro e artefatos, pelo `result_id` | Confirma o estado da tentativa e da etapa, o histórico e o próximo passo |
| Logs | Grava as linhas, pelo `seq` | Nada: logs não mudam estado |
| Expurgo | — | Marca `data_purged_at` |
| Expurgo (continuação) | Remove o diretório | — |

Para o expurgo a ordem se inverte: o estado "apagado" é confirmado antes de o diretório ser removido, nunca o contrário.

### 8.2 Queda no meio

| Falha | Efeito | Recuperação |
| --- | --- | --- |
| Core cai depois de criar o diretório e antes de confirmar a execução | Diretório sem linha no banco | Na partida, o core remove os diretórios sem execução e mais antigos que um prazo. O cliente que repetir o disparo com a mesma chave cria a execução normalmente |
| Core cai depois de gravar as saídas e antes de confirmar o estado | A tentativa ainda consta como viva | O agente reenvia o resultado (fila durável, ADR-007 regra 7). O core grava de novo pelo mesmo `result_id`, sem duplicar, e confirma |
| Core cai no expurgo, depois de marcar e antes de remover | Linha marcada, diretório presente | A partida repete a remoção |
| Linha `queued` sem diretório (restauração antiga, remoção indevida) | Execução sem dados | Falha como `interrupted`, com o motivo registrado |

### 8.3 Backup e restauração (RNF-015, ADR-004)

O backup de cada arquivo SQLite usa a API de backup online. **A ordem importa: primeiro `platform.db`, depois os demais armazenamentos.** Como o dado é gravado antes do estado (D3), todo o que o banco da plataforma referencia no instante do backup já existe nos armazenamentos copiados depois. O contrário (copiar uma execução e depois o banco) poderia deixar linhas sem dados.

Depois de uma restauração, a partida reconcilia: diretórios sem linha são removidos, linhas sem diretório seguem a última linha da tabela acima, e as tentativas vivas no instante do backup viram `interrupted` na reconciliação com os agentes (RF-009). O backup é inútil sem a chave mestra do cofre (RF-011). O formato do arquivo, o selo do manifesto e a restauração em modo de manutenção estão na DEC-145 e em `docs/operations/backup-restore.md` (M8).

### 8.4 Migrações (RNF-010)

`schema_migrations` guarda cada migração aplicada e o arquivo do backup tirado antes. Só existem migrações para frente, e o retorno é pela restauração. Cada armazenamento de execução guarda a versão do próprio esquema em `PRAGMA user_version`, e uma execução antiga é lida por código que conhece a versão dela. Não há migração em massa dos milhares de arquivos.

## 9. Retenção e apagamento

São **três níveis**, porque o RF-010 e o RNF-016 exigem apagar os dados da execução, e o RF-010 também manda manter o histórico só com os metadados. Separar o detalhe do resumo mantém o banco pequeno (seção 10). Os prazos padrão foram aprovados (Q-DM.3, DEC-79) e são configuráveis por ambiente:

| Nível | O que apaga | Quando | Efeito |
| --- | --- | --- | --- |
| Dados da execução | O diretório da execução (`run.db`, tabelas, logs, artefatos) | `runs.data_expires_at`, definido no fim da execução pela retenção do ambiente (RF-010) | `data_purged_at` marcado. A execução continua no histórico, sem saídas, logs nem artefatos |
| Histórico detalhado | Linhas de `step_runs`, `attempts`, `attempt_rejected_results` e `state_transitions` | Prazo próprio, em geral maior que o dos dados e menor que o da execução | `runs` continua como resumo |
| Resumo da execução | A linha de `runs` e o que depende dela | Prazo próprio, o maior dos três | A execução some do histórico |

A auditoria tem retenção própria e independente (RF-020). Todo expurgo é auditado.

Como o banco da plataforma não guarda dados da execução (D1), o expurgo dos dados é a remoção do diretório, e não uma limpeza linha a linha. Isso é o que torna o CA-010.5 verificável.

**Limites do apagamento.** O requisito diz "não recuperáveis pela interface, pela API nem no disco". Remover um arquivo no NTFS ou num SSD não garante o apagamento físico dos blocos: isso depende do sistema de arquivos e do dispositivo. O que o modelo garante é que, depois do expurgo, nenhum arquivo da plataforma guarda uma cópia legível dos dados. Isso inclui o banco da plataforma, que pelo princípio D1 nunca os teve. Cópias em backups anteriores seguem a retenção do próprio backup. Quem precisar de apagamento físico usa volume cifrado e descarta a chave, e a documentação de privacidade deve dizer isso explicitamente (RNF-016).

Os campos do banco da plataforma que ainda podem conter dado de pessoas são os rótulos de autoria (`created_by`, `triggered_by`, rótulo da auditoria) e o endereço de e-mail do `notification_outbox`. Eles saem com a linha que os contém. Os parâmetros de uma agenda também são configuração do ambiente e ficam no banco.

## 10. Capacidade e crescimento

**Medição** (esta proposta, `schema/platform.sql` com dados sintéticos): 20 000 execuções de um fluxo de 10 etapas, com 1,2 tentativa por etapa e uma auditoria de entrega de segredo a cada duas etapas, geradas por um *script* de teste. O resultado, num SQLite 3.45 comum, num único processo, sem carga concorrente e com o arquivo em *cache*:

| Medida | Valor |
| --- | --- |
| Tamanho do arquivo | 413 MB, ou **21,7 KB por execução** |
| Linhas | 20 000 execuções; 198 000 etapas; 238 000 tentativas; 1,37 milhão de transições; 119 000 registros de auditoria |
| Maior consumidor | `state_transitions` e seu índice, cerca de 60% do arquivo |
| Próxima execução da fila (200 enfileiradas) | p50 0,008 ms, p99 0,04 ms |
| Página de 50 do histórico, por ambiente ou por fluxo | p50 0,04 ms, p99 0,16 ms |
| Etapas, transições e tentativas de uma execução | p50 0,01 a 0,04 ms |
| Execuções a expurgar | p50 0,003 ms |

Um primeiro desenho tinha um segundo índice em `state_transitions`, por entidade. A medição mostrou que ele custava 85 MB (17%) para atender a consultas que o índice por execução já atende, e ele foi removido.

**O que a medição não cobre:** a latência sob escrita concorrente de 20 execuções, o efeito do antivírus e de discos lentos, o Windows Server e o servidor de referência (16 vCPU, 32 GB). Os números do RNF-014 continuam sendo verificados no teste de carga do produto. A medição só mostra que o esquema e os índices não são um gargalo previsível nas consultas quentes.

**Projeção** (aritmética sobre os 21,7 KB, não uma medição). O fator que domina é o número de execuções por dia e quanto tempo o detalhe fica retido:

| Execuções por dia | Crescimento por dia | Por ano | Com 90 dias de histórico detalhado |
| --- | --- | --- | --- |
| 1 000 | 22 MB | 8 GB | 2 GB |
| 5 000 | 108 MB | 40 GB | 10 GB |

Por isso o modelo separa o histórico detalhado do resumo da execução (seção 9): manter 365 dias de resumo e 90 dias de detalhe custa uma fração (Q-DM.3, DEC-79).

### Consultas quentes e seus índices

| Consulta | Índice |
| --- | --- |
| Próxima execução a despachar | `runs_dispatch`, parcial, só `queued` |
| Execuções em curso de um fluxo (limite por fluxo) | `runs_running_by_flow`, parcial |
| Execuções que esgotaram a espera máxima | `runs_expiring`, parcial |
| Histórico por ambiente, fluxo ou estado | `runs_history`, `runs_by_flow`, `runs_by_state` |
| Etapas prontas para despacho | `step_runs_pending`, parcial |
| Retentativas vencidas | `step_runs_retry_due`, parcial |
| Tentativas vivas de um agente (reconciliação) | `attempts_by_agent`, parcial |
| Agendas vencidas | `schedules_due`, parcial |
| Execuções a expurgar | `runs_purge`, parcial |
| E-mails a enviar | `notification_outbox_due`, parcial |
| Trilha de auditoria por momento, autor, alvo ou ação | `audit_events_at`, `_actor`, `_target`, `_action` |

## 11. Como foi verificado

- O `check_schema.py` carrega os dois arquivos SQL e roda 77 verificações. Elas confirmam que as chaves estrangeiras e a integridade estão limpas e que **o banco recusa** o que os requisitos proíbem:
  - uma transição de estado fora das máquinas;
  - alterar uma versão de fluxo ou de tipo de etapa;
  - alterar ou apagar a auditoria;
  - uma segunda tentativa viva na mesma etapa;
  - a mesma chave de idempotência;
  - o mesmo horário de agenda disparado duas vezes;
  - a mesma concessão de papel repetida;
  - a importação repetida do mesmo pacote;
  - remover uma biblioteca em uso;
  - uma saída de etapa alterada.

  Confirmam também que a ordem de despacho é prioridade e depois chegada e que o plano da consulta usa o índice parcial sem ordenar. Todas passaram.
- Os dois esquemas também foram carregados com o SQLite que o produto usa (`Microsoft.Data.Sqlite` 10.0.12, SQLite 3.53.3), sem erro, com a coluna gerada, o FTS5 e os gatilhos funcionando.
- **Não verificado:** o comportamento sob concorrência e sob falha injetada (RNF-005), a execução no Windows Server e a recuperação descrita na seção 8, que é desenho. Os testes permanentes do produto precisam cobri-los.

## 12. Lacunas e questões para os mantenedores

Duas lacunas pediam decisão **antes** da implementação dos módulos que dependem delas. Os mantenedores aprovaram abrir uma ADR para cada (DEC-79): a do cofre é a ADR-012 (DEC-81), e a do canal de administração local é a ADR-013 (DEC-85).

1. **O cofre não tinha ADR** (resolvida pela ADR-012, DEC-81). O RF-011 diz que o mecanismo de proteção da chave mestra é "decidido em ADR", e a Arquitetura v0 e o RF-018 supõem a rotação da chave mestra pela CLI. Nenhuma das ADR-001 a ADR-011 decide a cifra, o formato do envelope, a proteção da chave mestra no Windows ou a rotação. O modelo deixa os valores atrás de uma interface do módulo, e isso vale também para o segredo do segundo fator.
2. **A administração local não tinha canal definido** (resolvida pela ADR-013, DEC-85). O RF-018 manda que os comandos de administração local (catálogo, credenciais de agentes, chave de promoção, origens, modo, autoaprovação, backup) só rodem no servidor, por administrador do sistema operacional. A Arquitetura v0 diz que a CLI não contorna autenticação nem auditoria, e o AP-04 faz do core o único gravador. Nenhum documento diz **como** a CLI chega ao core para executar esses comandos. Eles não podem estar na API pública (CA-024.1, CA-026.4, CA-019.6) e precisam de autenticação pelo sistema operacional.

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 03/11/2026 (DEC-79).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-DM.1 | Abrir uma ADR para o cofre e a chave mestra (cifra, envelope, proteção no Windows, rotação sem indisponibilidade, backup da chave)? | Sim, antes de implementar o cofre. Até lá, o cofre fica atrás de uma interface |
| Q-DM.2 | Abrir uma ADR para o canal de administração local entre a CLI e o core? | Sim, antes de implementar os comandos do RF-018 e do ADR-010. A ADR compara as opções de canal local autenticado pelo sistema operacional |
| Q-DM.3 | Aprovar o princípio D1 (nenhum dado de execução no banco da plataforma) e os três níveis de retenção? | Sim. Prazos padrão provisórios: dados da execução, 30 dias; histórico detalhado, 90 dias; resumo da execução, 365 dias; auditoria, retenção própria. Todos configuráveis por ambiente |
| Q-DM.4 | As pastas são planas na v1, ou hierárquicas? | Planas na v1, com um nome único por ambiente. O RF-019 e o CA-019.7 só pedem papéis por pasta, e a hierarquia traria herança de papéis |
| Q-DM.5 | A autorização das execuções, dos logs e dos artefatos segue a **pasta atual** do fluxo? | Sim. Mover um fluxo de pasta muda quem vê o histórico dele. A alternativa, guardar a pasta em cada execução, deixa o histórico preso à pasta antiga |
| Q-DM.6 | Aprovar as transições de etapa, de tentativa e de execução da seção seguinte? O RF-023 publica os estados e o diagrama da execução, mas não as transições de etapa e de tentativa | Sim, como estão no `state_machine` |
| Q-DM.7 | Rascunhos só no navegador, e publicar conteúdo idêntico ao da última versão não cria versão nova? | Sim às duas. Toda execução aponta para uma versão imutável, e uma gravação repetida (rede, SDK e IDE) é idempotente |
| Q-DM.8 | Arquivos de tipos de etapa em armazenamento endereçado por conteúdo, com os *hashes* no banco? | Sim |
| Q-DM.9 | Identificadores UUIDv7 em texto e horários em milissegundos inteiros? | Sim |
| Q-DM.10 | Tratar Identidade e Configuração como módulos com tabelas próprias, além dos da Arquitetura v0? | Sim. A Arquitetura v0 passa a listá-los no PR do aceite |
| Q-DM.11 | O esquema de uma execução antiga é lido pelo código da versão dela, sem migração em massa dos arquivos? | Sim |

## 13. Máquinas de estados

O RF-023 publica os seis estados da execução e o diagrama dela, e os sete estados da etapa. As transições abaixo foram aprovadas (Q-DM.6, DEC-79); as da execução são as do RF-023. A tabela `state_machine` do SQL as contém, e os gatilhos recusam qualquer outra (CA-023.1).

```mermaid
stateDiagram-v2
    direction LR
    state "Execução (run)" as RUN {
        [*] --> queued
        queued --> running: despacho
        queued --> cancelled: cancelamento
        queued --> expired: espera máxima esgotada
        running --> succeeded
        running --> failed
        running --> cancelled: cancelamento
        failed --> running: retomada manual
    }
```

```mermaid
stateDiagram-v2
    direction LR
    state "Etapa (step run)" as STEP {
        [*] --> pending
        [*] --> skipped: ramo não escolhido
        pending --> running: tentativa despachada
        pending --> skipped
        pending --> cancelled
        running --> succeeded
        running --> waiting_retry: falhou, há nova tentativa
        running --> failed
        running --> cancelled
        running --> pending: despacho recusado
        waiting_retry --> pending: atraso vencido
        waiting_retry --> cancelled
        failed --> pending: retomada manual
        cancelled --> pending: retomada manual
    }
```

```mermaid
stateDiagram-v2
    direction LR
    state "Tentativa (attempt)" as TRY {
        [*] --> dispatched
        dispatched --> running: agente iniciou
        dispatched --> refused: DispatchRefused
        dispatched --> failed: perdida antes de iniciar
        dispatched --> cancelled
        running --> succeeded
        running --> failed: categoria da falha
        running --> cancelled
    }
```

- Uma etapa que falha passa por `running`. Não há `pending → failed`: a falha sempre tem uma tentativa.
- Na retomada manual, voltam a `pending` a etapa que falhou e as irmãs que foram canceladas por causa dela. As concluídas mantêm as saídas (CA-009.6), e as ignoradas continuam ignoradas.
- "Tempo esgotado" e "interrompida" são categorias da falha de uma tentativa, não estados (RF-023, RF-003).
- Os estados de uma tentativa (`dispatched`, `refused`) não estão no RF-023; foram aprovados com as transições (DEC-79).

## 14. Rastreabilidade

| Requisito | Onde é atendido |
| --- | --- |
| RF-001, RF-025, CA-025.6 | `flows`, `flow_versions` (conteúdo normalizado e *hash*), `flow_version_refs` |
| RF-002, CA-010.4 | `step_runs` (blocos, `iteration_path`, subfluxo) |
| RF-003 | `attempts.failure_category`, `step_runs.next_attempt_at`, `runs.retry_of_run_id`, `attempt_errors` |
| RF-004, RF-024 | `step_types`, `step_type_versions`, `step_type_files`, `catalog_*` |
| RF-007, RF-022 | `schedules`, `schedule_fires`, `calendars`, `calendar_holidays` |
| RF-008 | `runs_dispatch`, `flow_settings`, `runs.queue_deadline_at`, `step_runs.pending_reason` |
| RF-009, ADR-007 | `attempts` (`dispatch_seq`, índice de tentativa viva), `attempt_rejected_results`, `run_resumes` |
| RF-010 | `config_values`, armazenamento da execução (`step_outputs`, `output_tables`, `artifacts`), retenção |
| RF-011 | `secrets`, `secret_flows`, `connections`; valores no cofre |
| RF-012 | `agents`, `agent_credentials`, `agent_enrollments` |
| RF-015, DEC-43 | `state_transitions`, `notification_rules`, `notification_outbox`, `logs` |
| RF-017, CA-017.2 | `idempotency_keys`, `version` por recurso |
| RF-019 | `users`, `role_grants`, `directory_memberships`, `api_tokens`, `sessions`, `folders` |
| RF-020 | `audit_events`, `audit_anchors` |
| RF-023 | `state_machine`, `state_transitions` e gatilhos |
| RF-026 | `installation`, `environments`, `environment_id` nas tabelas de domínio |
| RF-027, ADR-010 | `promotion_*`, `flow_activations` |
| RF-028 | `state_variables`, `state_variable_writers`, `state_tables` |
| RF-029 | `network_allowlist` |
| RNF-005 | Gatilhos, restrições, ordem de gravação (D3), idempotência |
| RNF-007 | Tempos em UTC; fuso nomeado em `schedules` |
| RNF-010, RNF-015 | `schema_migrations`, ordem de backup (seção 8.3) |
| RNF-016 | D1, retenção em níveis, mascaramento |
| RNF-020 | Tabelas por módulo (seção 5) |

## Complemento do M3: janelas de falha de login

A migração 1 (`platform.sql`) permanece imutável. A migração 2,
[`0002-login-windows.sql`](schema/0002-login-windows.sql), acrescenta `auth_login_failures`
(user_id, at, id) para a janela móvel durável da DEC-112 provisória. Conserva usuários, sessões e tokens
existentes; o migrador faz backup antes de atualizar uma instalação M2. O teste de atualização verifica
os dados preservados e as chaves estrangeiras. Cada login falho remove tentativas anteriores à janela,
grava a falha e atualiza `users.failed_attempts`/`locked_until` na mesma transação que a auditoria.
O sucesso apaga as falhas acumuladas. Tentativas durante o bloqueio não estendem o prazo nem acrescentam
linhas. O número de linhas recentes por conta é limitado pelo limiar de bloqueio configurado.

A DEC-113 provisória define renovação exata por requisição de primeiro plano no M3: `last_activity_at`
e `expires_at` mudam juntos. A anotação da migração inicial sobre gravar no máximo uma vez por minuto
fica como histórico do desenho, sem alterar os bytes dessa migração já publicada. Eventos e recargas
marcadas de fundo não escrevem atividade nem prorrogam a sessão (ADR-009). O N6 medirá o custo antes
de qualquer coalescência que possa mudar a semântica de expiração.

## Complemento do M6: localização de artefatos e etapa isolada

A migração 3, [`0003-artifact-locations.sql`](schema/0003-artifact-locations.sql), acrescenta
`artifact_locations` (artefato → execução), para que as rotas de artefatos achem o arquivo pelo id sem ler
outro módulo (DEC-131 provisória). A migração 4, [`0004-isolated-step.sql`](schema/0004-isolated-step.sql),
acrescenta `runs.isolated_node_id`: a etapa que uma execução de gatilho `ide` roda sozinha, nula em todas as
outras (DEC-132 provisória, CA-025.4). As entradas dessa etapa ficam no armazenamento da execução. As duas
migrações só acrescentam e preservam os dados existentes.

## Complemento do M7: segundo fator opcional

A migração 5, [`0005-second-factor.sql`](schema/0005-second-factor.sql), acrescenta `users.second_factor_state`
(`pending` entre o início do cadastro e o primeiro código, `active` depois) e `users.second_factor_step`, o último
passo do RFC 6238 aceito, que recusa um código usado duas vezes (DEC-144 provisória, RF-019). O segredo não fica
neste banco: é um valor do módulo do cofre em `vault.db`, de tipo `second_factor`, no escopo `installation` em
lugar de um ambiente, cifrado pelo envelope da ADR-012. Assim `users.second_factor_secret`, previsto na migração 1
com formato pendente, fica sempre nulo. Desligar o fator, pela própria pessoa ou pelo administrador, apaga o valor
do cofre depois do commit. A migração só acrescenta e preserva os dados existentes.
