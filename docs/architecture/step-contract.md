# Contrato de etapa: manifesto, valores tipados e mensagens

**Estado:** Aceito em 05/11/2026 (DEC-89). Os mantenedores aprovaram as recomendações das questões Q-ST.1 a Q-ST.7 (seção 6). É um pré-requisito do M1 (Plano de entregas, seção 6: "manifesto do tipo de etapa e esquema das saídas tipadas").
**Fontes:** RF-004 (manifesto, tipos mínimos, mensagens), RF-003 (categorias de falha), RF-010, RF-011, RF-024; ADR-005 (nomes de tipo e identificadores do formato do fluxo, versão exata do tipo de etapa); ADR-007, Parte 2 (DEC-69); ADR-011 (vocabulário dos esquemas); Modelo de dados (`step_type_versions`, `secrets.type`, `step_outputs`, `output_tables`, `artifacts`).
**Arquivos legíveis por máquina**, no draft 2020-12 e só com o vocabulário da ADR-011:

| Esquema | `$id` | Conteúdo |
| --- | --- | --- |
| [`schemas/values/v1.schema.json`](../../schemas/values/v1.schema.json) | `urn:automatrpa:schema:values:v1` | Nomes de tipo e codificação dos valores tipados |
| [`schemas/step-type/v1.schema.json`](../../schemas/step-type/v1.schema.json) | `urn:automatrpa:schema:step-type:v1` | Manifesto de uma versão de tipo de etapa |
| [`schemas/step-protocol/v1.schema.json`](../../schemas/step-protocol/v1.schema.json) | `urn:automatrpa:schema:step-protocol:v1` | Mensagens entre o agente e a etapa |

Exemplos válidos e inválidos ficam em [`schemas/examples/`](../../schemas/examples/). Os esquemas são a fonte de verdade dos campos; este texto explica as escolhas.

## 1. Manifesto do tipo de etapa

O manifesto tem tudo o que o RF-004 exige:

- nome, versão e descrição;
- entradas e saídas com tipos;
- credenciais exigidas;
- ambiente de execução;
- dependências;
- se a etapa é idempotente;
- capacidades exigidas do agente.

Ele também traz a versão do contrato de etapa e o ponto de entrada. É o JSON guardado em `step_type_versions.manifest` (DEC-79).

- **Nome e versão.** O nome tem pontos (`http.request`), porque o fluxo usa `uses: tipo@versão` (ADR-005). A versão é semântica exata, sem faixas.
- **Ambiente.** `runtime.language` é `python`, para as etapas do SDK (DEC-13), ou `executable`, para uma etapa sem SDK em outra linguagem (CA-004.2). A versão do Python precisa estar no catálogo (RF-024).
- **Ponto de entrada.** É um caminho relativo dentro dos arquivos do tipo de etapa, nunca uma linha de comando. Assim, nada do manifesto passa por um interpretador de comandos (Q-ST.4).
- **Dependências.** Bibliotecas do catálogo com versão exata (DEC-23), conferidas na publicação (CA-024.2). No agente, a etapa vê só a biblioteca padrão, a pasta do próprio arquivo de entrada e as bibliotecas da versão, nessa ordem e em pastas que não pode escrever (DEC-129 provisória, CA-024.3, DEC-160). O SDK não é instalado no agente: a etapa o leva entre os próprios arquivos (DEC-160).
- **Idempotência.** Sem o campo, a etapa não é idempotente (DEC-22).
- **Entradas e saídas.** Os nomes seguem a regra de identificador do fluxo (ADR-005). Os tipos são os do RF-004, com os nomes do formato do fluxo: `string`, `int`, `decimal`, `bool`, `datetime`, `object`, `table`, `artifact` e `list<...>` de qualquer um deles. Uma saída `table` declara as colunas, com nomes e tipos escalares. Com isso o core confere as linhas (CA-004.6) e cria a tabela da saída no `run.db`, com nome gerado (Modelo de dados, seção 7).
- **Credenciais.** Cada uma declara os tipos de segredo que aceita, que são os valores de `secrets.type` do Modelo de dados. O fluxo liga cada credencial a um nome do cofre (ADR-005), e a etapa só recebe as que declarou (CA-004.7).

O esquema confere a estrutura. As regras semânticas ficam com o validador da plataforma (ADR-005, ADR-011):

- o padrão de cada entrada precisa ter o tipo dela;
- as bibliotecas precisam existir no catálogo;
- uma saída de tabela precisa ter colunas.

## 2. Codificação dos valores tipados

A mesma codificação vale para as entradas da etapa, as saídas, os padrões do manifesto, os parâmetros do fluxo e o `inputs_json` e o `outputs_json` do protocolo entre agente e core (Q-ST.1).

| Tipo | Em JSON | Por quê |
| --- | --- | --- |
| `string` | texto | — |
| `int` | número inteiro de 64 bits | — |
| `decimal` | **texto** (`"1000.00"`), mantendo a escala | O Modelo de dados manda nunca usar ponto flutuante para decimais |
| `bool` | `true` ou `false` | — |
| `datetime` | texto RFC 3339 com deslocamento explícito ou `Z`. Opcionalmente, seguido do fuso IANA entre colchetes, como no RFC 9557: `2026-11-04T09:00:00-03:00[America/Sao_Paulo]` | O instante é inequívoco, e o fuso nomeado viaja junto quando importa (RNF-007, ADR-005) |
| `object` | objeto JSON | — |
| `list<T>` | arranjo de valores de `T` | — |
| `artifact` | `{"path": ..., "name": ..., "media_type": ...}`, com o caminho relativo ao diretório da tentativa. Na entrada, também `artifact_id` | Dados volumosos trafegam como arquivo, nunca dentro da mensagem (RF-004, ADR-007) |
| `table` | `{"path": ..., "row_count": ...}`, com um arquivo de linhas JSON no diretório da tentativa: uma linha por registro, cada uma um arranjo na ordem das colunas | O arquivo nunca entra na mensagem, e o core o carrega no `run.db` (DEC-39) |

Os caminhos são relativos, com barras normais. Cada segmento começa com letra, dígito, sublinhado ou hífen. Assim, nenhum caminho sai do diretório da tentativa nem aponta para arquivo oculto (T-09).

### 2.1 Como os arquivos chegam ao core (RF-010, CA-010.3)

As regras abaixo são da implementação do M4 (issue #114). As escolhas marcadas como proposta aguardam a DEC provisória dos mantenedores.

- **No agente, antes de apagar o diretório da tentativa (CA-012.4).** Depois de um `result` de sucesso, o agente copia cada arquivo que as saídas `table`, `artifact` e `list<artifact>` e os artefatos guardados (`ctx.keep`, campo `artifacts` do `result`) nomeiam. Ele sabe quais saídas são arquivos pelo manifesto da versão do tipo de etapa. Antes de ler, ele confere de novo cada caminho: a regra acima, dentro do diretório da tentativa, nenhum link simbólico ou junção no caminho e um arquivo regular. Um caminho que falha encerra a tentativa como falha permanente, com o caminho na mensagem e nunca o conteúdo.
- **Mascaramento.** As linhas de uma tabela são texto que a etapa escreveu: o agente mascara cada linha como mascara as saídas (CA-011.4). Os outros arquivos seguem como estão.
- **Saídas acima do limite em linha (Q-AG.1).** Quando as saídas em JSON passam de `max_outputs_bytes` (1 MiB), o agente move os maiores valores, um a um, para arquivos JSON (`automatrpa-output-<nome>.json`), até caberem. O valor da saída vira um valor de artefato (`path`, `name`, `media_type` `application/json`), e o nome da saída vai em `StepResult.spilled_outputs`. O autor não faz nada (CA-010.3). O core confere o conteúdo do arquivo contra o tipo declarado e guarda a saída com o tipo `artifact` e o `artifact_id` (proposta: as expressões dos passos seguintes veem o valor de artefato, não o valor original).
- **Fila durável.** Os arquivos ficam na pasta de estado do agente, junto do resultado (`outbox/<id>.files`), até a confirmação do core. Depois de um reinício do agente, a sessão seguinte envia de novo os arquivos e o resultado (ADR-007, regra 7). Um resultado sem os seus arquivos no disco vira falha `internal`.
- **No core.** Cada arquivo chega por `PutAttemptFile` (Protocolo agente–core, seção 4) e espera numa pasta de preparação do diretório da execução (`attempt-files/<tentativa>/`). Ao aceitar um resultado de sucesso, o core confere que cada arquivo de `StepResult.files` está lá com o tamanho e o SHA-256 anunciados. Ele carrega cada tabela no `run.db` como `t_<n>`, com uma coluna gerada (`c_1`, `c_2`…) por coluna do manifesto, conferindo cada linha. Registra cada artefato em `artifacts`, com um identificador derivado da tentativa e do caminho, e move o arquivo para `artifacts/<id>`. Por fim, aponta `step_outputs.table_name` e `artifact_id`. Tudo isso vai para o armazenamento da execução antes de o estado ser confirmado (Modelo de dados, D3). Um resultado reenviado depois de uma queda acha o que já foi gravado. As gravações de estado persistente (RF-028) só valem se os arquivos forem aceitos.
- **Valor de uma saída `table` nas expressões.** É `{"path", "row_count"}`, com o número de linhas que o core carregou.
- **Linhas.** Cada linha é um arranjo JSON com um valor por coluna, no tipo da coluna (`int` inteiro de 64 bits, `bool`, `string`, `decimal` e `datetime` como texto da seção 2). Proposta: `null` é célula vazia em qualquer coluna, porque o SDK escreve `None` assim. O `row_count` anunciado precisa ser igual ao número de linhas.

## 3. Mensagens entre o agente e a etapa

O transporte é o da ADR-007, Parte 2: uma mensagem JSON por linha.

- **Entrada padrão (agente → etapa).** O agente escreve linhas JSON puras.
- **Saída padrão (etapa → agente).** Toda linha do protocolo começa com o marcador da tentativa e um espaço. Qualquer outra linha é log comum.
- **Saída de erro.** É log não estruturado.

| Direção | Mensagem | Quando |
| --- | --- | --- |
| Agente → etapa | `start` | Primeira linha da entrada padrão. Traz o marcador (128 bits em hexadecimal), a versão do protocolo, o contexto (execução, etapa, tentativa, diretório, tempo restante, intervalo do sinal de vida e, opcionais, os caminhos permitidos às etapas padrão de arquivos, DEC-130, e os navegadores do catálogo da versão, DEC-131), as entradas e as credenciais declaradas |
| Agente → etapa | `cancel` | Pedido de encerramento gracioso, com o prazo. Depois do prazo, o agente encerra o processo (CA-004.4). Fechar a entrada padrão significa "pare agora" |
| Etapa → agente | `hello` | Primeira linha do protocolo, com a versão. Uma versão incompatível encerra a tentativa antes de começar (CA-004.3) |
| Etapa → agente | `log` | Nível, mensagem e campos |
| Etapa → agente | `progress` | Fração opcional de 0 a 1, com mensagem |
| Etapa → agente | `heartbeat` | Pelo menos no intervalo do contexto. O silêncio pelo tempo configurado, contado a partir do `hello`, encerra a tentativa como "tempo esgotado" (CA-004.5); até o `hello`, vale o prazo de partida, igual ao prazo do sinal de vida e nunca menor que 1 minuto (DEC-95) |
| Etapa → agente | `result` | Saídas na codificação acima, mais artefatos extras, como capturas e rastros |
| Etapa → agente | `error` | Categoria `transient` ou `permanent`, mensagem e detalhes (Q-ST.2); opcional, os artefatos guardados antes da falha, como a captura da página (CA-013.3, DEC-131) |

As credenciais chegam só no `start`. O agente mascara os valores delas em tudo o que a etapa escreve (CA-011.4) e as apaga ao fim da tentativa (RF-011).

## 4. Como cada critério de aceitação é verificado

| Critério | Verificação |
| --- | --- |
| CA-004.1, CA-004.2 | A suíte de conformidade do M1 roda as mesmas sequências de mensagens contra o SDK Python e contra uma etapa mínima sem SDK (`runtime.language: executable`; exemplo `minimal.executable.json`). Está em `tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs`; o SDK fica em `sdk/python` |
| CA-004.3 | A versão no `hello` diferente da do `start` encerra a tentativa antes de começar |
| CA-004.4 | O prazo do `cancel` e o fechamento da entrada padrão |
| CA-004.5 | O `heartbeat` e o intervalo do contexto |
| CA-004.6 | Saídas conferidas contra o manifesto. Um erro vira falha permanente. O core confere cada resultado de sucesso ao recebê-lo (`StepOutputs` no validador, chamado pelo registro de tentativas): toda saída declarada presente, nenhuma a mais, cada valor no seu tipo. As linhas de uma saída `table` são conferidas contra as colunas quando o core carrega o arquivo no `run.db` (seção 2.1): número de valores, tipo de cada valor e o `row_count`. Um erro vira falha permanente `outputs_mismatch`, com a saída, a linha e a coluna nos detalhes, nunca o valor. Testes em `tests/AutomatRpa.Core.Scheduling.Tests/AttemptFileOutputTests.cs` |
| CA-004.7 | O `start` só leva as credenciais declaradas |

## 5. Como foi verificado

- **No CI, a cada PR:** o teste `tests/AutomatRpa.Architecture.Tests/SchemaVocabularyTests.cs` confere que todo esquema em `schemas/`:
  - declara o draft 2020-12;
  - usa só o vocabulário da ADR-011;
  - tem todos os `$ref` resolvidos;
  - tem padrões que compilam no modo ECMAScript do .NET.

  O teste falha, por exemplo, se um esquema usar `format`.
- **Localmente, durante a escrita:** os exemplos foram conferidos contra os esquemas com o `jsonschema` 4.26 do Python. Os três manifestos válidos foram aceitos e os seis inválidos, recusados. Todas as mensagens válidas foram aceitas e as oito inválidas, recusadas. Desde o PR do M1 que trouxe o módulo de validação da ADR-011 (`Corvus.Text.Json.Validator`, em `src/AutomatRpa.Flow`), esses exemplos rodam no CI pelo teste `tests/AutomatRpa.Flow.Tests/PublishedSchemaTests.cs`.

## 6. Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 05/11/2026 (DEC-89).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-ST.1 | Aprovar a codificação dos valores tipados da seção 2? | Sim. Decimal como texto, como o Modelo de dados já manda. Data e hora em RFC 3339, com o fuso nomeado opcional do RFC 9557. Tabelas e artefatos como arquivos no diretório da tentativa |
| Q-ST.2 | A etapa só informa as categorias `transient` e `permanent`? `timeout`, `interrupted` e `internal` ficam com a plataforma | Sim. São situações que só o agente ou o core constatam (RF-003), e uma etapa que se declarasse "interrompida" mudaria a decisão de retomada sem que isso tivesse acontecido |
| Q-ST.3 | Duas linguagens de ambiente: `python` e `executable`, este para etapas sem SDK? | Sim. O `executable` é o que o CA-004.2 pede, e o catálogo (RF-024) governa só o Python na v1 |
| Q-ST.4 | Ponto de entrada só como caminho de arquivo, nunca como linha de comando? | Sim. O agente monta o comando: o interpretador do catálogo mais o caminho, ou o executável. Nada do manifesto chega a um interpretador de comandos |
| Q-ST.5 | `$id` como URN (`urn:automatrpa:schema:...`) até o projeto ter domínio? | Sim. Nenhum domínio está registrado (R-11), e um URN não depende de servidor. Mudar o `$id` depois exige versão nova do esquema, então a troca, se houver, entra junto com a próxima versão |
| Q-ST.6 | Os campos de cada tipo de segredo no `start` (seção `credential` do esquema): por exemplo, `username` e `password`, `token`, ou certificado e chave em PEM? | Sim, como estão. São os mínimos que as etapas da biblioteca padrão precisam (RF-014). O cofre (M2) guarda o valor nesse formato |
| Q-ST.7 | Os esquemas ficam em `schemas/`, na raiz do repositório, ao lado do código? | Sim. Eles são API pública versionada (RNF-011), o código os embute e o CI os confere, como o `platform.sql` em `docs/` |

## 7. Rastreabilidade

| Requisito | Onde |
| --- | --- |
| RF-004, CA-004.1 a CA-004.7 | `step-type/v1`, `step-protocol/v1`, seção 4 |
| RF-003 | Categorias do `error` (Q-ST.2) |
| RF-010, DEC-39 | Tabelas e artefatos como arquivos, colunas tipadas; seção 2.1 |
| CA-010.3 | Seção 2.1: tabela sempre como arquivo; saída acima do limite em linha vira artefato pelo agente |
| RF-011, CA-011.4 | Credenciais declaradas, entregues só no `start` |
| RF-024, CA-024.2 | `dependencies` e `runtime.version` |
| RNF-007 | `datetime` com deslocamento e fuso nomeado |
| RNF-011 | Esquemas versionados (`v1`) |
| ADR-011 | Vocabulário restrito, verificado no CI |
