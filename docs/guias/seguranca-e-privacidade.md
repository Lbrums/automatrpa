# Guia de segurança e privacidade (LGPD)

Situação: M8 (RNF-016, RNF-018, RNF-017; versão em pt-BR do [`security-privacy.md`](../guides/security-privacy.md),
DEC-157). Este guia é para quem responde pelos dados pessoais da instalação, por exemplo o encarregado pelo
tratamento de dados pessoais (DPO). Ele diz o que o AutomatRPA guarda, por quanto tempo e como é eliminado. A
base legal e as finalidades de cada automação são decisão da organização, não do produto.

Regras que este guia resume:

- Especificação: RF-010, RF-011, RF-015, RF-019, RF-020, RNF-002, RNF-003, RNF-016.
- Decisões: DEC-123 (retenção), DEC-135 (auditoria) e DEC-156 (correção, bloqueio e eliminação de pessoas).
- Modelo de ameaças T-01 a T-15, em [`architecture-v0.md`](../architecture/architecture-v0.md).

## 1. O que a plataforma guarda

| Dado | Onde | Dado pessoal | Guardado por |
| --- | --- | --- | --- |
| Pessoas: nome de usuário, nome de exibição, e-mail, papéis, último login | `platform.db` | sim | até a conta ser eliminada (seção 5) |
| Senhas (contas locais) | `platform.db`, como hash com sal | sim (credencial) | até serem trocadas |
| Segredos do segundo fator | `vault.db`, cifrados (ADR-012) | sim (credencial) | até ele ser desligado |
| Segredos e conexões das automações | `vault.db`, cifrados | talvez (credenciais de terceiros) | até serem substituídos; as versões antigas são apagadas |
| Dados das execuções: entradas, saídas, tabelas, artefatos, logs | o armazenamento da execução (`runs/<id>`) | o que a automação tratar | retenção dos dados (padrão de 30 dias) |
| Detalhe das execuções: execuções de passo e tentativas | o armazenamento da execução | pouco | retenção do detalhe (padrão de 90 dias) |
| Resumo das execuções: fluxo, estado, horários | `platform.db` | pouco | retenção do resumo (padrão de 365 dias) |
| Trilha de auditoria: quem, o quê, quando e o endereço do cliente | `platform.db`, somente acréscimo, com cadeia de hashes | sim (identidade e endereço) | a retenção da auditoria, de pelo menos 30 dias; o padrão guarda tudo |

As retenções de dados, de detalhe e de resumo de um ambiente são definidas nas suas configurações
(`PUT /settings/{key}`, de 1 a 36 500 dias). A retenção da auditoria é definida somente pela CLI local:
`automatrpa audit retention --days <n>`.

## 2. Eliminação

- Quando um prazo termina, o core elimina aquele nível de cada execução terminada. O diretório da execução é
  apagado antes de a plataforma registrar a eliminação. Cada eliminação é auditada com o ator `system`.
- Depois da eliminação, as saídas, os logs e os artefatos não podem ser recuperados: a interface e a API
  respondem `410 run.data_purged`, e nada fica no disco (CA-010.5).
- Uma execução que não terminou nunca é eliminada.
- O `vault.db` roda com o `secure_delete` do SQLite. Substituir um segredo apaga as suas versões antigas na
  mesma transação.
- A eliminação da auditoria guarda somente o último hash, para que a cadeia possa ser verificada depois dela.
- **Backups** (`automatrpa backup create`) contêm todos os bancos e armazenamentos de execução como estavam.
  Um backup guarda dados cuja retenção já terminou na instalação. Defina a retenção dos próprios backups de
  acordo, e apague os arquivos de backup antigos.

## 3. Minimização e mascaramento

- Um valor secreto nunca é devolvido por nenhuma interface. Ele nunca aparece em logs, respostas ou na trilha
  de auditoria, e nunca é passado como argumento ou variável de ambiente (RF-011, RNF-003). Os testes
  procuram na trilha de auditoria os segredos que usam (CA-020.3).
- O agente substitui cada valor secreto por `***` nos logs, saídas, estado e mensagens de erro de uma
  tentativa.
- Um aviso de falha por e-mail traz o fluxo, a execução, o passo e um link, nunca as saídas (CA-015.5).
- A trilha de auditoria registra quem fez o quê em qual recurso, nunca o conteúdo.
- Cada download de artefato é auditado (`artifact.download`).

## 4. Acesso

- Toda rota da API autentica e autoriza por recurso. Um recurso fora do seu alcance responde 404 (RF-019).
- Os papéis são concedidos por ambiente e por pasta. Somente quem pode ver a pasta de um fluxo vê as suas
  execuções e os seus dados.
- Todo acesso recusado é auditado.
- Um auditor lê a trilha (`GET /audit/events`) e a exporta (`GET /audit/events/export`). Cada exportação é
  ela própria auditada.

## 5. Solicitações dos titulares

O produto não tem um fluxo de trabalho para as solicitações dos titulares. Com as ferramentas acima, o
controlador pode fazer o seguinte:

- **Acesso:** exportar os registros de auditoria da pessoa e ler a sua conta (`GET /users/{userId}`).
- **Dados das execuções:** encurtar a retenção dos dados do ambiente cujas execuções trataram os dados da
  pessoa. Não há rota que elimine uma execução antes de a sua retenção terminar.
- **Correção:** um Administrador altera o nome de exibição e o e-mail da pessoa com `PATCH /users/{userId}`
  (`displayName`, `email`; `null` remove o endereço). A auditoria nomeia os campos alterados, não os seus
  valores (DEC-156).
- **Bloqueio:** `PATCH /users/{userId}` com `"status": "disabled"` encerra na hora as sessões e os tokens
  pessoais da pessoa e recusa todo login posterior; `"active"` a deixa entrar de novo com os mesmos papéis.
- **Eliminação:** `DELETE /users/{userId}` apaga os dados da conta da pessoa: nome de usuário, nome de exibição,
  e-mail, hash da senha, SID do diretório, segundo fator, sessões, tokens, concessões de papéis, grupos do
  diretório e regras de notificação. A conta fica como um `erased-<id>` anônimo e desativado ("Erased user"),
  porque as execuções e a trilha de auditoria se referem a ela. Uma pessoa do diretório que entrar de novo
  vira um usuário novo.
- **Registros de auditoria** são guardados para a prestação de contas e não são editados: os escritos antes de
  uma eliminação mantêm os nomes que registraram até a retenção da auditoria removê-los
  (`automatrpa audit retention`).

Ninguém desativa ou elimina a própria conta, e o último Administrador de um ambiente nunca é desativado nem
eliminado. Quem chama precisa do papel de Administrador em todo ambiente onde a pessoa tem um papel.

## 6. Segurança em resumo

- TLS 1.2 ou superior em toda conexão: navegador, API, agentes, SMTP e LDAPS (RNF-002).
- Os agentes se conectam ao core por TLS mútuo, e um certificado identifica cada agente (ADR-007).
- O código dos passos não é confiável:
  - ele roda isolado, numa conta de slot em integridade Low com um Job Object (ADR-006);
  - o firewall só o deixa alcançar os destinos permitidos do ambiente (RF-029);
  - as suas saídas são validadas, limitadas em tamanho e exibidas como texto (T-09).
- A chave mestra do cofre é protegida por uma chave de máquina não exportável. A chave de recuperação é
  guardada fora do servidor (ADR-012).
- Os pacotes de promoção entre instalações são assinados, e as importações são verificadas (ADR-010).
- Não exponha o core, os agentes nem o canal de administração à internet. A instalação é para uma rede
  interna (DEC-12).
