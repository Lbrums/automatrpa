# Protocolo agente–core, versão 1

**Estado:** Aceito em 05/11/2026 (DEC-88). Os mantenedores aprovaram as recomendações das questões Q-AG.1 a Q-AG.6 (seção 5). É um pré-requisito do M1 (Plano de entregas, seção 6).
**Fontes:** ADR-007, Parte 1 (DEC-56, DEC-62, DEC-69); o protocolo validado na PoC-01, Trilhas B e C (branches `poc/poc-01-track-b` e `poc/poc-01-track-c`); Modelo de dados (`attempts`, `agents`, `agent_credentials`, `step_type_versions`, `logs`); RF-003, RF-004, RF-009, RF-011, RF-012; RNF-011.
**Arquivo legível por máquina:** [`src/AutomatRpa.Protocol/Protos/automatrpa/agent/v1/agent.proto`](../../src/AutomatRpa.Protocol/Protos/automatrpa/agent/v1/agent.proto). O `.proto` é a fonte de verdade das mensagens e dos campos; este texto explica as escolhas e não repete os campos.

## 1. Objetivo

Fixar o contrato que o core e o agente implementam no M1. O contrato é API pública versionada (RNF-011). Dentro da v1 só entram mudanças compatíveis: campos, mensagens e valores de enumeração novos, e nunca o reuso de um número de campo. Uma mudança incompatível vira o pacote `automatrpa.agent.v2`.

O teste `tests/AutomatRpa.Protocol.Tests` garante isso no CI:

- `agent-v1.fields.txt` lista todos os campos, valores e chamadas publicados, com número, nome e tipo;
- o teste falha se algum mudar ou sumir;
- o teste também falha se aparecer um campo novo que ainda não está no arquivo, o que obriga a registrar cada acréscimo no mesmo PR.

## 2. Como as regras da ADR-007 aparecem no contrato

| Regra da ADR-007 | No contrato |
| --- | --- |
| 1. Versão | `Hello.protocol_version` e `agent_version`. Uma versão incompatível recebe `Reject` com `PROTOCOL_VERSION` ou `AGENT_VERSION` (CA-012.2) |
| 2. Sinal de vida e perda | `Heartbeat` e `HeartbeatAck`, que devolve `sent_at_agent_ms`. O tempo de perda vem em `Welcome.lost_after_ms`. O core confirma o `Heartbeat`, e o agente registra o `HeartbeatAck`, assim que os lê, antes das mensagens anteriores ainda em tratamento; a reconciliação do `Heartbeat` segue a ordem do fluxo (DEC-155) |
| 3. Lease | `Welcome.lease_ms`, contada a partir do horário de envio do último sinal de vida confirmado, no relógio monotônico do agente |
| 4. Valores configuráveis | `Welcome` traz os três tempos da instalação, com os padrões da DEC-69 (2 s, 7 s, 10 s) |
| 5. Keepalive | Ping do HTTP/2, configurado no transporte, fora das mensagens |
| 6. Ficha de posse | `AttemptRef.dispatch_seq`, a coluna única `attempts.dispatch_seq` do Modelo de dados. `ResultAck.STALE` registra a recusa (DEC-59) |
| 7. Resultados duráveis | `StepResult.result_id`, guardado na fila local do agente. `ResultAck` responde `ACCEPTED`, `DUPLICATE` ou `STALE` |
| 8. Reconciliação | `in_flight` e `last_dispatch_seq` no `Hello` e em cada `Heartbeat`. `Cancel` com `RECONCILIATION` |
| 9. Recusa de despacho | `DispatchRefused` com o motivo em enumeração |
| 10. Conexão | Fora das mensagens: prazo de conexão do cliente acima de 2 s por endereço |

## 3. O que muda em relação ao protocolo da PoC-01

O protocolo da PoC era descartável (DEC-50). Estas são as diferenças, cada uma com o requisito que a pede:

- **Identidade pelo certificado.** O `Hello` não carrega mais o identificador do agente: o core identifica o agente pelo certificado do TLS mútuo e devolve o identificador e o ambiente no `Welcome` (T-01, RF-012). Na PoC, o agente se declarava.
- **Ficha de posse da instalação.** Na PoC, o número de sequência era da sessão. No produto, ele é a coluna única e crescente `dispatch_seq` do Modelo de dados. Ele continua crescente dentro de cada sessão, que é o que a regra 8 exige.
- **`AttemptStarted`.** A máquina de estados aprovada tem a transição `dispatched → running` "agente iniciou" (DEC-79). Na PoC, essa transição não existia.
- **Logs.** `LogBatch` leva as linhas com o `seq` do Modelo de dados, que é a posição do fluxo de logs da ADR-009, e `LogAck` confirma até onde o core gravou (Q-AG.2).
- **Arquivos do tipo de etapa.** `GetStepTypeFiles` e `GetStepTypeFile` entregam o manifesto e os arquivos de uma versão. O agente recalcula o *hash* antes de usar (CA-024.4, Q-AG.3).
- **Credenciais.** `Dispatch.credentials` leva só as credenciais que a etapa declara e que o fluxo pode usar (RF-011, CA-004.7, Q-AG.4).
- **Prazos da tentativa.** O `Dispatch` traz o tempo limite (RF-003), o tempo sem sinal de vida da etapa (CA-004.5) e o prazo entre o pedido de cancelamento e o encerramento à força (CA-004.4).
- **Caminhos permitidos.** `Dispatch.allowed_paths` (campo 14, compatível) traz as pastas fora do diretório da tentativa que o valor de configuração `files_allowed_paths` do ambiente permite às etapas padrão de arquivos; o agente as repassa no contexto do `start` (RF-014, CA-014.4, DEC-130, provisória).
- **Navegadores e evidência.** Um navegador do catálogo (`kind` `browser` nas dependências) chega pelo mesmo `GetStepTypeLibraries`/`GetCatalogFile` das bibliotecas; o agente o expande numa pasta só de leitura e o nomeia no contexto do `start`. Uma falha `transient` ou `permanent` leva no `StepResult` os arquivos guardados pela etapa (`artifacts_json` e arquivos, como no sucesso), que o core registra como evidência da tentativa sem mudar a categoria (RF-013, CA-013.3, DEC-131, provisória).
- **Enumerações.** Categorias de falha (RF-003), motivos de recusa, de rejeição e de cancelamento.
- **Sem a interface de controle da PoC.** O `PocAdmin` servia só ao experimento. O produto dispara execuções pela API pública (RF-017) e administra pelo canal local (ADR-013).

## 4. Regras do contrato

- **Ordem na sessão.** A primeira mensagem do agente é o `Hello`. A primeira do core é `Welcome` ou `Reject`. Qualquer outra ordem encerra a sessão com `BAD_MESSAGE`.
- **Uma sessão por agente.** Uma sessão nova do mesmo agente substitui a antiga, que recebe `Reject` com `SUPERSEDED` (Q-AG.5).
- **Despacho não entregue.** No `Hello`, uma tentativa viva com `dispatch_seq` acima do `last_dispatch_seq` do agente volta como recusada, sem consumir tentativa, com a causa `dispatch_undelivered` (regra 8, DEC-91).
- **Credencial vencida.** Uma credencial de agente vencida recebe o mesmo `Reject` de uma revogada, `CREDENTIAL_REVOKED` (DEC-92).
- **Ordem de uma tentativa:** `Dispatch` → `AttemptStarted` (ou `DispatchRefused`, se o processo não iniciou) → `LogBatch` → `StepResult`. O core aceita logs só de tentativas que ele despachou para aquele agente.
- **JSON dentro das mensagens.** Entradas, saídas, campos de log e detalhes de erro são JSON em texto, na codificação do contrato de etapa (ADR-007, Parte 2), e o core os valida contra o manifesto (CA-004.6). Tudo o que vem do agente é tratado como não confiável (T-09) e passa por limite de tamanho.
- **Arquivos da tentativa (RF-010, CA-010.3).** Antes de enviar um resultado de sucesso, o agente envia cada arquivo que ele nomeia por `PutAttemptFile`, uma chamada por arquivo, iniciada pelo agente (AP-03, como as chamadas de Q-AG.3). O primeiro pedaço traz a tentativa, o caminho relativo, o tamanho e o SHA-256; os seguintes, só o deslocamento e os dados, sem lacunas, até 256 KiB cada. O core identifica o agente pelo certificado e aceita o arquivo só para a tentativa atual desse agente (regra 6); senão responde `STALE`. Ele grava num arquivo temporário do diretório da execução e confere o tamanho e o *hash* antes de substituir uma cópia anterior do mesmo caminho. Um caminho fora da regra do contrato de etapa, um tamanho ou *hash* diferente recebe `INVALID_ARGUMENT`; um arquivo acima de `Limits.max_attempt_file_bytes`, ou a soma da tentativa acima de `max_attempt_files_bytes` (1 GiB cada por padrão, configuráveis), recebe `RESOURCE_EXHAUSTED`. O `StepResult` lista os arquivos enviados (`files`), os artefatos guardados (`artifacts_json`) e as saídas movidas para arquivo por passarem do limite em linha (`spilled_outputs`). O agente guarda os arquivos na fila durável com o resultado e, se a rede cai, envia os dois de novo na sessão seguinte, sem segurar o laço de leitura da sessão. Uma recusa definitiva do core transforma o resultado em falha (permanente para o limite, `internal` para as demais), para a tentativa não ficar presa. O contrato de etapa, seção 2.1, diz o que o core faz com os arquivos.
- **Segredos.** O agente nunca grava credenciais em disco nem em log. Ele as entrega à etapa só pela entrada padrão, mascara os valores na saída da tentativa e apaga tudo da memória no fim (RF-011, RNF-003). O core registra cada entrega na auditoria, sem o valor (CA-011.6).

- **Auditoria do canal local do agente (DEC-97, ADR-013 item 9).** Cada chamada do canal de administração local do agente (troca de senha de vaga, diagnóstico) gera um `AdminAudit`: quem chamou (o usuário do sistema operacional lido do pipe, nunca de um campo da chamada), a ação, a vaga, o resultado e o código. Nunca leva o conteúdo da chamada, e portanto nunca uma senha. O agente grava o registro numa caixa de saída durável na pasta de estado antes de enviá-lo, reenvia os pendentes em cada sessão nova e só o apaga com o `AdminAuditAck`. O core grava o registro uma vez por `record_id` (`actor_kind` `os_user`, `source` `agent`, o agente no detalhe) e confirma. Um registro malformado encerra a sessão com `BAD_MESSAGE`.
- **Conexões bloqueadas (DEC-143, CA-029.1).** Cada conexão de saída que a regra das vagas bloqueou e que o agente liga a uma tentativa (pelos processos do Job e pela hora) gera um `ConnectionBlocked`: a tentativa (`AttemptRef`), a hora, o destino (endereço IP), a porta, o protocolo, o nome do arquivo da aplicação e o processo. Só o primeiro bloqueio de cada destino por tentativa, até 20. Como no `AdminAudit`, o registro passa pela caixa de saída durável e sai dela com o `ConnectionBlockedAck`. O core o trata como dado não confiável, grava `network.connection_blocked` uma vez por `record_id` e confirma; um registro de tentativa que não foi despachada a esse agente é confirmado e não gravado; um registro malformado encerra a sessão com `BAD_MESSAGE`.

### 4.1 Hash do conteúdo do tipo de etapa (DEC-108 provisória)

`StepTypeRef.content_hash`, `StepTypeFiles.content_hash` e `step_type_versions.content_hash`
usam o mesmo algoritmo de `StepTypeContent.Hash` (CA-024.4). Não há mudança de campos do protocolo.
O agente confere o manifesto, a lista e os bytes dos arquivos antes de executar.

O texto a resumir é UTF-8 sem BOM, sem normalização do JSON do manifesto, com LF (`0x0a`) ao fim
**de toda linha**, inclusive a última:

```text
automatrpa-step-type-content-v1
manifest<TAB><sha256 dos bytes UTF-8 do manifesto>
<caminho><TAB><sha256 do arquivo><TAB><tamanho decimal em bytes>
```

`<TAB>` representa um único byte `0x09`, não os caracteres da legenda. Há uma linha por arquivo,
ordenada pelo caminho com comparação ordinal, sensível a maiúsculas. Os hashes internos são 64
algarismos hexadecimais minúsculos, sem prefixo. O tamanho é decimal invariante, sem separador.
O resultado é `sha256:` seguido do SHA-256 desse texto em hexadecimal minúsculo. A versão textual
permite introduzir outro formato explicitamente no futuro. Os caminhos obedecem à DEC-109 provisória;
o catálogo recusa duplicatas sem distinguir maiúsculas antes do cálculo.

### 4.2 Arquivos do catálogo de uma versão (DEC-129 provisória)

Duas chamadas compatíveis, acrescentadas no M6, levam ao agente o que uma versão de tipo de etapa
usa do catálogo homologado (RF-024): `GetStepTypeLibraries(StepTypeRef)` devolve a lista
`CatalogFileEntry` (tipo `library` ou `python`, nome, versão, SHA-256 e tamanho), com o fechamento
das dependências (CA-024.7) e o interpretador catalogado primeiro; `GetCatalogFile` entrega um
arquivo da lista, pelo hash, em `FileChunk`. O core só responde por versões do ambiente do agente
do certificado e confere os bytes guardados antes de enviá-los (`DATA_LOSS` quando não batem).
Um core sem catálogo responde `UNIMPLEMENTED`, e o agente segue com o interpretador que recebeu.

O agente guarda a lista com a versão e, antes de usá-la, confere tamanho e hash de cada arquivo no
próprio disco (CA-024.4); monta um ambiente só de leitura por conjunto de bibliotecas e roda a
etapa Python com `-I -S` e um script de partida que acrescenta esse ambiente ao `sys.path` depois da
biblioteca padrão (CA-024.3).

### Cadastro e renovação da credencial (DEC-94)

O agente se identifica pelo certificado do TLS mútuo (T-01). A credencial nasce e se renova assim:

1. **Código de cadastro.** No servidor do core, um administrador gera pela CLI local (ADR-013) um código de uso único, com validade (24 h por padrão, configurável), para um ambiente. O texto que ele copia para o servidor do agente leva o código e a impressão digital (SHA-256) da chave pública do certificado TLS do core. O core guarda só o *hash* do código (`agent_enrollments`). O comando é `automatrpa agent enrollment-code --environment <nome>`, e o texto sai sozinho na saída padrão, no formato `<código>@sha256:<hex>` (a impressão digital como em `agent_credentials.fingerprint`); a validade sai na saída de erro.
2. **Chave do agente.** O agente cria a própria chave no seu servidor: uma chave de máquina CNG não exportável, no módulo de plataforma (AP-08). Com ela, ele monta um certificado autoassinado. A chave privada nunca sai do servidor do agente.
3. **`Enroll`.** O agente conecta com esse certificado e confere que o certificado do core tem a impressão digital fixada no código. Só a chamada `Enroll` aceita um certificado de cliente ainda desconhecido. O core confere o código: existe, não foi usado e está na validade. Então ele cria o agente no ambiente do código, grava a impressão digital da chave do agente (`agent_credentials`) e marca o código como usado, tudo numa transação, com o registro de auditoria. Um código inválido, usado ou vencido recebe a mesma recusa, sem dizer qual dos três, e a tentativa é auditada.
4. **Validade.** A credencial vale 90 dias, configurável por instalação. Vencida, ela é tratada como revogada (DEC-92).
5. **`RenewCredential`.** Quando falta um terço da validade, o agente cria uma chave nova e chama `RenewCredential` numa conexão autenticada com a credencial atual. Ele envia o certificado autoassinado da chave nova e uma assinatura dessa chave sobre o identificador do agente e a impressão digital da credencial atual, que é a prova de posse. O core grava a credencial nova, com nova validade. A antiga é revogada na primeira vez em que o agente conecta com a nova. Uma renovação que falha é tentada de novo na sessão seguinte, até o vencimento.

   No servidor do agente, `automatrpa-agent run` mantém a conexão e faz essa renovação sozinho. Ele confere se a renovação está no prazo ao iniciar, a cada sessão nova e a cada hora, porque uma sessão pode durar mais que a janela. Quando renova, reabre a sessão com a chave nova e apaga a antiga assim que o core a aceita.

6. **Revogação.** Pela CLI local (`automatrpa agent revoke <id do agente>`). Vale na hora: a sessão aberta do agente termina com `Reject` `CREDENTIAL_REVOKED`, e nenhuma etapa nova é despachada para ele (CA-012.1).

## 5. Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 05/11/2026 (DEC-88).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-AG.1 | Limites de tamanho, que a ADR-007 deixou pendentes ("limites de tamanho de mensagem") | Mensagem até 4 MiB, o padrão do gRPC. Saídas em linha até 1 MiB, o mesmo corpo máximo da API; acima disso, a saída vira artefato (RF-004, CA-010.3). Linha de log até 16 KiB, cortada e marcada (`truncated`). Até 500 linhas por lote. Todos configuráveis por instalação e enviados no `Welcome` |
| Q-AG.2 | Os logs precisam sobreviver à queda do agente, como os resultados? | Não. O agente guarda as linhas em memória até o `LogAck`, com limite por tentativa. Se o limite estourar, ele descarta as mais antigas e grava uma linha própria (`AGENT`) com a contagem. Os resultados continuam duráveis (regra 7), e logs são diagnóstico |
| Q-AG.3 | Os arquivos dos tipos de etapa chegam pelo próprio canal do agente? | Sim, pelas duas chamadas acima, sempre iniciadas pelo agente (AP-03). O catálogo de bibliotecas Python (RF-024) tem formato próprio de distribuição, a definir antes do M6 (Plano de entregas, seção 6) |
| Q-AG.4 | Credenciais no próprio `Dispatch`, ou o agente as pede ao core depois (a Arquitetura v0, passo 5, diz "solicita")? | No `Dispatch`. O core já sabe o que a etapa declara e o que o fluxo pode usar, e decide numa só transação, que também registra a auditoria. Um pedido separado acrescenta uma ida e volta e um estado intermediário. O passo 5 da Arquitetura v0 passa a dizer "recebe" |
| Q-AG.5 | Segunda sessão do mesmo agente: recusar a nova ou substituir a antiga? | Substituir a antiga. Depois de uma queda de rede, o core pode ainda achar que a conexão antiga está viva até a perda (10 s), e recusar a nova atrasaria a reconexão. A reconciliação do `Hello` (regra 8) cobre as tentativas da sessão antiga |
| Q-AG.6 | Os pacotes `Google.Protobuf` 3.36.2 (BSD-3-Clause) e `Grpc.Tools` 2.84.0 (Apache-2.0), as versões validadas na PoC-01, entram como dependências do produto? | Sim. Já estão na decisão da ADR-007. Os pacotes do servidor e do cliente gRPC entram com o primeiro código da sessão, no M1 |

## 6. Rastreabilidade

| Requisito | Onde |
| --- | --- |
| RF-012, CA-012.1, CA-012.2 | `Hello`, `Welcome`, `Reject` (identidade pelo certificado, versão, credencial revogada) |
| RF-012, T-01, DEC-94 | `Enroll`, `RenewCredential` |
| RF-009, CA-009.4, CA-009.5, AP-05 | `AttemptRef.dispatch_seq`, `StepResult.result_id`, `ResultAck`, reconciliação |
| RF-004, CA-004.4, CA-004.5, CA-004.6 | Prazos do `Dispatch`; saídas em JSON validadas contra o manifesto |
| RF-011, CA-004.7, CA-011.6 | `Dispatch.credentials` |
| RF-003 | `FailureCategory` |
| RF-015, ADR-009 | `LogBatch.seq` |
| CA-024.4 | `StepTypeFiles`, `FileChunk.sha256` |
| RF-010, CA-010.3, CA-004.6 | `PutAttemptFile`, `AttemptFileChunk`, `StepResult.files`, `artifacts_json`, `spilled_outputs`, `Limits.max_attempt_file_bytes` |
| RNF-011 | Pacote `v1`, `agent-v1.fields.txt` e os testes de compatibilidade |
