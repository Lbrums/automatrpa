# ADR-005 — Formato do fluxo e linguagem de expressões

**Estado:** Proposta em 30/10/2026, aguardando aprovação dos mantenedores. Antes da aceitação, o protótipo descrito em "Validação" confirma os pontos marcados como "a verificar".
**Decisões relacionadas:** DEC-02, DEC-05, DEC-15, DEC-19, DEC-20, DEC-22, DEC-25, DEC-28, DEC-32, DEC-33, DEC-34, DEC-41, DEC-58
**Requisitos afetados:** RF-001 (Q-01), RF-002, RF-003, RF-005, RF-010, RF-011, RF-015, RF-022, RF-025, RF-027, RF-028, RNF-011

## Contexto

O RF-001 exige um formato textual declarativo, validado contra um esquema publicado e versionado, que seja a fonte única de verdade do fluxo (DEC-02). O formato concreto e a sintaxe das expressões foram encaminhados a esta ADR (Q-01). Enquanto ela não é aceita, o RF-001 fica "Proposto" e bloqueia o SDK, a IDE web e o motor de execução.

Forças em jogo:

- **Quem escreve.** Desenvolvedores, principalmente na IDE web (DEC-25), também no SDK local e em CI (RF-005). O texto precisa ser legível, revisável num diff e exportável para Git (DEC-28).
- **Validação estática** (RF-001): sintaxe, esquema, identificadores únicos, referências resolvíveis, versões de tipos de etapa e compatibilidade de tipos, com arquivo, linha e caminho em cada erro (CA-001.2). O resultado precisa ser **idêntico** na IDE, no SDK local, na CLI e na publicação (CA-001.3, CA-025.2, CA-025.6).
- **Controle estruturado** (RF-002, DEC-19): sequência, condição, paralelo com junção, laço sobre coleção, parada e subfluxo (DEC-20), sem saltos arbitrários e com caminho determinístico (CA-002.2).
- **Tratamento de erro** (RF-003): tempo limite, retentativa, captura, ação final e retentativa da execução inteira, por etapa, bloco e fluxo.
- **Expressões restritas** (RF-001): sem efeitos colaterais, sem rede nem disco, com avaliação limitada (CA-001.5). Precisam tratar os tipos do RF-004 (inclusive decimal e data e hora com fuso) e consultar calendários (RF-022). Lógica além disso pertence a uma etapa.
- **Segurança.** O core avalia as expressões, logo elas são entrada não confiável para o core (T-09): não podem ler segredos, executar código nem esgotar memória ou CPU. Credenciais só por nome (RF-011, DEC-34).
- **Retomada** (RF-009, AP-05). A decisão de uma condição e a lista de um laço são gravadas antes de agir, para que uma retomada siga o mesmo caminho, mesmo que um calendário ou uma configuração tenha mudado.
- **Capacidade do projeto** (R-02, C-04): cada parte construída em casa pesa sobre 1 a 2 mantenedores. Bibliotecas maduras e especificações públicas são preferíveis a linguagens próprias.

## Alternativas

### Formato do arquivo

| Opção | A favor | Contra |
| --- | --- | --- |
| A. YAML em subconjunto restrito, com JSON Schema | Legível, aceita comentários, diff limpo; padrão de fato em definições de pipeline e fluxo; JSON Schema dá validação e autocompletar em editores comuns; linha e coluna disponíveis no parser | Armadilhas do YAML (tipagem implícita de escalares, âncoras, tags, chaves duplicadas, indentação); exige um carregador restrito |
| B. JSON com JSON Schema | Sem ambiguidade; parsers em toda linguagem | Sem comentários; ruidoso para escrever à mão; diffs piores |
| C. TOML | Simples para configuração plana | Ruim para estruturas aninhadas, que são a essência de um fluxo (blocos dentro de blocos) |
| D. Linguagem própria (DSL textual, ou HCL) | Sintaxe sob medida, mensagens de erro próprias | Parser, formatador, realce e suporte a editor construídos e mantidos em casa; curva de aprendizado; HCL tem pouco suporte em .NET |
| E. Fluxo definido em código Python | Familiar para quem escreve etapas | Fere a DEC-02 (fonte declarativa) e o determinismo do RF-002; exigiria executar código do usuário para conhecer o fluxo, o que o AP-01 proíbe no core |

### Estrutura do fluxo

| Opção | A favor | Contra |
| --- | --- | --- |
| a. Árvore de blocos estruturados (lista em sequência; blocos `choose`, `parallel`, `foreach`, `try`) | Corresponde uma a uma às construções do RF-002; junção implícita no fim do bloco; ciclos impossíveis por construção; diagrama somente leitura direto (DEC-44) | Dependências cruzadas entre ramos não são expressáveis (por desenho) |
| b. Grafo com dependências declaradas (`needs`) | Paralelismo máximo automático | Junção, condição e laço viram convenções sobre o grafo; validação de ciclos e de ramos ignorados mais complexa; leitura difícil em fluxos grandes |
| c. Máquina de estados com "próximo passo" | Flexível | Saltos arbitrários, vetados pela DEC-19 |

### Linguagem de expressões

| Opção | A favor | Contra |
| --- | --- | --- |
| 1. CEL (Common Expression Language), com biblioteca de extensões da plataforma | Projetada para este uso: não é Turing-completa, sem efeitos colaterais, com verificação de tipos antes da execução e limite de custo; especificação pública e suíte de conformidade; implementações em .NET e Python sob Apache-2.0 | Não tem tipo decimal nem funções de calendário (exige extensões); implementações .NET mantidas pela comunidade, menos maduras que as oficiais em Go, Java e C++ |
| 2. JSONata | Expressiva para transformar JSON; implementação .NET usada em produção | Permite funções definidas pelo usuário e recursão: o limite de avaliação depende de interromper por tempo; sem verificação de tipos antes da execução; vira linguagem de programação paralela, o que o RF-001 quer evitar |
| 3. JMESPath | Simples, com especificação e suíte de conformidade | Só consulta: sem aritmética, sem formatação de texto, sem datas |
| 4. Linguagem própria | Controle total de tipos e funções | Gramática, verificador de tipos, avaliador, documentação e suporte a editor em casa (R-02); sem implementação de terceiros para conferir |
| 5. Subconjunto de C#, JavaScript ou Python | Familiar | Linguagens gerais exigem caixa de areia para não acessar o sistema; difícil provar a ausência de efeitos; prende a sintaxe a uma das linguagens do produto |
| 6. Modelos de texto (Jinja, Liquid) | Bons para montar texto | Orientados a texto, tipagem fraca; condições e listas viram texto convertido |

### Onde fica o validador

| Opção | A favor | Contra |
| --- | --- | --- |
| I. Uma única biblioteca em C# (modelo, validador e avaliador de expressões), usada pelo core, pela CLI e pela IDE via API; o SDK Python chama a CLI | Uma só implementação garante o CA-001.3 por construção; o motor local do SDK é o mesmo do core | O desenvolvedor que usa o SDK local precisa da CLI na estação (binário autocontido para Windows, Linux e macOS) |
| II. Duas implementações (C# no core e Python no SDK), conferidas por uma suíte comum | SDK local sem dependência da CLI | Dobro do código e risco permanente de divergência, exatamente o que o CA-001.3 proíbe |

## Decisão

Proposta: **A + a + 1 + I.**

1. **Formato.** Arquivos YAML em subconjunto restrito, um fluxo por arquivo (`*.flow.yaml`), validados por um JSON Schema (draft 2020-12) publicado e versionado (CA-001.6). Palavras-chave do formato em inglês (DEC-15); identificadores do usuário seguem `[a-z][a-z0-9_]*`.
2. **Estrutura.** Árvore de blocos estruturados: a lista `steps` executa em sequência; os blocos `choose`, `parallel`, `foreach` e `try` aninham listas; `stop` encerra; `flow` chama um subfluxo. Não há saltos.
3. **Expressões.** CEL, com uma biblioteca de extensões da plataforma (decimal, data e hora com fuso, calendários, texto), limite de custo por avaliação e verificação de tipos na validação estática.
4. **Validador.** Uma única biblioteca em C#, usada pelo core, pela CLI e pela IDE (via API); o SDK Python local valida e executa fluxos chamando a CLI, e as etapas continuam em Python, pelo contrato da ADR-007.

### Subconjunto YAML

O carregador rejeita, com erro de validação e localização:

- âncoras, aliases, chaves de mesclagem (`<<`) e tags explícitas (evita expansão exponencial e tipos arbitrários);
- chaves duplicadas, múltiplos documentos no mesmo arquivo, codificação diferente de UTF-8;
- arquivos acima do limite da instalação (proposto: 1 MiB) e aninhamento acima de um limite fixo.

Escalares são lidos como texto e convertidos pelo tipo que o esquema espera naquele ponto. Assim `no`, `0123` e `1e3` nunca mudam de tipo por acaso (o "problema da Noruega"), qualquer que seja a versão de YAML da biblioteca.

### Exemplo

```yaml
schema: automatrpa/flow/v1
id: reconcile_orders
description: Busca os pedidos do dia no ERP e confere com o extrato do banco.

params:
  reference_date: { type: datetime, required: true }
  alert_threshold: { type: decimal, default: "1000.00" }

state:                                  # RF-028; ausente = fluxo sem estado
  variables:
    last_order_id: { type: int, default: 0 }

run:
  timeout: 2h
  on_failure: { retry_run: { max: 1, delay: 30m } }   # RF-003, reagendamento em erro

steps:
  - id: fetch_orders
    uses: http.request@1.0.0            # tipo de etapa com versão exata
    credentials: { auth: erp-api }      # credencial pelo nome (RF-011)
    with:
      url: ${{ config.erp_url + "/orders" }}
      query:
        since: ${{ state.last_order_id }}
    timeout: 5m
    retry: { max: 3, backoff: exponential, initial: 10s, max_interval: 2m, on: [transient, timeout] }

  - id: business_day
    choose:
      - when: ${{ calendar.is_business_day("br-national", params.reference_date) }}
        steps:
          - id: reconcile
            uses: finance.reconcile@2.1.0
            with:
              orders: ${{ steps.fetch_orders.outputs.body }}
              statement_date: ${{ params.reference_date }}
        outputs:                        # saídas do bloco, usadas fora dele
          divergences: ${{ steps.reconcile.outputs.divergences }}
      - otherwise:
          - id: skip_day
            stop: { status: succeeded, message: "Dia não útil; nada a conciliar." }

  - id: notify_divergences
    foreach:
      items: ${{ steps.business_day.outputs.divergences.filter(d, d.amount > params.alert_threshold) }}
      as: divergence
      mode: parallel
      max_parallel: 4
      max_iterations: 500
      steps:
        - id: open_ticket
          uses: helpdesk.create_ticket@1.3.0
          credentials: { auth: helpdesk-api }
          with:
            title: ${{ "Divergência no pedido " + string(divergence.order_id) }}
            amount: ${{ divergence.amount }}
      outputs:
        ticket: ${{ steps.open_ticket.outputs.ticket_id }}

outputs:
  tickets: ${{ steps.notify_divergences.outputs.map(i, i.ticket) }}

finally:
  on: failure                           # ação final (RF-003): failure ou always
  steps:
    - id: alert_team
      uses: email.send@1.0.0
      credentials: { smtp: smtp-corp }
      with:
        to: ${{ config.finance_team_email }}
        subject: ${{ "Falha na conciliação de " + run.flow_id }}
```

### Construções

| Construção (RF-002, RF-003) | Forma | Regras principais |
| --- | --- | --- |
| Etapa | `uses: tipo@versão`, `with`, `credentials`, `timeout`, `retry` | Versão exata do tipo de etapa na v1; `with` é validado contra o manifesto (RF-004); `credentials` liga cada credencial declarada no manifesto a um nome do cofre, sem expressões |
| Sequência | Ordem da lista `steps` | Cada item começa depois que o anterior termina |
| Condição | `choose`: lista de `when` + `steps`, e `otherwise` opcional | O primeiro `when` verdadeiro vence; os demais ramos ficam "ignorados" (RF-023); a decisão é gravada antes de executar o ramo |
| Paralelo e junção | `parallel`: `branches` (cada uma com `steps`) e `on_failure: cancel` (padrão) ou `wait` | Junção implícita no fim do bloco; falha cancela os irmãos, inclusive os aguardando retentativa (DEC-58) |
| Laço sobre coleção | `foreach`: `items`, `as`, `mode: serial\|parallel`, `max_parallel`, `max_iterations` | A lista é avaliada e gravada uma vez; sem `max_iterations` vale o limite da instalação; atingir o limite é falha (CA-002.4); `outputs` do bloco vira lista, uma entrada por iteração (RF-010) |
| Captura | `try`: `steps`, `catch` (lista de etapas com acesso a `error`) e `outcome: failed` (padrão) ou `recovered` | `error` traz etapa, categoria e mensagem já mascarada (RF-003, RNF-003) |
| Parada | `stop`: `status: succeeded\|failed` e `message` | Encerra a execução; a ação final roda em parada com falha (CA-003.5) |
| Subfluxo | `flow: id@versão` com `with` | Síncrono, profundidade máxima da instalação (DEC-20); versão publicada exata |
| Ação final | `finally`: `on: failure\|always` e `steps` | Executa ao fim da execução |
| Retentativa da execução | `run.on_failure.retry_run` | Equivale ao reagendamento em erro (RF-003) |

Saídas de etapas dentro de `choose` ou `try` só podem ser usadas fora do bloco por meio das `outputs` do próprio bloco, que cada ramo precisa fornecer com os mesmos nomes e tipos (um ramo que termina em `stop` fica dispensado). Assim nenhuma referência aponta para uma etapa que pode ter sido ignorada.

### Expressões

- **Marcação.** Um valor inteiro `${{ expr }}` produz o tipo da expressão. Texto com `${{ }}` no meio é interpolação e produz texto. `$${{` escreve o literal. Campos que são sempre expressões (`when`, `items`) também usam a marcação, para que a leitura seja uniforme.
- **Contexto disponível:** `params`, `steps.<id>.outputs` e `steps.<id>.status` (só etapas anteriores na mesma sequência ou em blocos já concluídos), `config` (configurações do ambiente, RF-010), `state` (leitura, RF-028), a variável do laço e `loop.index`, `error` dentro de `catch`, e `run` (identificador, fluxo, versão, ambiente, origem do disparo e `started_at`). Nada mais.
- **Sem acesso a segredos.** Não existe variável de credenciais; credenciais só aparecem como nomes em `credentials`.
- **Determinismo.** Não há `now()` nem número aleatório; o horário de referência é `run.started_at`. Uma expressão sempre produz o mesmo valor para as mesmas entradas (CA-002.2).
- **Extensões da plataforma** (lista inicial, a fechar no protótipo): tipo `decimal` com aritmética e comparação exatas; `datetime` com fuso nomeado (conversão, componentes, soma de durações); `calendar.is_business_day`, `calendar.next_business_day`, `calendar.previous_business_day` (RF-022); funções de texto (formatação, preenchimento, maiúsculas e minúsculas). As macros padrão da CEL (`filter`, `map`, `all`, `exists`) cobrem listas.
- **Limites** (CA-001.5): tamanho máximo da expressão; custo máximo por avaliação, estimado na validação quando possível e contado na execução; tamanho máximo do resultado; e, como última barreira, prazo de avaliação. Exceder um limite falha a etapa ou o bloco com categoria permanente e mensagem que cita o limite, sem afetar outras execuções.
- **Verificação de tipos.** Na validação, cada expressão é verificada contra os tipos declarados de parâmetros, configurações, estado e saídas no manifesto dos tipos de etapa; o resultado precisa ser compatível com a entrada que recebe (RF-001).

### Esquema e versões

- O campo `schema: automatrpa/flow/v<N>` declara a versão principal do formato. Versões menores só acrescentam campos opcionais; uma versão principal não suportada é rejeitada com mensagem explícita (CA-001.4). Mudanças seguem a política do RNF-011 e da DEC-46.
- O JSON Schema e a documentação com exemplos são publicados com cada versão (CA-001.6). O JSON Schema cobre a estrutura; tipos de expressões, referências e manifestos ficam com o validador semântico, que é a mesma biblioteca em todos os pontos.
- Agendas não ficam no arquivo do fluxo: pertencem ao ambiente (DEC-32). Limites de concorrência e política de sobreposição (RF-008) também ficam na configuração do fluxo no ambiente, para que a operação os ajuste sem nova versão.
- O conteúdo de uma versão de fluxo é o texto do arquivo normalizado (UTF-8, fim de linha LF). A identidade do conteúdo (CA-025.6) é um hash desse texto normalizado.

## Justificativa

- **YAML restrito** atende legibilidade, comentários e diffs (DEC-28) com o menor custo de construção. Os problemas conhecidos do YAML vêm de recursos que o subconjunto proíbe e da tipagem implícita, que a conversão guiada pelo esquema elimina. O JSON Schema dá validação e autocompletar a qualquer editor que o suporte, o que ajuda a IDE web (ADR-008, pendente) sem prendê-la a uma tecnologia.
- **Árvore de blocos** é a tradução direta das construções aprovadas no RF-002 e da DEC-19. O CA-002.6 (ciclo rejeitado) vale por construção, e a junção após condição (CA-002.3) vira regra do bloco, não convenção.
- **CEL** foi desenhada para avaliar expressões não confiáveis num serviço: não é Turing-completa, não tem efeitos colaterais, faz verificação de tipos antes da execução e tem modelo de custo. Isso cobre o RF-001 quase literalmente, com especificação e suíte de conformidade públicas, sem uma linguagem própria (R-02). As lacunas (decimal, calendário, fuso) são resolvidas por extensões, mecanismo previsto na própria linguagem.
- **Validador único em C#** garante o CA-001.3 e o CA-025.6 por construção. A CLI já é um componente do produto (RF-018, ADR-003), e um binário autocontido evita exigir o runtime .NET na estação.

Candidatos de biblioteca, a confirmar no protótipo (licença, manutenção e cobertura; RNF-012). Os dados vêm dos registros públicos de pacotes em 30/10/2026:

| Uso | Candidato | Licença declarada | Observação |
| --- | --- | --- | --- |
| CEL em .NET | `Cel.NET` (rayokota/cel.net) | Apache-2.0 | Publica pacote para .NET 10; versão 2.3.1 de setembro de 2026 |
| CEL em .NET (alternativa) | `Cel` (telus-oss/cel-net) | Apache-2.0 | Pacote para .NET 8 e .NET Standard 2.0 |
| CEL em Python (opção II, só se necessária) | `common-expression-language`, `cel-python` | Apache-2.0 (a verificar) | Não usada na opção I |
| YAML em .NET | YamlDotNet | MIT (a verificar) | Precisa expor posição de cada nó e permitir rejeitar âncoras e tags |
| JSON Schema em .NET | JsonSchema.Net (json-everything) | MIT (a verificar) | Draft 2020-12 |

## Consequências

- **Positivas.** O RF-001 pode passar a "Aprovado" com o formato definido. SDK, CLI, IDE e motor compartilham um único modelo de fluxo. Uma classe inteira de erros (referência a etapa ignorada, ciclo, tipo incompatível, segredo em expressão) é rejeitada antes da execução.
- **Negativas e custos assumidos.**
  - Extensões CEL próprias (decimal, data e hora, calendário) são código da casa e precisam de testes de conformidade próprios.
  - A dependência de uma implementação CEL da comunidade em .NET é um risco de manutenção. Mitigação: a biblioteca fica atrás de uma interface do módulo de expressões, e a suíte de conformidade da CEL roda no CI.
  - O SDK local passa a exigir a CLI na estação (opção I). Isso muda a experiência do RF-005, mas não o requisito.
  - O fluxo não expressa dependências cruzadas entre ramos paralelos; quem precisar reorganiza em blocos.
  - Versões exatas de tipos de etapa e de subfluxos tornam as atualizações explícitas. A IDE deve oferecer a troca de versão.
- **O que precisa ser feito em decorrência.**
  - Atualizar o RF-001 (formato, Q-01 respondida) e a matriz de rastreabilidade; registrar a decisão em `decisions.md`.
  - Publicar o JSON Schema `flow/v1` e a referência das extensões CEL, com exemplos (CA-001.6).
  - Incluir na estratégia de testes: suíte de conformidade da CEL, testes das extensões, fluxos de exemplo para cada construção (CA-002.1) e fluxos inválidos para cada regra de validação (CA-001.2).
  - Modelo de ameaças: acrescentar o avaliador de expressões como superfície de entrada não confiável no core (T-09), com os limites desta ADR como mitigação.
  - ADR-008: o editor deve consumir o JSON Schema e os diagnósticos do validador via API (CA-025.2).

## Validação

Antes da aceitação, um protótipo descartável (DEC-50), fora do `main`:

1. Carregador YAML restrito: rejeita cada recurso proibido com linha, coluna e caminho; conversão guiada pelo esquema.
2. CEL em .NET com as extensões `decimal`, `datetime` com fuso e `calendar`; verificação de tipos com os tipos do RF-004; limite de custo efetivo contra expressões de custo alto (macros aninhadas sobre listas grandes, textos enormes). Medir o tempo de avaliação de expressões típicas; meta proposta: p99 abaixo de 1 ms, para não pesar no despacho (RNF-014).
3. Um fluxo de exemplo para cada construção da tabela acima e um fluxo inválido para cada regra de validação.
4. CLI chamada a partir do SDK Python: mesmo diagnóstico da validação no core (CA-001.3).

O que reabriria a decisão: biblioteca CEL em .NET sem suporte a tipos de extensão ou a limite de custo, e sem alternativa viável (caso em que a opção 4, linguagem própria com sintaxe CEL, seria reavaliada); ou recusa dos mantenedores à dependência da CLI no SDK local (caso em que a opção II é reavaliada com a CEL em Python).

## Questões para os mantenedores

| ID | Questão | Recomendação |
| --- | --- | --- |
| Q-05.1 | Formato YAML em subconjunto restrito, com JSON Schema? | Sim |
| Q-05.2 | Estrutura em árvore de blocos (`choose`, `parallel`, `foreach`, `try`)? | Sim |
| Q-05.3 | Expressões em CEL com extensões da plataforma? | Sim, sujeita ao protótipo |
| Q-05.4 | SDK Python local valida e executa fluxos pela CLI (validador único)? | Sim |
| Q-05.5 | Tipos de etapa e subfluxos referenciados por versão exata na v1? | Sim; faixas de versão podem vir depois, sem quebrar o formato |
| Q-05.6 | Limites de concorrência e sobreposição na configuração do fluxo por ambiente, fora do arquivo? | Sim |
