# ADR-011 — Validador de JSON Schema do produto

**Estado:** Aceita em 03/11/2026 (DEC-78). Os mantenedores aprovaram as recomendações Q-11.1 a Q-11.7, e o protótipo PoC-07 as confirmou (branch `poc/poc-07-json-schema`, nunca integrada; DEC-50), com os ajustes da seção "Resultado do protótipo". Proposta em 02/11/2026.
**Decisões relacionadas:** DEC-78, DEC-73, DEC-74, DEC-77, DEC-50, DEC-46
**Requisitos afetados:** RF-001 (CA-001.2, CA-001.3, CA-001.4, CA-001.6), RF-025 (CA-025.2), RF-027, RNF-011, RNF-012, RNF-017

## Contexto

A ADR-005 (DEC-73) definiu o fluxo como YAML restrito, tipado pelo JSON Schema publicado `automatrpa/flow/v1` (draft 2020-12), e um validador único em C#. O core, a CLI e a IDE (pela API) usam esse validador, e o SDK Python o chama pela CLI. O JSON Schema cobre a estrutura. Tipos de expressões, referências e manifestos ficam com o validador semântico.

O protótipo PoC-02 usou o JsonSchema.Net 9.5.0. O código-fonte dele é MIT, mas os pacotes NuGet trazem o contrato "Open Source Maintenance Fee" (`OSMFEULA.txt`), com taxa mensal para empresas com receita acima de US$ 10 mil por ano. A versão 9.6.0, mais recente, mantém o contrato. A ADR-005 vetou o binário no produto e deixou a escolha para depois. É a pendência que esta ADR resolve.

Restrições já aprovadas, que esta ADR não reabre:

- **Validador único** (ADR-005, CA-001.3, CA-025.2). Um só código em C# produz os diagnósticos. O navegador nunca mostra erros próprios (ADR-008).
- **Esquemas publicados** (CA-001.6, RNF-011). O JSON Schema é publicado com cada versão, para editores de terceiros. O que a plataforma aceita tem de ser o que o esquema publicado descreve.
- **Diagnósticos com posição** (CA-001.2). Cada erro traz arquivo, linha, coluna e caminho. A conversão guiada pelo esquema (ADR-005) escolhe o ramo de cada `oneOf`, e o validador avalia só esse ramo (PoC-02, F-14).
- **Mensagens próprias e traduzíveis** (RNF-017, PoC-02 F-14). Nenhum texto de biblioteca chega ao usuário.
- **Dependências** (RNF-012). Licença compatível com Apache-2.0, sem contrato de uso adicional, versão fixada com hash e justificativa no PR.
- **Plataforma** (ADR-003). .NET 10. A CLI é um binário autocontido, e a ADR-005 recomendou avaliar ReadyToRun ou Native AOT.

Outros documentos também ganham esquema publicado:

- o manifesto do tipo de etapa (ADR-007);
- o manifesto e o envelope do pacote de promoção (ADR-010);
- o arquivo de chave pública de origem (ADR-010).

O esquema `flow/v1` do PoC-02 (9 KB) usa poucas palavras-chave: `type`, `properties`, `required`, `additionalProperties`, `$ref` e `$defs`, `pattern`, `enum`, `items`, `propertyNames`, `oneOf`, `minimum`, `minItems` e `maxLength`.

## Alternativas

Licenças e dependências conferidas nos metadados dos pacotes no NuGet em 02/11/2026.

| Opção | A favor | Contra |
| --- | --- | --- |
| A. `Corvus.Text.Json.Validator` (endjin, projeto Corvus.JsonSchema), avaliação em tempo de execução | Apache-2.0, sem contrato adicional; drafts 4 a 2020-12; avaliação em tempo de execução, sem geração de código nem Roslyn; versão para .NET 10 com uma única dependência transitiva, o NodaTime (Apache-2.0, que já vem com o Cel.NET); projeto ativo, com versões frequentes em 2026; expressões regulares no dialeto ECMA-262, que é o do JSON Schema | Uma dependência de terceiro; a forma do resultado (locais da palavra-chave e da instância) precisa ser convertida para as mensagens da plataforma; compatibilidade com *trimming* e Native AOT a confirmar |
| B. `LateApexEarlySpeed.Json.Schema` | BSD-3-Clause; drafts 7 a 2020-12; declara passar na suíte oficial de testes, com limitações documentadas; rápido em comparações publicadas | Mantenedor individual; alvo .NET Standard 2.1; depende de `Microsoft.Extensions.Http` 3.1.0, versão antiga e sem suporte |
| C. JsonSchema.Net compilado do código-fonte (MIT) | Biblioteca já usada no PoC-02; o contrato vale só para o binário publicado | A plataforma passaria a manter a compilação de três projetos (com Json.More.Net e JsonPointer.Net) e a acompanhar mudanças de licença do código; contorna, na prática, o modelo de financiamento que o mantenedor escolheu |
| D. Validação estrutural no código da plataforma, guiada pelo mesmo JSON Schema, restrita às palavras-chave usadas | Nenhuma dependência; mensagens e posições sob controle total; a conversão guiada do PoC-02 já percorre o esquema | Código da casa a escrever e manter; risco de divergir do que os editores entendem do esquema publicado; exige testes de conformidade próprios |
| E. `NJsonSchema` | MIT, muito usado | Feito para drafts antigos e geração de código; suporte ao draft 2020-12 incompleto. Descartada |
| F. `Newtonsoft.Json.Schema` | Maduro | AGPL ou licença comercial. Descartada |

## Decisão

**A**, atrás de uma interface do módulo de validação (como a CEL na ADR-005). **D** fica como alternativa se o protótipo reprovar a opção A.

1. **Biblioteca.** `Corvus.Text.Json.Validator`, versão fixada com hash no arquivo de travamento, publicada há pelo menos duas semanas. A primeira versão candidata é a 5.7.9, de 17/10/2026. Atualizações vêm por PR, com a suíte do item 4 verde.
2. **Draft e vocabulário.** Os esquemas publicados usam o draft 2020-12, e só um vocabulário restrito: as palavras-chave da lista do "Contexto", mais `const`, `maximum`, `maxItems`, `minLength` e `uniqueItems`, se forem necessárias. Um teste do CI recusa esquema com palavra-chave fora da lista. Isso mantém os esquemas legíveis por qualquer editor e deixa a opção D viável a qualquer momento.
3. **Expressões regulares.** Os `pattern` dos esquemas ficam no subconjunto comum ao ECMA-262 e ao .NET: classes simples, âncoras e quantificadores, sem retrovisores nem *lookaround*. Um teste do CI confere cada `pattern` nos dois dialetos com os mesmos exemplos, inclusive um texto terminado em quebra de linha. Os `pattern` dos esquemas só são avaliados pelo validador, nunca pelo `Regex` do .NET: o `$` do .NET aceita uma quebra de linha no fim do texto, e o do ECMA-262 não (PoC-07). Código em .NET que precise da mesma regra usa `\z` ou confere a quebra de linha à parte.
4. **Conformidade.** O CI roda a suíte oficial do JSON Schema (JSON-Schema-Test-Suite, draft 2020-12) para as palavras-chave do vocabulário, e o corpus de fluxos válidos e inválidos do produto, que nasce dos 44 exemplos do PoC-02. Qualquer falha bloqueia a atualização da biblioteca.
5. **Mensagens.** O validador devolve só códigos e locais: a palavra-chave que falhou e o ponteiro da instância. A plataforma converte isso nas mensagens dela, com linha e coluna do YAML, pelo mesmo catálogo de mensagens (RNF-017). Texto da biblioteca nunca aparece ao usuário nem na API. O `required` aponta o membro que falta, e a posição mostrada é a do objeto; o `additionalProperties` aponta a propriedade recusada.
6. **Ramos de `oneOf`.** Um `oneOf` que falha só diz que nenhum ramo serviu. O ramo pretendido é escolhido pelo próprio esquema, sem tabela mantida à mão:
   1. o único ramo cujo `type` aceita o nó; senão,
   2. o único ramo cujos membros `required` distintivos (os que nem todos os ramos exigem) estão presentes; senão,
   3. a própria falha do `oneOf` é informada, com a lista dos tipos de nó.

   O validador avalia o nó contra esse ramo sozinho, compilado como documento próprio com os `$defs` da raiz, porque a biblioteca não resolve um fragmento de um documento já carregado (PoC-07).
7. **Escopo.** O mesmo validador serve:
   - o fluxo;
   - o manifesto do tipo de etapa;
   - o manifesto e o envelope do pacote de promoção;
   - o arquivo de chave de origem.

   Os documentos da ADR-010 continuam passando também pela leitura estrita (JSON sem membros duplicados, só membros conhecidos), que vem antes do esquema. A validação das requisições da API pública não faz parte desta ADR.

## Justificativa

- **Licença limpa e sem custo para quem adota.** A plataforma é aberta e voltada a empresas. Um contrato de taxa num componente obrigatório recairia sobre cada empresa usuária. Apache-2.0 é a mesma licença do projeto (ADR-001).
- **Uma dependência pequena.** No .NET 10, a única dependência transitiva já está na árvore pelo Cel.NET.
- **Avaliação em tempo de execução** dispensa o passo de geração de código. Os esquemas são do próprio produto, mas a CLI e o core carregam versões diferentes deles (CA-001.4), e o carregamento direto do esquema publicado garante que se valida o mesmo arquivo que se publica.
- **O dialeto de expressões regulares certo.** O JSON Schema define `pattern` em ECMA-262. Um validador que use as expressões do .NET pode aceitar ou recusar textos de forma diferente dos editores. O subconjunto comum (item 3) protege mesmo no caso de troca de biblioteca.
- **Vocabulário restrito como seguro.** Com poucas palavras-chave, trocar de biblioteca, ou escrever a opção D, é um trabalho limitado e testável pela suíte do item 4. A interface do módulo esconde a escolha do resto do código.
- **Mensagens próprias** já eram necessárias pelo PoC-02 (F-14): as mensagens das bibliotecas para `oneOf` não servem ao usuário, e o RNF-017 exige textos traduzíveis.

## Consequências

- **Positivas.**
  - A pendência da ADR-005 se resolve sem custo de licença para as empresas usuárias.
  - Os esquemas publicados ficam simples e portáveis entre editores.
  - Uma suíte de conformidade passa a proteger as atualizações da biblioteca.
- **Negativas e custos assumidos.**
  - Uma dependência a mais, de um projeto mantido por empresa, com versões frequentes, que pedem acompanhamento.
  - O mapeamento de códigos e locais para mensagens é código da casa.
  - O vocabulário restrito limita a expressividade dos esquemas. Regras mais ricas ficam no validador semântico, como a ADR-005 já previa.
  - O pacote muda a compilação de quem o usa: traz um analisador (regra CTJ001, de estilo) e um perfil de otimização para o Native AOT. A compilação do produto, que trata avisos como erros, precisa decidir sobre a CTJ001.
  - A biblioteca valida `format` por padrão, ao contrário do draft 2020-12. `format` fica fora do vocabulário.
- **O que precisa ser feito em decorrência.**
  - Registrar a biblioteca, a licença e as dependências transitivas na lista de dependências do produto (RNF-012), e incluir nos avisos de terceiros o aviso da licença Unicode-3.0 das tabelas Unicode que a biblioteca embute.
  - Estratégia de testes: suíte oficial do JSON Schema para o vocabulário, corpus de fluxos, teste do vocabulário e teste dos `pattern` nos dois dialetos.
  - ADR-005: trocar a linha do JSON Schema na tabela de bibliotecas pela biblioteca escolhida, com referência a esta ADR.

## Validação

Antes da aceitação, um protótipo descartável (DEC-50), fora do `main`, numa branch `poc/poc-07-json-schema`, que reaproveita o desenho (não o código) do PoC-02:

1. **Mesmo resultado no corpus.** Os 8 fluxos válidos e os 36 inválidos do PoC-02 dão o mesmo resultado que deram com o JsonSchema.Net: aceito ou recusado, com o mesmo código, e com o ponteiro da instância convertido para a mesma linha e coluna.
2. **Ramo de `oneOf`.** Validação de um nó contra o subesquema do ramo escolhido, por ponteiro, sem as mensagens de todos os ramos (F-14).
3. **Suíte oficial.** JSON-Schema-Test-Suite, draft 2020-12, restrita às palavras-chave do vocabulário: 100% de acerto. Registrar a versão da suíte.
4. **Expressões regulares.** Os `pattern` dos esquemas, com exemplos válidos e inválidos, dão o mesmo resultado no ECMA-262 (pela biblioteca) e no .NET.
5. **Mensagens.** Para cada palavra-chave do vocabulário, o resultado da biblioteca traz o necessário para produzir a mensagem da plataforma sem o texto da biblioteca.
6. **Desempenho.** Primeira validação na CLI (início a frio) e mediana com o processo aquecido, comparadas com o PoC-02. A primeira validação lá levou de 350 a 530 ms, e as seguintes, 32 a 41 ms, para o fluxo de exemplo da ADR-005 com todo o validador semântico. Meta proposta: a parte estrutural abaixo de 5 ms aquecida.
7. **Publicação da CLI.** Compilação autocontida com ReadyToRun e com Native AOT, e *trimming* sem avisos sobre a biblioteca. Se o Native AOT não funcionar, registrar a causa: o Cel.NET pode ser o limite, e isso não reprova a opção A.
8. **Dependências.** Arquivo de travamento com hashes, lista das dependências transitivas e das licenças, e verificação de que nenhum pacote traz contrato adicional.

Execução: no Linux. O código é .NET sem nada específico do Windows. A CLI publicada para Windows será executada numa versão do Windows Server se houver diferença de comportamento a investigar; caso contrário, isso fica declarado como não verificado no Windows.

O que reabriria a decisão:

- a biblioteca não reproduzir o corpus do PoC-02 ou falhar na suíte oficial para o vocabulário;
- o resultado da biblioteca não trazer os locais necessários para as mensagens;
- a biblioteca impedir a publicação da CLI com ReadyToRun;
- mudança de licença ou de contrato da biblioteca.

Nesses casos, a opção D (validação estrutural própria, sobre o mesmo vocabulário restrito) é a primeira alternativa. Nada disso aconteceu.

### Resultado do protótipo (PoC-07, 03/11/2026)

Executado no Linux (4 vCPU, .NET 10.0.13). O código é .NET sem nada específico do Windows. A CLI foi compilada com ReadyToRun para Windows (win-x64), mas **não foi executada no Windows Server**. Detalhes em `FINDINGS.md`, na branch `poc/poc-07-json-schema`.

| Item | Resultado |
| --- | --- |
| 1. Corpus | Passou: 45 de 45 casos com o mesmo resultado do gabarito do PoC-02 e do JsonSchema.Net, usado só como oráculo no protótipo. São os 8 fluxos válidos, os 30 inválidos que passam pelo esquema (3 estruturais, 1 de versão e 26 semânticos, sem erro estrutural) e 7 casos novos com `oneOf` aninhado. Os 6 casos do carregador YAML são recusados antes do esquema |
| 2. Ramo de `oneOf` | Passou, com a regra de escolha da decisão (item 6): `choose`/`otherwise`, `try`/`catch` e nó sem tipo reconhecível |
| 3. Suíte oficial | Passou: 478 de 478 testes do draft 2020-12 restritos ao vocabulário. No diretório inteiro, 1 222 de 1 241; as 19 falhas são todas de `format`, fora do vocabulário. Versão da suíte: `ed0ebd31` |
| 4. Expressões regulares | A biblioteca coincidiu com o ECMA-262 (Node como referência) nos 47 exemplos. O .NET divergiu em 7, todos terminados em quebra de linha, também com `RegexOptions.ECMAScript` |
| 5. Mensagens | Passou: as 17 palavras-chave testadas trazem a palavra-chave e o ponteiro da instância |
| 6. Desempenho | Validação estrutural aquecida: mediana de 0,18 ms e p99 de 1,2 ms (meta: 5 ms). O oráculo levou 0,53 ms. Início a frio da CLI com um arquivo: 11 ms com Native AOT, 181 ms com ReadyToRun e 302 ms com JIT |
| 7. Publicação | Passou: JIT, ReadyToRun, Native AOT e *trimming* para Linux, e ReadyToRun para Windows, sem nenhum aviso de *trimming* ou AOT. O Native AOT para Windows não pode ser compilado a partir do Linux (limite do SDK) |
| 8. Dependências | Passou: no .NET 10, só o NodaTime (Apache-2.0), com hashes no arquivo de travamento e sem contrato adicional. As tabelas Unicode embutidas trazem a licença Unicode-3.0, que é permissiva e exige o aviso |

Os números de início a frio cobrem só a parte estrutural. O Cel.NET não entrou no protótipo, e a compatibilidade dele com o Native AOT continua desconhecida (ADR-005). Por isso a forma de publicar a CLI (Native AOT ou ReadyToRun) fica para quando ela for construída.

**Ajustes incorporados a esta ADR:**

- **Expressões regulares (item 3):** os `pattern` só são avaliados pelo validador, e o teste inclui um texto terminado em quebra de linha.
- **Mensagens (item 5):** o comportamento dos locais de `required` e `additionalProperties`.
- **Ramos de `oneOf` (item 6):** a regra de escolha pelo esquema e a compilação do ramo como documento próprio.
- **Consequências:**
  - o aviso da licença Unicode-3.0;
  - o analisador e o perfil de AOT do pacote;
  - a validação de `format` por padrão.

## Questões para os mantenedores

| ID | Questão | Recomendação aprovada |
| --- | --- | --- |
| Q-11.1 | Qual validador de JSON Schema usar no produto? | `Corvus.Text.Json.Validator` (opção A), atrás de uma interface do módulo de validação; validação própria (opção D) como alternativa se o PoC-07 a reprovar |
| Q-11.2 | Manter o draft 2020-12 nos esquemas publicados? | Sim, como na ADR-005 |
| Q-11.3 | Restringir os esquemas a um vocabulário de palavras-chave, conferido no CI? | Sim, com a lista do item 2 da decisão; ampliar a lista é uma mudança revista em PR |
| Q-11.4 | Restringir os `pattern` ao subconjunto comum ao ECMA-262 e ao .NET? | Sim, com teste nos dois dialetos |
| Q-11.5 | Mensagens: só as da plataforma, a partir de códigos e locais, nunca o texto da biblioteca? | Sim, pelo RNF-017 e pelo PoC-02 (F-14) |
| Q-11.6 | Escopo: fluxo, manifesto do tipo de etapa e documentos da ADR-010; a validação da API pública fica de fora? | Sim; a API é tratada na especificação da API |
| Q-11.7 | Política de versão da biblioteca: fixada com hash, publicada há pelo menos duas semanas, atualizada só por PR com a suíte de conformidade verde? | Sim |
