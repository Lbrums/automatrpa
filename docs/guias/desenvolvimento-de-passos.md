# Guia de desenvolvimento de passos

Situação: M8 (RNF-018, RNF-017; versão em pt-BR do [`step-development.md`](../guides/step-development.md),
DEC-157). O contrato é o contrato de passo v1 (DEC-89, [`step-contract.md`](../architecture/step-contract.md);
schemas `step-type/v1`, `values/v1` e `step-protocol/v1`). O SDK Python está documentado em
[`sdk/python/README.md`](../../sdk/python/README.md). Requisitos: RF-004, RF-005, RF-011, RF-013, RF-014,
RF-024.

## 1. O que é um tipo de passo

Um tipo de passo é uma pasta que contém:

- `manifest.json`: o nome, uma versão exata, o runtime, o ponto de entrada (um caminho de arquivo, nunca uma
  linha de comando), as dependências, as entradas e saídas tipadas e as credenciais de que o passo precisa;
- o código, por exemplo `main.py` para o runtime `python`, ou um programa para o runtime `executable`.

```json
{
  "manifest_version": 1,
  "name": "example.hello",
  "version": "1.0.0",
  "description": "Greets a name and counts its letters.",
  "contract_version": 1,
  "runtime": { "language": "python", "version": "3.12" },
  "entry_point": { "path": "main.py" },
  "dependencies": [],
  "inputs": { "name": { "type": "string", "required": true } },
  "outputs": { "greeting": { "type": "string" }, "letters": { "type": "int" } }
}
```

O agente roda cada tentativa como um processo isolado (ADR-006):

- sob uma conta de slot, em integridade Low;
- num Job Object, com limites de memória e de processos;
- no seu próprio diretório de tentativa, o único lugar onde o passo pode escrever;
- atrás de uma regra de firewall que só permite os destinos do ambiente (RF-029).

Escreva o passo para esses limites.

## 2. Escreva com o SDK Python

```python
from decimal import Decimal

from automatrpa.step import StepContext, TransientError, main


def handle(ctx: StepContext) -> dict[str, object]:
    ctx.log("calling the service", attempt=ctx.attempt_number)
    token = ctx.credentials["api"]["token"]  # declarada no manifesto; nunca a registre em log
    ...
    return {"total": Decimal("10.50")}


if __name__ == "__main__":
    main(handle)
```

- Lance `TransientError` para uma falha que vale repetir e `PermanentError` para uma que não vale. Qualquer
  outra exceção é uma falha permanente.
- Entradas e segredos chegam pela entrada padrão, nunca como argumentos ou variáveis de ambiente (RF-011).
  O agente mascara os valores secretos em logs, saídas e erros. Mesmo assim, nunca imprima um segredo.
- As bibliotecas vêm somente do catálogo homologado, como dependências no manifesto. Um passo nunca roda
  `pip install` (CA-024.3).
- Para automação de navegador, `automatrpa.browser.open_browser` abre um navegador do catálogo em modo
  headless. Numa falha, uma captura de tela é guardada como evidência (RF-013).

## 3. Desenvolva na estação de trabalho

A partir de `sdk/python` (RF-005):

```sh
python -m automatrpa new my-step --name acme.greet
python -m automatrpa run my-step --inputs my-step/inputs.json
python -m automatrpa check my-step --catalog catalog.json     # depois de: automatrpa catalog export --out catalog.json
```

`run` conduz o passo como um agente faz, sem core. As credenciais de uma execução local vêm somente do seu
próprio arquivo JSON.

## 4. Publique

Depois de `automatrpa login`, e somente num ambiente de desenvolvimento (CA-005.4):

```sh
python -m automatrpa publish my-step       # a partir de sdk/python; chama automatrpa step-type publish
automatrpa step-type list
```

- Um agente não instala nada, então um passo escrito com o SDK o leva junto: `python -m automatrpa publish`
  envia a pasta com o SDK como o pacote `automatrpa` ao lado de `main.py`, a menos que a pasta já tenha o seu.
  `automatrpa step-type publish` envia a pasta como ela está. No agente, a pasta do arquivo de entrada fica no
  caminho de importação depois da biblioteca padrão, como em `python main.py`, então um passo também importa
  os próprios módulos (DEC-160).
- Um nome novo cria o tipo de passo, e um nome conhecido acrescenta uma versão. Uma versão publicada nunca
  muda.
- O core recusa uma dependência que não está no catálogo (CA-024.2).
- Um administrador acrescenta bibliotecas, interpretadores e navegadores ao catálogo com os comandos
  `automatrpa catalog`, no servidor do core. Veja o [guia de operação](operacao.md).

## 5. Arquivos e codificações de texto

Os passos padrão de arquivos e o módulo `automatrpa.files` do SDK leem e escrevem texto nestas codificações,
pelo nome (RNF-008, DEC-130):

- `utf-8`, que lê um arquivo com ou sem BOM e não escreve BOM;
- `utf-8-bom`;
- `iso-8859-1`;
- `windows-1252`;
- `ascii`.

Um byte que a codificação não consegue ler é um erro permanente, nunca uma substituição silenciosa, e o mesmo
vale para um caractere que ela não consegue escrever. Um caminho relativo fica dentro do diretório da
tentativa. Um caminho absoluto precisa estar dentro de uma das pastas que o ambiente permite (CA-014.4).

## 6. Sem o SDK

Qualquer programa pode ser um passo se seguir o `step-protocol/v1`:

- uma mensagem JSON por linha no stdout, cada uma prefixada pelo marcador da tentativa;
- a primeira linha no stdin traz esse marcador;
- as outras linhas do stdout são logs;
- o fechamento do stdin significa parar imediatamente.

`tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs` roda um passo assim sob o agente real (CA-004.2).
