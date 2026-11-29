# Guia de operação

Situação: M8 (RNF-018, RNF-017; versão em pt-BR do [`operation.md`](../guides/operation.md), DEC-157). Este guia
trata da operação diária de uma instalação. Páginas relacionadas:

- Instalação: [`instalacao.md`](instalacao.md) e [`seguranca-da-instalacao.md`](seguranca-da-instalacao.md).
- Backup e restauração: [`backup-restauracao.md`](backup-restauracao.md).
- Arquivos de release: [`release.md`](release.md).

Os comandos `automatrpa` sem `login` rodam no servidor do core ou do agente, num terminal elevado, pelo canal
de administração local (ADR-013). Toda chamada nesse canal é auditada com o usuário do Windows.

## 1. Execuções e fila (RF-008, RF-009, RF-015)

A tela **Execuções** mostra a fila e o histórico, com filtros por fluxo, pasta, estado, origem, período e
ambiente. Ela se atualiza em segundos (ADR-009).

- O detalhe de uma execução mostra as execuções de passo, as tentativas, os logs, as saídas e os artefatos.
  Logs e saídas vêm do código dos passos e são exibidos como texto.
- Um operador pode cancelar uma execução na fila ou em andamento e retomar uma execução que falhou, quando o
  fluxo permite, pela API (`POST /runs/{runId}/cancel` e `/resume`).
- Um passo que perde o seu agente volta para a fila pelas regras do protocolo (lease de 7 s, perda em 10 s).
  Um resultado só é aceito da tentativa que é dona do passo (AP-05).

Pela CLI, depois de `automatrpa login`:

- `automatrpa run list --state running,queued`
- `automatrpa run show <id da execução>`

## 2. Agendas e calendários úteis (RF-007, RF-022)

- A tela **Agendas** cria agendas com um fuso horário nomeado e mostra os próximos disparos antes de salvar.
- A tela **Calendários** mantém os feriados, que podem ser importados de um arquivo CSV.
- A política de sobreposição da agenda decide o que acontece quando a execução anterior ainda não terminou.

## 3. Notificações (RF-015)

- O administrador configura o servidor SMTP (somente com TLS) da instalação.
- Cada fluxo tem uma lista de pessoas que recebem e-mail em caso de falha (as **Notificações** do fluxo).
- A mensagem traz o fluxo, a execução, o passo e um link para a execução, nunca as saídas (CA-015.5).

## 4. Saúde e métricas (RF-016, RNF-006)

- A tela **Saúde** mostra os agentes de cada ambiente, a fila e as métricas (`GET /health`, `GET /metrics`).
- `GET /health/live` responde sem credencial, para um balanceador de carga ou um monitor.
- Os logs do core e do agente são estruturados, com os ids de execução, passo e tentativa. Informe o
  `X-Correlation-Id` de uma resposta da API ao relatar um problema.

## 5. Agentes e slots (RF-012, RF-029)

| Tarefa | Comando |
| --- | --- |
| Registrar um novo agente | No servidor do core, `automatrpa agent enrollment-code --environment <nome>`. No servidor do agente, `automatrpa agent enroll --core <https://host:porta> --name <nome>`, com o código na entrada padrão |
| Remover um agente | `automatrpa agent revoke <id do agente>` (servidor do core) |
| Ver os slots | `automatrpa slot status` (servidor do agente) |
| Trocar a senha de um slot | `automatrpa slot rotate-password <slot>` (servidor do agente) |
| Ver ou aplicar a regra de rede | `automatrpa slot firewall show`, e depois `apply` quando os destinos permitidos do ambiente mudarem, ou quando os seus endereços mudarem |
| Drenar antes de uma manutenção | `automatrpa agent drain start --wait-min 60`, `status` e `stop` |

## 6. Catálogo de bibliotecas (RF-024)

No servidor do core:

- `automatrpa catalog list`;
- `automatrpa catalog add <arquivo.whl>...` ou `add --index <url> <nome>==<versão>...`, que adiciona a
  biblioteca com todas as dependências de que ela precisa;
- `add-interpreter` e `add-browser`;
- `remove`;
- `vulnerabilities import <arquivo de avisos>`.

Cada item do catálogo lista as suas vulnerabilidades conhecidas, importadas dos arquivos de avisos.

## 7. Tarefas de segurança (RF-011, RF-018, RF-020)

| Tarefa | Comando ou tela |
| --- | --- |
| Trocar a chave mestra do cofre | `automatrpa vault rotate-master-key`, sem parada (ADR-012) |
| Substituir o certificado TLS | `automatrpa tls set-certificate --tls-pfx <arquivo>` |
| Definir a retenção da auditoria | `automatrpa audit retention --days <30 ou mais>` ou `--keep-all` (o padrão) |
| Exportar a trilha de auditoria | `GET /audit/events/export` (NDJSON com a cadeia de hashes), com `audit.read` |
| Diretório (Active Directory por LDAPS) | `automatrpa directory set`, `show` e `clear` |
| Promoção entre instalações | `automatrpa promotion key create`, `key export` e `origin add` / `list` / `remove-key` (ADR-010) |
| Autoaprovação no modo misto | `automatrpa promotion self-approval --refuse` (recomendado) ou `--allow` |

## 8. Capacidade, disco e limites (RNF-014, RF-010, RF-017)

- O limite global padrão é de 1,25 execução por vCPU, até 20 (DEC-70). `automatrpa install core --run-limit <n>`
  define outro limite (DEC-151). O [teste de carga](../quality/load-test.md) traz as medições.
- Cada execução tem uma cota de disco, e cada agente também. A API limita as requisições por identidade
  (DEC-147).
- Veja "Limites de requisição e cotas de disco" em [`seguranca-da-instalacao.md`](seguranca-da-instalacao.md).

## 9. Backup, atualização e recuperação (RF-018, RNF-010, RNF-015)

- Faça o backup com `automatrpa backup create --out <novo arquivo>` com o core em funcionamento. Guarde o
  arquivo e a chave de recuperação em lugares separados.
- Atualize com `automatrpa update core` (que faz um backup antes) e `automatrpa update agent` (que drena
  antes), como diz a seção 5 de [`instalacao.md`](instalacao.md), incluindo o retorno à versão anterior.
- `automatrpa maintenance on` reinicia o serviço do core em modo de manutenção, e `off` o reinicia em operação
  normal (DEC-159).
- Restaure num servidor limpo com o core em modo de manutenção, como diz
  [`backup-restauracao.md`](backup-restauracao.md).
