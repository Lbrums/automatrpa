# Guia de desenvolvimento de fluxos

Situação: M8 (RNF-018, RNF-017; versão em pt-BR do [`flow-development.md`](../guides/flow-development.md),
DEC-157). Estas fontes guardam as regras:

- a ADR-005, para o formato e as expressões;
- o schema publicado `automatrpa/flow/v1`, em `schemas/flow/`;
- a Especificação: RF-001 a RF-003, RF-007, RF-009, RF-022 e RF-028.

Este guia mostra como escrever, verificar e publicar um fluxo. Os exemplos válidos em
`tests/AutomatRpa.Flow.Tests/Corpus/valid/` cobrem todos os blocos.

## 1. Um arquivo de fluxo

Um fluxo é um arquivo `*.flow.yaml`, num subconjunto restrito de YAML: um único documento UTF-8, sem âncoras,
aliases, tags, chaves de mesclagem ou chaves duplicadas.

```yaml
schema: automatrpa/flow/v1
id: invoices
params:
  customer: { type: string, required: true }
  tolerance: { type: decimal, default: "0.05" }
steps:
  - id: fetch
    uses: http.request@1.1.0          # tipo de passo e versão exata
    credentials: { auth: erp-api }    # um segredo do cofre pelo nome, nunca o valor
    with:
      url: https://erp.example/customers/${{ params.customer }}
      method: GET
    timeout: 30s
    retry: { max: 5, backoff: exponential, initial: 1s, max_interval: 1m, on: [transient, timeout] }
  - id: reconcile
    uses: finance.reconcile@2.1.0
    with:
      orders: ${{ steps.fetch.outputs.body }}
      tolerance: ${{ params.tolerance * decimal("2") }}
outputs:
  matched: ${{ steps.reconcile.outputs.matched }}
```

- **Tipos** vêm do schema, não das regras do YAML 1.1. Por exemplo, `no` continua sendo o texto "no".
  - Use `decimal` para dinheiro. Ele é escrito como texto.
  - Use `datetime` com fuso horário.
  - `int` tem 64 bits.
- **Expressões** são CEL dentro de `${{ }}`.
  - Elas leem `params`, `steps.<id>.outputs`, `config.<nome>` e `state`, e `error` dentro de um `catch`.
  - Funções da plataforma tratam decimais, datas com fusos horários nomeados e calendários úteis.
  - Cada avaliação tem um limite de custo. As expressões não têm relógio nem acesso a segredos.
  - Escreva um `${{` literal como `$${{`.
- **Blocos:**

  | Bloco | Uso |
  | --- | --- |
  | passos do nível principal | rodam em sequência |
  | `choose` | condições |
  | `parallel` | ramos com junção |
  | `foreach` | uma lista |
  | `try` / `catch` / `finally` | tratamento de erros |
  | `stop` | encerra o fluxo |
  | subfluxo | roda outro fluxo |

- **Falhas** são `transient` (temporárias) ou `permanent` (permanentes), e um passo também pode estourar o
  tempo. `retry.on` lista as que são repetidas.

## 2. Verifique localmente

A CLI usa o mesmo validador da publicação (CA-001.3):

```sh
automatrpa validate --catalog <pasta de manifestos de tipos de passo> invoices.flow.yaml
automatrpa validate --format json invoices.flow.yaml    # arquivo, linha, coluna, caminho e mensagem
```

O código de saída é:

- 0 quando o arquivo é válido;
- 1 quando é inválido;
- 64 para um erro de uso;
- 66 quando uma entrada não pode ser lida.

O SDK Python chama o mesmo comando: `python -m automatrpa validate invoices.flow.yaml`.

## 3. Escreva na IDE

A IDE web (menu **IDE**) funciona somente no ambiente de desenvolvimento; uma instalação só de produção não
tem IDE.

- Ela edita o fluxo com sugestões a partir do schema e do catálogo de tipos de passo.
- Os seus diagnósticos vêm do core, pelo mesmo validador.
- Ela pode rodar o fluxo inteiro, ou um passo sozinho com entradas capturadas (RF-025).

## 4. Publique e rode

Depois de `automatrpa login`:

```sh
automatrpa flow publish invoices.flow.yaml --folder <id da pasta> --message "primeira versão"
automatrpa flow publish invoices.flow.yaml --flow <id do fluxo> --message "tolerância vinda da configuração"
automatrpa run trigger --flow invoices --param customer=ACME
automatrpa run show <id da execução>
```

- Cada publicação cria uma versão nova e imutável (RF-002).
- No modo misto, um fluxo só chega à produção por uma solicitação de promoção que um aprovador aceita
  (RF-027).
- Entre instalações separadas, um fluxo viaja num pacote assinado (ADR-010).
- Agendas e calendários úteis rodam um fluxo em horários definidos (RF-007, RF-022). Veja o
  [guia de operação](operacao.md).

## 5. Boas práticas

- Dê a cada passo um `id` que diga o que ele faz. O id nomeia o passo nos logs, no histórico e nas saídas.
- Coloque os valores que mudam por ambiente na configuração (`config.<nome>`), não no arquivo.
- Nunca coloque um segredo na configuração. Um segredo é uma credencial que o passo declara (RF-011).
  Fora do desenvolvimento, um administrador lista os fluxos que podem receber cada segredo
  (`PUT /secrets/{secretId}/flows`, CA-011.3); um passo de qualquer outro fluxo falha com `secret_not_authorized`.
- Mantenha dados grandes em tabelas e artefatos (arquivos). As saídas em linha são limitadas a 1 MiB.
- Dê um `timeout` a cada passo que chama outro sistema.
