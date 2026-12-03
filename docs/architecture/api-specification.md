# Especificação da API pública

**Estado:** Aceita em 03/11/2026 (DEC-80). Os mantenedores aprovaram as recomendações das questões Q-AP.1 a Q-AP.12 (seção 9). As permissões da seção 3.2 entraram na matriz do RF-019, e a exceção de `GET /health/live` entrou no RNF-002.
**Fontes:** RF-017 (API), RF-019 (papéis), RF-020 (auditoria), RF-023 (estados), RF-015 e RF-016 (interface e monitoramento), ADR-008 (cliente gerado da OpenAPI), ADR-009 (eventos), ADR-010 (promoção), ADR-011 (diagnósticos), ADR-012 (cofre), [Modelo de dados](data-model.md) e Arquitetura v0.
**Arquivo legível por máquina:** [`../api/openapi.yaml`](../api/openapi.yaml) (OpenAPI 3.2.0). Ele traz as convenções e 32 operações das rotas centrais. As demais rotas do catálogo (seção 4) entram no arquivo à medida que forem especificadas.

**Complemento M3:** [contrato de segurança, erros e auditoria](api-security.md) (DEC-112 provisória). Valores de sessão, CSRF, bloqueio e limites são fonte única nesse documento.

## 1. Objetivo e escopo

A API HTTP é a **única** porta de entrada para as operações de domínio (RF-017): a interface web, a CLI e sistemas externos usam a mesma especificação, sem rotas privadas (RF-016, CA-016.1). Este documento fixa as convenções, o catálogo de rotas, o mapa de permissões e o catálogo de eventos. O OpenAPI guarda o detalhe dos esquemas.

**Fora da API pública:**

- **Administração local.** Catálogo de bibliotecas, credenciais de agentes, chave mestra, protetor e chave de recuperação do cofre (ADR-012), chave de promoção, origens, modo da instalação, autoaprovação, backup e restauração e o primeiro administrador são comandos locais do RF-018. Não existem rotas para eles. A tentativa pela API é recusada (CA-024.1, CA-026.4, CA-019.6) e auditada. A CLI chega ao core por um pipe nomeado servido pelo core, fora da API pública (ADR-013, DEC-85).
- **Protocolo agente–core.** É gRPC com TLS mútuo (ADR-007), e a porta dos agentes não é a da API.

## 2. Convenções

### 2.1 Versão, formato e URL

| Assunto | Regra |
| --- | --- |
| Base | `https://<host>/api/v1`. Mudança incompatível só em `/api/v2`, com o período de descontinuação do RNF-011 (DEC-46). Campos e tipos de evento novos são mudança compatível |
| Formato | JSON em UTF-8 (`application/json`). Erros em `application/problem+json`. Fluxos e arquivos de tipos de etapa são texto dentro do JSON, ou `text/yaml` e `application/zip` nas rotas de arquivo |
| Nomes | Campos em `camelCase`. Rotas em minúsculas, com hífen. Substantivos no plural |
| Enumerações | Minúsculas em inglês, com os nomes de estado da DEC-57 (`queued`, `running`, `succeeded`, `failed`, `cancelled`, `expired`) |
| Tempo | RFC 3339 em UTC com `Z`. A interface converte para o fuso do usuário. Durações em milissegundos inteiros, com o sufixo `Ms` |
| Identificadores | UUID (UUIDv7) em texto, globalmente únicos. Um fluxo também se endereça por `chave` e ambiente |
| Tamanhos | Corpo JSON até 1 MiB por padrão. Arquivo de fluxo até 1 MiB (ADR-005). Pacote de promoção até 100 MB (ADR-010). Listas até 200 itens por página |

### 2.2 Ambiente

Todo recurso pertence a um ambiente. Os identificadores são únicos na instalação, então uma rota de um recurso não precisa dele. As rotas de lista e de criação recebem `environment=production|development`: **obrigatório no modo Misto, implícito nos outros** (`GET /installation` diz qual é o caso). A autorização usa o ambiente do recurso (CA-019.2) (Q-AP.1).

### 2.3 Autenticação

| Quem | Como | Detalhes |
| --- | --- | --- |
| Pessoa na interface | Cookie de sessão `__Host-arp_session`, `HttpOnly`, `Secure`, `SameSite=Strict` | Métodos que alteram dados exigem o cabeçalho `X-CSRF-Token`, com o valor de `GET /session` (Q-AP.12). Expira por inatividade (RNF-002). Os fluxos de eventos e as recargas marcadas com `X-Arp-Background` não renovam a sessão (ADR-009) |
| CLI | `Authorization: Bearer <token>` | Token de pessoa, obtido por `POST /tokens` com usuário e senha, válido por 12 horas, configurável (Q-AP.5) |
| Sistema externo | `Authorization: Bearer <token>` | Token de conta de serviço, com escopo, validade e revogação imediata (RF-019, CA-019.4) |

O token tem a forma `arp_<prefixo>_<segredo>`. O servidor guarda só o prefixo e o SHA-256 do segredo, e o valor aparece **uma vez**, na criação. Uma rota sem credencial responde 401 (RNF-002). A única exceção é `GET /health/live`, que o RNF-002 admite (Q-AP.8).

### 2.4 Autorização

1. Cada operação exige uma **permissão** (`x-permission` no OpenAPI), e cada permissão vale para alguns papéis (seção 3). Papéis são concedidos por ambiente e, opcionalmente, por pasta (DEC-37).
2. Um recurso de fluxo (execuções, logs, saídas, artefatos, agendas) é avaliado pela **pasta atual do fluxo**. Quem não tem papel nela não o vê (CA-019.7).
3. Um token só executa as ações e fluxos do seu escopo (CA-019.5, CA-017.4).
4. **Recurso fora do alcance responde 404, não 403**, para não revelar que ele existe. Uma permissão que falta num recurso visível responde 403 (Q-AP.11).
5. Todo acesso recusado é registrado na auditoria (RF-019, RF-020). Para o registro não virar um meio de encher a trilha, recusas repetidas da mesma identidade na mesma janela são agregadas num só registro, com a contagem.
6. A interface esconde ações por conveniência, e a API as recusa (CA-016.2).
7. A autorização vem antes do julgamento do corpo (DEC-138, provisório): uma escrita sem id no caminho de quem não tem a permissão da operação em nenhum ambiente responde 403 antes de o corpo ser lido, e uma rota de um recurso procura o recurso e confere a permissão (regra 4) antes de validar o corpo. As listas continuam filtrando o que o chamador vê.

### 2.5 Erros

Formato RFC 9457 (`application/problem+json`), com os campos `type`, `title`, `status` e `detail` e as extensões `code` (código estável de máquina), `correlationId` e, quando cabe, `errors[]`. Nunca há rastro de pilha nem caminho interno (CA-017.3). O `errors[]` de um documento recusado traz o código, o arquivo, a linha, a coluna, o caminho e a mensagem do catálogo da plataforma, no idioma do chamador (CA-001.2, ADR-011).

| Estado | Códigos (`code`) |
| --- | --- |
| 400 | `request.malformed` |
| 401 | `auth.invalid_credentials`, `auth.token_expired`, `auth.token_revoked`, `auth.second_factor_required`, `auth.session_expired` |
| 403 | `permission.denied`, `csrf.invalid`, `run.environment_not_allowed` (IDE em instalação de Produção, CA-026.3), `promotion.self_approval_disabled`, `auth.invalid_credentials` e `auth.local_user_required` na troca da própria senha (DEC-138, provisório) |
| 404 | `resource.not_found` |
| 405 | `catalog.local_only`, `mode.local_only`, `credentials.local_only` (administração local, seção 1) |
| 409 | `resource.name_taken`, `run.not_cancellable`, `run.not_resumable`, `run.dropped_by_overlap_policy`, `promotion.validation_failed`, `role_grant.exists`, `role_grant.last_administrator`, `step_type.version_exists` (DEC-129, provisório), `flow.activation_requires_promotion` (DEC-138, provisório), `promotion.no_target`, `promotion.not_pending` e `flow.no_previous_version` (DEC-139, provisório), `promotion.no_key` (DEC-140, provisório) |
| 410 | `run.data_purged` (dados além da retenção, CA-010.5), `route.retired` (rota descontinuada depois da data publicada, DEC-148, provisório) |
| 412 | `concurrency.stale` |
| 413 | `request.too_large` (corpo de segredo acima de 64 KiB, DEC-138, provisório; pacote de promoção acima de 100 MB, DEC-140, provisório) |
| 422 | `validation.failed`, `flow.invalid`, `params.invalid` (CA-010.1), `idempotency_key_reused`, `state.value_wrong_type`, `state.value_too_large`, `state.writer_unknown` (RF-028, provisório), `step_type.invalid`, `catalog.dependency_missing` (CA-024.2, DEC-129, provisório), `auth.password_policy` (DEC-138, provisório), `promotion.package_refused` com o código estável da recusa em `errors` (CA-027.2, DEC-140, provisório) |
| 423 | `auth.account_locked` (CA-019.3) |
| 428 | `concurrency.required` (falta `If-Match`) |
| 429 | `rate.limited`, `stream.limit` |
| 500 | `internal.error`. Só o identificador de correlação, nunca o detalhe |
| 503 | `service.unavailable` |

### 2.6 Idempotência e concorrência

- `Idempotency-Key` nas criações que podem ser repetidas por falha de rede: disparo de execução (CA-017.2), criação de fluxo e de versão, pedido de promoção. A mesma chave com o mesmo corpo devolve o recurso original (`200` e `Idempotent-Replayed: true`). A mesma chave com outro corpo é um 422 `idempotency_key_reused`. A chave vale por pelo menos 24 horas (provisório, configurável).
- Recursos editáveis devolvem `ETag` (a `version` do recurso). Alterá-los exige `If-Match`, e uma versão velha responde 412 (`If-Match` ausente: 428).
- Versões de fluxo, versões de tipo de etapa e saídas são imutáveis. Não há rota que as altere.

### 2.7 Limites, descontinuação e correlação

- **Limite de taxa** por identidade e limite de fluxos de eventos abertos (RF-017, P1, padrão provisório): 429 com `Retry-After`.
- **Descontinuação** (CA-017.5): uma rota descontinuada continua funcionando até a data publicada e avisa na resposta, com os cabeçalhos `Deprecation` (RFC 9745) e `Sunset` (RFC 8594) e um `Link` para a documentação. Depois da data, até uma versão remover a rota, ela responde 410 `route.retired` com os mesmos cabeçalhos (DEC-148, provisório). Na v1 nenhuma rota do produto está descontinuada.
- **Correlação** (RNF-006): toda resposta traz `X-Correlation-Id`. O cliente pode enviar o próprio.

### 2.8 Conteúdo não confiável

Logs, saídas, nomes de artefatos, mensagens de erro e capturas vêm do código das etapas e são não confiáveis (T-09, RNF-016).

- A API os devolve como texto em JSON, nunca como HTML. A interface os exibe como texto.
- Respostas levam `X-Content-Type-Options: nosniff`.
- Um artefato é baixado sempre como anexo (`Content-Disposition: attachment`), com uma política de segurança de conteúdo que o isola. A única exceção são as capturas de tela de etapas de navegador (CA-025.5), servidas na linha depois de o core conferir os bytes.
- Todo *download* é auditado (RNF-016).
- Nenhuma rota devolve o valor de um segredo (CA-011.1). O valor é só de escrita.

### 2.9 Listas, filtros e páginas

- Paginação por **cursor** (`limit`, `cursor`), sem total. A resposta traz `page.nextCursor`. O cursor é opaco e estável sob inserções (Q-AP.7).
- Filtros por parâmetros de consulta, um por campo, com os do histórico do CA-015.3: fluxo, pasta, estado (lista), origem do disparo, período e ambiente.
- A ordem padrão é a mais recente primeiro. A fila ordena por despacho (`sort=queue`): prioridade e chegada (CA-008.1).
- As listas que a interface usa como retrato de tela trazem `position`, o identificador do último evento lido **antes** da consulta, para abrir o fluxo de eventos a partir dele (ADR-009).

## 3. Permissões

### 3.1 Permissões da matriz do RF-019

| Permissão | Papéis | Cobre |
| --- | --- | --- |
| `users.manage` | Administrador | Usuários, concessões de papéis, contas de serviço e tokens |
| `settings.manage` | Administrador | Configurações, retenção, pastas, agentes (drenagem) e valores de configuração |
| `secrets.write` | Administrador | Criar e substituir segredos e conexões |
| `ide.use` | Desenvolvedor | IDE e salvar versões de fluxos e de tipos de etapa, no ambiente de desenvolvimento |
| `run.trigger` | Operador; Desenvolvedor só em desenvolvimento | Disparar uma execução, ou uma etapa isolada (IDE) |
| `run.control` | Operador; Desenvolvedor só nas execuções que ele disparou em desenvolvimento | Cancelar e retomar execuções (Q-AP.3) |
| `promotion.request` | Desenvolvedor | Solicitar promoção e exportar pacote |
| `promotion.approve` | Aprovador | Aprovar ou rejeitar uma promoção e reverter uma versão |
| `schedule.manage` | Operador | Agendas |
| `history.view` | Os seis papéis | Status e histórico de execuções, fila, estado dos agentes e metadados de fluxos |
| `data.view` | Desenvolvedor, Aprovador, Operador | Logs, entradas, saídas e artefatos |
| `audit.read` | Auditor | Consultar e exportar a trilha de auditoria |

O Leitor vê status e histórico, mas não saídas nem artefatos (RF-019). O Administrador não tem `audit.read` por padrão. Quem acumula os dois papéis precisa de uma concessão explícita, que fica auditada.

### 3.2 Permissões acrescentadas pela API

O RF-019 não dizia quem executa estas ações. As permissões seguem o que o RF-015, o RF-016 e os demais requisitos descrevem de cada tela, e foram aprovadas com a matriz do RF-019 (Q-AP.2, DEC-80).

| Permissão | Papéis | Cobre | Base |
| --- | --- | --- | --- |
| `definition.read` | Desenvolvedor, Aprovador | Ler o texto das versões de fluxo e dos tipos de etapa. O Aprovador precisa dele para revisar uma promoção | RF-025, RF-027 |
| `secrets.read` | Administrador, Desenvolvedor, Aprovador | Ver **metadados** de segredos e conexões (nome, tipo, datas, uso), nunca o valor. O desenvolvedor referencia credenciais pelo nome | RF-011 |
| `catalog.read` | Administrador, Desenvolvedor, Aprovador | Consultar e exportar o catálogo, só leitura | RF-024 |
| `config.read` | Administrador, Desenvolvedor, Operador, Aprovador | Ler as configurações do ambiente | RF-010 |
| `flow.settings.manage` | Operador, Administrador | Limites, sobreposição, espera máxima e prioridade padrão de um fluxo; notificações por fluxo | RF-008, ADR-005, DEC-43 |
| `calendar.manage` | Administrador | Calendários e feriados. Leitura: `schedule.manage` | RF-022, RF-016 |
| `state.manage` | Administrador | Consultar, corrigir e limpar o estado persistente | RF-028 |
| `network.manage` | Administrador | Lista de destinos permitidos (P1) | RF-029, CA-029.3 |
| `promotion.import` | Aprovador | Importar um pacote de promoção (Q-AP.9) | ADR-010 |
| `metrics.read` | Administrador, Operador; contas de serviço | Métricas em formato aberto e saúde detalhada | RF-015, RNF-006 |

### 3.3 Efeito no RF-019

A aprovação da seção 3.2 e das respostas de Q-AP.2, Q-AP.3, Q-AP.4 e Q-AP.6 **alterou o RF-019** (DEC-80): a matriz ganhou as linhas destas permissões, e as regras passaram a dizer quem cria usuários, quem concede papéis e o que uma conta de serviço pode receber. O CA-019.1 passa a percorrer a matriz completa pela API: o teste lê o `x-permission` de cada operação do OpenAPI e a tabela de papéis.

## 4. Catálogo de rotas

A coluna **OA** marca as operações que já estão em `openapi.yaml`. A coluna **Perm.** usa as permissões da seção 3. Os caminhos omitem `/api/v1`.

### 4.1 Sessão e identidade

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `POST /session` | Entrar (cookie) | nenhuma | RF-019 | ✔ |
| `GET /session` | Identidade, papéis e token CSRF | nenhuma | RF-016 | ✔ |
| `DELETE /session` | Sair; fecha os fluxos de eventos da sessão | nenhuma | RF-016 | ✔ |
| `POST /session/password` | Trocar a própria senha | nenhuma | RF-019 | ✔ |
| `POST /tokens` | Entrar pela CLI: usuário, senha e código; devolve um token de pessoa | nenhuma | RF-018 | ✔ |
| `DELETE /tokens/{id}` | Revogar um token (efeito imediato) | `users.manage`; o dono, o próprio | CA-019.4 | |
| `GET, POST /users`; `GET, PATCH, DELETE /users/{id}` | Contas locais e do AD. No M3 só `GET, POST /users` e `GET /users/{id}`, de contas locais; as contas do AD vêm do primeiro login (DEC-137); `PATCH` corrige e desativa e `DELETE` elimina os dados pessoais (DEC-156) | `users.manage` | RF-019, RNF-016 | ✔ (M3, M8) |
| `POST /users/{id}/unlock`, `/password-reset` | Desbloquear conta; redefinir senha | `users.manage` | CA-019.3 | |
| `GET, POST /service-accounts`; `GET, PATCH, DELETE /service-accounts/{id}` | Contas de serviço; desativar ou remover recusa os tokens na requisição seguinte (DEC-136) | `users.manage` | RF-019, DEC-136 | ✔ |
| `GET, POST /service-accounts/{id}/tokens`; `DELETE /service-accounts/{id}/tokens/{tokenId}` | Tokens com escopo e validade de até 366 dias; o valor aparece só na criação; a revogação tem efeito imediato (DEC-136) | `users.manage` | RF-017, CA-017.4, CA-019.4, CA-019.5, DEC-136 | ✔ |
| `GET, POST /role-grants`; `DELETE /role-grants/{id}` | Concessões por ambiente e pasta, a pessoas (`userId`) ou a grupos do AD (`groupSid`, DEC-137) | `users.manage` | RF-019, DEC-37, DEC-137 | ✔ |
| `GET /directory/groups` | Buscar grupos do AD para conceder papéis | `users.manage` | DEC-36 | |
| `GET, POST /folders`; `PATCH, DELETE /folders/{id}` | Pastas (leitura: `history.view`); no M3 só a leitura `GET /folders` (DEC-117) | `settings.manage` | DEC-37 | |

**Usuários e concessões no M3** (Plano de entrega, M3: "usuários locais com senha" e "papéis por ambiente"). O core serve `GET, POST /users`, `GET /users/{id}`, `GET, POST /role-grants` e `DELETE /role-grants/{id}`, com auditoria `user.create`, `role_grant.create` e `role_grant.delete` e recusas em `authorization.denied`. A senha nunca aparece numa resposta, na auditoria nem no registro de idempotência. Os papéis são lidos a cada requisição, então uma concessão ou revogação vale na requisição seguinte da pessoa, por sessão ou por token. Regras **provisórias**, a confirmar pelos mantenedores:

- A regra do RF-019 (DEC-80) — Administrador em algum ambiente cria usuários; conceder papel num ambiente exige ser Administrador nele — é lida como `users.manage` no ambiente inteiro. Uma concessão de Administrador limitada a uma pasta não administra usuários nem concessões.
- `GET /role-grants` lista só as concessões dos ambientes que o chamador administra; uma concessão de outro ambiente responde 404 no `DELETE`.
- A última concessão de Administrador no ambiente inteiro, de pessoa ativa, de um ambiente não é removida (409 `role_grant.last_administrator`), para que nenhum ambiente perca a administração.
- Nome de usuário repetido, sem distinguir maiúsculas, é 409 `resource.name_taken`; concessão repetida, 409 `role_grant.exists`; senha fora da política, 422 `auth.password_policy`.
- Quem não tem `users.manage` em nenhum ambiente recebe 403 (auditado) antes de o corpo ser avaliado. Identificadores (`userId`, `folderId`, ids no caminho) são UUID; outro texto é 422, ou 404 no caminho, e nunca entra na auditoria.
- O nome de exibição é guardado sem espaços nas pontas, tem até 200 caracteres e recusa caracteres de controle e de formatação bidirecional (U+202A a U+202E, U+2066 a U+2069). Campos desconhecidos no corpo são ignorados, como nas demais rotas de criação. As duas listas seguem a ordem padrão da seção 2.9, a mais recente primeiro.

### 4.2 Instalação e configuração

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /installation` | Modo, ambientes, versões | nenhuma | RF-026 | ✔ |
| `PUT, PATCH, POST, DELETE /installation` | Recusadas: 405 `mode.local_only`, auditadas; o modo muda só pela CLI local (DEC-134) | nenhuma | RF-026, CA-026.4 | ✔ |
| `GET /settings`; `PUT /settings/{key}` | Retenção, limites, prazos, autoaprovação; no M4 só as três chaves de retenção em dias (`retention.data_days`, `retention.detail_days`, `retention.summary_days`, DEC-79) | `settings.manage` | RF-010, RF-027 | ✔ |
| `GET, PUT, DELETE /settings/notifications/mail` | Servidor de correio das notificações, da instalação inteira: host, porta, TLS implícito ou STARTTLS obrigatório, remetente, endereço da interface para os links e o nome do segredo do cofre com a credencial, nunca a senha (DEC-126) | `settings.manage` em todos os ambientes | RF-015, RNF-002 | ✔ |
| `GET /configs`; `PUT, DELETE /configs/{name}` | Valores de configuração do ambiente, lidos pelos fluxos como `config.<nome>`; mudança auditada com nome e versões, nunca o valor | `config.read`; escrita `settings.manage` | RF-010, CA-010.6 | ✔ |
| `GET, PUT /network-allowlist` | Destinos permitidos (P1): a lista do ambiente, substituída inteira, com o *digest* como ETag; a troca é auditada com o que entrou e saiu (DEC-141) | `network.manage` | RF-029, CA-029.3 | ✔ |
| `GET, POST /calendars`; `GET, PUT, DELETE /calendars/{id}` | Calendários; excluir um calendário usado por agenda é 409 `calendar.in_use` | `calendar.manage`; leitura também `schedule.manage` | RF-022 | ✔ |
| `GET, PUT /calendars/{id}/holidays`; `POST /calendars/{id}/holidays/import` | Feriados (a lista substitui a anterior); importação por arquivo CSV `AAAA-MM-DD;nome` | `calendar.manage` | RF-022 | ✔ |
| `POST /calendars/{id}/seed` | Semente opcional de feriados nacionais brasileiros para um intervalo de anos; Carnaval e Corpus Christi só com `optionalDaysOff` (proposta) | `calendar.manage` | RF-022, CA-022.3 | ✔ |

### 4.3 Fluxos, tipos de etapa e catálogo

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /flows` | Fluxos visíveis | `history.view` | RF-016 | ✔ |
| `POST /flows` | Criar um fluxo com a primeira versão | `ide.use` | RF-001, RF-025 | ✔ |
| `POST /flows/validate` | Validar sem publicar: os diagnósticos são os da publicação | `ide.use` | CA-001.3, CA-025.2 | ✔ |
| `GET /flows/{id}` | Fluxo, versão ativa e configuração | `history.view` | RF-016 | ✔ |
| `PATCH /flows/{id}` | Mover de pasta, descrever, arquivar | `ide.use` | RF-019 | |
| `GET, PUT /flows/{id}/settings` | Limite de simultâneas, sobreposição, espera máxima, prioridade | `flow.settings.manage` | RF-008 | ✔ |
| `GET, PUT /flows/{id}/notifications` | Quem é avisado em falha, expiração ou agenda perdida | `flow.settings.manage` | DEC-43 | ✔ |
| `GET, POST /flows/{id}/versions` | Listar; salvar versão | `definition.read`; `ide.use` | CA-001.1, CA-025.6 | ✔ |
| `GET /flow-versions/{id}`; `GET /flow-versions/{id}/content` | Uma versão; o texto (`text/yaml`), para a exportação compatível com Git (DEC-28) | `definition.read` | RF-025 | ✔ |
| `GET /flows/{id}/activations` | Histórico de versões ativas | `definition.read` | CA-027.5 | |
| `PUT /flows/{id}/active-version` | Ativar uma versão, só em desenvolvimento. Em produção a ativação vem da promoção | `ide.use` | RF-027 | ✔ |
| `GET, POST /step-types`; `GET /step-types/{id}` | Tipos de etapa (leitura: `definition.read`) | `ide.use` | RF-004 | ✔ |
| `GET, POST /step-types/{id}/versions`; `GET /step-type-versions/{id}` | Publicar e ler versões de um tipo, com arquivos (`application/zip`) | `ide.use`; `definition.read` | RF-004, CA-024.2 | ✔ |
| `GET /step-type-versions/{id}/files`, `/files/{path}` | Arquivos de uma versão | `definition.read` | RF-025 | ✔ |
| `POST /step-types/validate` | Validar um manifesto e as dependências contra o catálogo | `ide.use` | CA-024.2 | ✔ |
| `GET /catalog/entries`; `GET /catalog/entries/{id}`; `GET /catalog/export` | Catálogo, **só leitura**; a exportação serve ao SDK local | `catalog.read` | RF-024 | ✔ |

O catálogo não tem rota de escrita. `POST`, `PUT`, `PATCH` e `DELETE` sob `/catalog` respondem 405 com `catalog.local_only` e são auditados (CA-024.1).

A publicação de um tipo de etapa (DEC-129 provisória) recebe um ZIP com `manifest.json` na raiz e os arquivos da versão, até 128 MB, só em ambiente de desenvolvimento (CA-005.4). Manifesto fora do esquema `step-type/v1` é 422 `step_type.invalid`; dependência fora do catálogo, 422 `catalog.dependency_missing` com a lista das faltantes em `errors` (CA-024.2); nome já usado no ambiente, 409 `resource.name_taken`; a mesma versão com outro conteúdo, 409 `step_type.version_exists`. A mesma versão com o mesmo conteúdo devolve a existente.

### 4.4 Execuções

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /runs` | Histórico e fila, com todos os filtros. `sort=queue` ordena o despacho | `history.view` | RF-015, CA-015.2, CA-015.3 | ✔ |
| `POST /runs` | Disparar com parâmetros; chave de idempotência | `run.trigger` | RF-008, RF-017, CA-010.1, CA-017.2 | ✔ |
| `GET /runs/{id}` | Uma execução, com posição e motivo da espera | `history.view` | RF-015 | ✔ |
| `POST /runs/{id}/cancel` | Pedir o cancelamento. A fila cancela na hora; uma execução em curso fica `running` com `cancelRequestedAt` | `run.control` | RF-008 | ✔ |
| `POST /runs/{id}/resume` | Retomar uma execução `failed` a partir da etapa que falhou | `run.control` | RF-009, CA-009.6 | ✔ |
| `GET /runs/{id}/step-runs` | Etapas e tentativas; base do diagrama (DEC-44) | `history.view` | RF-015, DEC-59 | ✔ |
| `GET /runs/{id}/result` | Resultado: estado final, mensagem de parada e saídas do fluxo | `data.view` | RF-010 | |
| `GET /step-runs/{id}` | Uma etapa e suas tentativas | `history.view` | RF-015 | ✔ |
| `GET /step-runs/{id}/inputs` | Entradas capturadas da etapa | `data.view` | CA-025.4 | |
| `GET /step-runs/{id}/outputs`; `GET /step-runs/{id}/outputs/{name}/rows` | Saídas; as linhas de uma saída tabular, em páginas | `data.view` | RF-010, CA-010.3 | |
| `GET /attempts/{id}` | Uma tentativa, com os resultados recusados; o erro mascarado (`error`) só com `data.view` (DEC-161) | `history.view` | CA-015.7 | ✔ |
| `GET /attempts/{id}/logs` | Linhas, filtro por nível e busca por texto | `data.view` | RF-015 | ✔ |
| `GET /attempts/{id}/logs/stream` | Acompanhar ao vivo, retomado pela posição | `data.view` | ADR-009 | ✔ |
| `GET /runs/{id}/artifacts`; `GET /artifacts/{id}` | Artefatos; metadados | `data.view` | RF-010, CA-013.3 (DEC-131) | ✔ |
| `GET /artifacts/{id}/content` | Baixar (auditado) | `data.view` | RNF-016 | ✔ |
| `POST /step-executions` | IDE: executar uma etapa isolada, com entradas informadas ou capturadas de uma etapa anterior. Só em desenvolvimento (DEC-132) | `run.trigger` | RF-025, CA-025.3, CA-025.4 | ✔ |

Uma execução de uma instalação de Produção disparada pela IDE responde 403 `run.environment_not_allowed` (CA-026.3). Num fluxo com a política de sobreposição `drop`, um disparo manual ou por API que seria descartado responde 409 `run.dropped_by_overlap_policy`, auditado (CA-008.5).

### 4.5 Agendas

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /schedules`; `GET /schedules/{id}` | Agendas, com a próxima execução | `history.view` | CA-007.2 | ✔ |
| `POST /schedules`; `PUT, DELETE /schedules/{id}` | Criar, alterar, excluir | `schedule.manage` | RF-007 | ✔ |
| `POST /schedules/{id}/pause`, `/resume` | Pausar e reativar | `schedule.manage` | CA-007.6 | ✔ |
| `GET /schedules/{id}/fires` | Disparos, inclusive os perdidos e os pulados | `history.view` | CA-007.5 | ✔ |
| `POST /schedules/preview` | Próximos disparos de uma regra, antes de salvar | `schedule.manage` | CA-007.1 | ✔ |

### 4.6 Segredos e conexões

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /secrets`; `GET /secrets/{id}` | Metadados e uso, **nunca o valor** | `secrets.read` | CA-011.1 | ✔ |
| `POST /secrets` | Criar. O valor é só de escrita | `secrets.write` | RF-011 | ✔ |
| `PUT /secrets/{id}/value` | Substituir o valor; `If-Match`; auditado sem o valor | `secrets.write` | RF-011, CA-011.6 | ✔ |
| `PATCH /secrets/{id}`; `DELETE /secrets/{id}` | Descrição e modo; excluir | `secrets.write` | RF-011 | |
| `PUT /secrets/{id}/flows` | Fluxos autorizados a recebê-lo: a lista inteira, só fluxos do ambiente do segredo, auditada por fluxo | `secrets.write` | CA-011.3 | ✔ |
| `GET, POST /connections`; `GET, PUT, DELETE /connections/{id}` | Conexões: parâmetros não secretos e a referência a um segredo | `secrets.read`; escrita `secrets.write` | RF-011 | |

### 4.7 Estado persistente e agentes

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /state/variables`; `GET, PUT, DELETE /state/variables/{id}` | Variáveis persistentes; a correção é auditada | `state.manage` | RF-028, CA-028.6 | ✔ (M4) |
| `POST /state/variables` | Declarar uma variável global do ambiente, com tipo, valor inicial e fluxos que a gravam (**provisório**, DEC-121, nota abaixo) | `state.manage` | RF-028, CA-028.4 | ✔ (M4) |
| `GET /state/tables`; `GET /state/tables/{id}/rows`; `DELETE /state/tables/{id}/rows` | Tabelas persistentes (P1) | `state.manage` | RF-028 | |
| `GET /agents`; `GET /agents/{id}` | Inventário: estado, versão, vagas, etapas atuais, último sinal | `history.view` | RF-012, RF-015 | |
| `POST /agents/{id}/drain`, `/undrain` | Drenagem | `settings.manage` | CA-012.5 | |

**Variáveis persistentes no M4** (RF-028). Regras **provisórias** (DEC-121, DEC provisória, sujeita a revisão), a confirmar pelos mantenedores:

- Toda rota exige `state.manage` no ambiente inteiro da variável. Uma variável de um ambiente onde o chamador não tem papel responde 404; sem a permissão, 403 auditado em `authorization.denied`.
- Os valores aparecem nas respostas: o estado nunca guarda segredos (RF-028). O `ETag` é a revisão do valor (`revision`).
- `PUT` exige `If-Match` (412 `concurrency.stale` com revisão velha, 428 `concurrency.required` sem o cabeçalho), aceita `value` e, só para variável global, `writers`. Valor fora do tipo é 422 `state.value_wrong_type`; acima de 64 KiB na codificação, 422 `state.value_too_large`. A correção é auditada na mesma transação como `state.variable.correct`, com nome, escopo, fluxo e revisões antiga e nova, nunca o valor (CA-028.6).
- `DELETE` volta uma variável de fluxo ao valor padrão do fluxo e remove uma global com os seus gravadores; `If-Match` é opcional. Auditado como `state.variable.clear`.
- `POST /state/variables` declara só variáveis globais (`scope: global`): ambiente, nome (identificador do formato), tipo (sintaxe de tipos do fluxo), valor inicial e `writers`, a lista de fluxos do ambiente que podem gravá-la (CA-028.4). Nome já usado no ambiente é 409 `resource.name_taken`; um gravador que não é fluxo do ambiente, 422 `state.writer_unknown`. Auditado como `state.variable.declare`.

O cadastro de um agente e a emissão ou revogação da credencial dele são comandos locais (seção 1).

### 4.8 Promoção

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET, POST /promotions`; `GET /promotions/{id}` | Pedidos de promoção, com o resultado das validações do RF-027 (DEC-139, provisório) | `definition.read`; `promotion.request` | RF-027 | ✔ |
| `POST /promotions/{id}/approve`, `/reject` | Decidir. A autoaprovação, quando ativa, é permitida, auditada e gera alerta | `promotion.approve` | DEC-27, DEC-53 | ✔ |
| `POST /promotions/{id}/withdraw` | Retirar o pedido | quem pediu | RF-027 | ✔ |
| `POST /flows/{id}/revert` | Reativar a versão anterior numa operação | `promotion.approve` | CA-027.5 | ✔ |
| `POST /flow-versions/{id}/package` | Exportar o pacote assinado (ZIP) | `promotion.request` | ADR-010 | ✔ |
| `POST /promotion-packages` | Importar um pacote (`application/zip`). A importação só deixa a versão disponível | `promotion.import` | ADR-010, CA-027.2 | ✔ |
| `GET /promotion/origins`; `GET /promotion/key` | Origens fixadas e impressão digital da chave desta instalação, **só leitura** | `settings.manage` | ADR-010 | ✔ |

### 4.9 Auditoria, métricas, saúde e eventos

| Método e caminho | Descrição | Perm. | Requisitos | OA |
| --- | --- | --- | --- | --- |
| `GET /audit/events`; `GET /audit/events/export` | Consultar (mais recentes primeiro, por páginas) e exportar em formato estruturado (NDJSON, mais antigos primeiro, com os hashes da cadeia); filtros por ambiente (`none` para os registros da instalação), ação (prefixo terminado em ponto), ator, resultado, alvo e período; a exportação é auditada com o filtro (DEC-135) | `audit.read` | RF-020, DEC-135 | ✔ |
| `GET /metrics` | Métricas em formato aberto | `metrics.read` | RF-015, CA-015.6 | ✔ |
| `GET /health/live` | O core está vivo, sem detalhes | nenhuma (RNF-002, Q-AP.8) | RNF-006 | ✔ |
| `GET /health` | Saúde do core, do banco e dos agentes | `metrics.read` | RNF-006 | ✔ |
| `GET /events` | Avisos em tempo real | `history.view` | ADR-009, CA-015.1, CA-015.4 | ✔ |

## 5. Eventos em tempo real

O canal é o SSE da ADR-009: `GET /events`, com filtros por pasta, fluxo e execução, e `GET /attempts/{id}/logs/stream` para logs. Cada evento é um **aviso**, e a API continua sendo a fonte de verdade. O identificador é `<época>-<sequência>`, e o campo `data` é um JSON de uma linha.

| Evento | Quando | Campos principais |
| --- | --- | --- |
| `run.state` | Uma transição de execução | `id` (execução), `flowId`, `folderId`, `environment`, `from`, `to`, `at`, `version` |
| `step.state` | Uma transição de etapa | `id` (etapa), `runId`, mais os de `run.state` |
| `attempt.state` | Uma transição de tentativa | `id` (tentativa), `runId`, mais os de `run.state` |
| `queue.changed` | A fila mudou. Agrega a mudança de posição de todas as execuções enfileiradas, no máximo uma vez por segundo (proposta da ADR-009) | `environment`, `at` |
| `agent.state` | Uma transição de agente | `id` (agente), `environment`, `from`, `to`, `at`, `version` |
| `reset` | A sequência falhou (reinício do core, *buffer* esgotado, cliente lento) | nenhum. A interface recarrega a tela |
| `session-expired` | A sessão acabou. O fluxo se fecha | nenhum |

- **Estado anterior, novo estado e horário** vão em todo evento de transição, como o CA-023.2 pede.
- Eventos nunca levam saídas, parâmetros, valores de variáveis, mensagens de erro nem nomes de artefatos (D1 do Modelo de dados).
- Cada evento é autorizado pela pasta do fluxo e pelo escopo do token (CA-015.4, CA-017.4). Uma revogação vale em até 5 segundos (ADR-009).
- A interface aplica um aviso só se a `version` for maior que a do cache. O estado vem das rotas de leitura.
- `GET /events` aceita `lastEventId` na consulta, porque o `EventSource` não envia o cabeçalho na primeira conexão.
- Um tipo de evento novo é mudança compatível. Mudar um existente exige `/api/v2`.

## 6. Máquinas de estados

As máquinas de estados são publicadas aqui por referência (CA-023.3): os diagramas e as transições estão na seção 13 do [Modelo de dados](data-model.md). A API devolve o estado em cada recurso e recusa uma ação incompatível com ele (`run.not_cancellable`, `run.not_resumable`). A tabela de transições é a mesma que protege o banco (CA-023.1).

## 7. Como foi verificado

- O `openapi.yaml` passa no linter do Redocly CLI 2.3.0, sem avisos, na configuração recomendada.
- O `openapi-typescript` 7.13.0, a ferramenta que a ADR-008 prevê para o cliente da interface, gera os tipos a partir dele (1 659 linhas), e o resultado compila em modo estrito com o TypeScript 5.9.2. A resposta `text/event-stream` fica tipada como `unknown`, como o PoC-05 já tinha encontrado, e a interface usa o tipo do esquema `EventNotice`.
- **Não verificado:** a especificação contra uma implementação (não há código, CA-017.1), o comportamento de cada rota e os limites de taxa. O mecanismo que compara a especificação com a implementação no CI será escolhido com a primeira implementação, e a divergência deve falhar o build (CA-017.1).

## 8. O que ainda falta especificar

- Os esquemas do OpenAPI das rotas das seções 4.1 a 4.9 que não têm a marca ✔, e os esquemas das listas de tipos de etapa, catálogo, promoção, agentes e auditoria.
- O formato das regras de recorrência das agendas (o esquema da regra do RF-007). O CSRF do M3 está definido em [api-security.md](api-security.md).
- O catálogo de códigos de erro, completo, e de ações de auditoria (`x-audit` no OpenAPI marca as que já existem).

## 9. Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 03/11/2026 (DEC-80).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-AP.1 | Ambiente como parâmetro de consulta (obrigatório só no modo Misto), com identificadores únicos na instalação, em vez de um prefixo de caminho (`/environments/{id}/...`)? | Parâmetro. Menos rotas, e o ambiente do recurso decide a autorização |
| Q-AP.2 | Aprovar as permissões da seção 3.2, que acrescentam linhas à matriz do RF-019? | Sim. São as que as telas dos RF-015, RF-016 e RF-025 já pressupõem, e a aprovação altera o RF-019 num PR de aceite |
| Q-AP.3 | O Desenvolvedor pode cancelar e retomar as próprias execuções **em desenvolvimento**? A matriz só dá isso ao Operador, e o Desenvolvedor pode executar em desenvolvimento | Sim, em desenvolvimento. Sem isso o desenvolvedor não cancela uma execução que ele mesmo disparou na IDE |
| Q-AP.4 | Usuários são da instalação, e papéis são por ambiente: quem cria um usuário e quem concede papéis? | Quem tem o papel Administrador em **algum** ambiente cria usuários. Conceder um papel num ambiente exige ser Administrador **nesse** ambiente (CA-019.2) |
| Q-AP.5 | A CLI entra por `POST /tokens` com usuário, senha e código do segundo fator, e recebe um token de pessoa de validade curta? | Sim, com validade de 12 horas, configurável |
| Q-AP.6 | Contas de serviço não têm papéis: o token carrega uma lista de (permissão, ambiente, fluxo ou pasta), e só as permissões `run.trigger`, `history.view`, `data.view` e `metrics.read` podem ser atribuídas? | Sim. É o que o RF-017 descreve (disparar, consultar estado e ler saídas) e mantém contas de serviço longe de ações administrativas |
| Q-AP.7 | Paginação por cursor, sem total, com no máximo 200 itens? | Sim |
| Q-AP.8 | `GET /health/live` sem autenticação, devolvendo só o estado? O RNF-002 manda recusar todo *endpoint* sem credencial | Sim, como única exceção, para supervisores de serviço e balanceadores. A saúde detalhada exige `metrics.read`. O RNF-002 passou a prever a exceção |
| Q-AP.9 | Quem importa um pacote de promoção pela API: o Aprovador (`promotion.import`)? | Sim. A importação só deixa a versão disponível, e a ativação continua dependendo da aprovação (DEC-27) |
| Q-AP.10 | Durações em milissegundos inteiros e horários em RFC 3339 com `Z`? | Sim |
| Q-AP.11 | Recurso fora das pastas do chamador responde 404, e permissão que falta num recurso visível responde 403? | Sim |
| Q-AP.12 | Proteção contra CSRF por token sincronizado (`X-CSRF-Token`, devolvido por `GET /session`) para as sessões por cookie, e nenhum para tokens `Bearer`? | Sim. O ADR-008 manda proteger contra CSRF e não diz como |

## 10. Rastreabilidade

| Requisito | Onde é atendido |
| --- | --- |
| RF-017, CA-017.1 | Seção 1 e 7; `openapi.yaml`; uma só especificação para interface, CLI e sistemas externos |
| CA-017.2 | `Idempotency-Key` (2.6); `POST /runs` |
| CA-017.3 | Erros em RFC 9457 (2.5) |
| CA-017.4, CA-019.5 | Escopo do token (2.4, Q-AP.6) |
| CA-017.5 | Cabeçalhos `Deprecation` e `Sunset` (2.7) |
| RF-019, CA-019.1 | Seção 3; `x-permission` por operação |
| RF-020 | `x-audit` por operação; recusas agregadas (2.4) |
| RF-023, CA-023.3 | Seção 6 e enumerações do OpenAPI |
| RF-015, CA-015.1 a 15.4 | `GET /runs` (filtros, fila), `GET /events`, seção 5 |
| RF-016, CA-016.1, CA-016.2 | Sem rotas privadas; a API recusa o que a interface esconde |
| RF-011, CA-011.1 | Segredos só de escrita (2.8, 4.6) |
| RF-010, CA-010.1, CA-010.5 | Validação de parâmetros no disparo; `run.data_purged` |
| RF-024, CA-024.1 | Catálogo só de leitura, 405 `catalog.local_only` (4.3) |
| RF-025, CA-025.2 | `POST /flows/validate` |
| RF-026, CA-026.3, CA-026.4 | Ambiente (2.2); `run.environment_not_allowed`; `mode.local_only` |
| RF-027, ADR-010 | Seção 4.8 |
| ADR-009 | Seção 5; `position`; `X-Arp-Background` |
| ADR-011 | `Diagnostic` com mensagens do catálogo da plataforma |
