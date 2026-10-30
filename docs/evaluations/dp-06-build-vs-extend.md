# AutomatRPA — Avaliação: construir ou estender (DP-06)

> Atualizado em 2026-10-20 · Autor: Luciano Brum Silva

## Resumo e recomendação

**Recomendação: construir o AutomatRPA como produto próprio (estratégia C) e decidir o núcleo de execução durável por prova de conceito, comparando implementação própria com a biblioteca DBOS Transact.** Estado: Aprovado em 20/10/2026 (DEC-47), base da ADR-002. Atualização: com a preferência por C# no core, o DBOS Transact deixa de ser opção, porque não tem versão .NET; o núcleo durável passa a ser implementação própria, validada na prova de conceito.

Dos oito projetos avaliados, três são eliminados por licença ou por não rodar nativamente no Windows (n8n, Windmill, Airflow). Os que passam (Kestra, Prefect, Temporal, DBOS) cobririam no máximo o núcleo durável. Os recursos que diferenciam o AutomatRPA (ambientes, promoção com aprovador, catálogo homologado, pastas, cofre, auditoria, IDE web) teriam de ser construídos de qualquer forma, e nas plataformas completas eles ficam justamente nas edições pagas.

A ordem recomendada é: ADR-003 (linguagem do core), prova de conceito do núcleo e do isolamento no Windows, ADR-004 (banco).

## Critérios de avaliação

Os critérios vêm dos requisitos e decisões aprovados na Etapa 2. Os eliminatórios descartam um candidato sozinhos; os demais são comparativos.

| ID | Critério | Tipo | Origem |
| --- | --- | --- | --- |
| K-01 | Licença open source compatível com distribuir o AutomatRPA sob Apache-2.0, sem copyleft de rede nem cláusulas "fair-code" ou de código disponível | Eliminatório | DEC-17, RNF-012 |
| K-02 | Executa nativamente em Windows Server 2019, 2022 e 2025, sem exigir Linux, WSL ou contêineres | Eliminatório | DEC-09, DEC-45, RNF-001 |
| K-03 | Persistência compatível com instalação local simples e com o banco a definir (DP-16) | Comparativo | RNF-010, RNF-015 |
| K-04 | Execução isolada por processo, compatível com o contrato neutro de etapa e com o core que não executa código | Comparativo | DEC-05, RF-004, RNF-004 |
| K-05 | Durabilidade: retomada sem repetir etapas concluídas, tempo limite, retentativas | Comparativo | RF-003, RF-009 |
| K-06 | Aderência ao modelo do produto: ambientes, promoção com aprovador, catálogo homologado, pastas e papéis, IDE web | Comparativo | DEC-23, DEC-25 a DEC-27, DEC-37 |
| K-07 | Esforço de adoção e manutenção para 1 a 2 pessoas, incluindo acompanhar versões do projeto de terceiros | Comparativo | C-04, R-02 |
| K-08 | Saúde e governança do projeto de terceiros: atividade, diversidade de mantenedores, risco de mudança de licença | Comparativo | R-02, RNF-012 |
| K-09 | Dependências operacionais adicionais exigidas (ex.: cluster, fila externa, mecanismo de busca) | Comparativo | Princípio de simplicidade arquitetural |

**Três estratégias possíveis**, avaliadas na seção de alternativas: adotar uma plataforma completa e estendê-la; usar um motor de orquestração como componente interno; ou construir o núcleo próprio com bibliotecas de base.

## Candidatos avaliados

Foram avaliados oito projetos open source ou de código disponível usados para orquestração, execução durável ou RPA. Informações verificadas nas páginas oficiais em 20/10/2026; afirmações não verificadas estão marcadas como tal.

**n8n.** Usa a [Sustainable Use License](https://docs.n8n.io/n8n-community-license/sustainable-use-license), uma licença "fair-code" criada pela própria empresa; o projeto declara que não se considera open source, porque a licença limita usos. Eliminado por K-01.

**Windmill.** Núcleo sob [AGPLv3](https://github.com/apify/windmill), e o binário da edição comunitária inclui código proprietário. Construir um produto sobre ele exige que o produto seja AGPLv3 ou uma licença comercial. A implantação documentada é por [Docker ou Kubernetes](https://windmill.dev/platform/self-host). Eliminado por K-01 e K-02.

**Apache Airflow.** Apache-2.0, mas sem suporte nativo a Windows: os mantenedores indicam [WSL2 ou contêineres](https://github.com/apache/airflow/discussions/14234) e declararam [não haver planos](https://github.com/apache/airflow/issues/26274) de suporte nativo. Eliminado por K-02.

**Kestra.** Núcleo Apache-2.0 em Java 21. Roda no Windows como [JAR autônomo](https://kestra.io/docs/installation/standalone-server), mas a própria documentação recomenda, para produção no Windows, [Docker Compose com WSL 2](https://kestra.io/docs/installation/windows). Fluxos em YAML, próximos da DEC-02, porém controle de acesso, auditoria e SSO ficam na edição paga (configuração de licença EE na documentação). Passa por pouco em K-02; aderência ao modelo do produto baixa.

**Prefect.** Servidor Apache-2.0 com [suporte documentado a Windows](https://docs.prefect.io/v3/how-to-guides/self-hosted/server-windows.md), inclusive como serviço Windows e com workers executando processos. Usa SQLite em instalação de um servidor e PostgreSQL para produção; [múltiplos workers do servidor exigem PostgreSQL e Redis](https://docs.prefect.io/v3/how-to-guides/self-hosted/server-cli.md). Fluxos são código Python, não um formato declarativo, e RBAC, auditoria e SSO são [recursos da versão em nuvem](https://docs.prefect.io/v3/concepts/server). Passa em K-01 e K-02; aderência baixa ao contrato neutro e ao formato declarativo.

**Temporal.** Servidor e CLI sob [licença MIT](https://github.com/temporalio/temporal/blob/main/CONTRIBUTING.md); referência em execução durável. A CLI com servidor de desenvolvimento existe para [Windows](https://docs.temporal.io/develop/run-a-development-server), mas a implantação de produção documentada é em contêineres, e o guia de contribuição orienta usar WSL2 no Windows. O servidor de produção roda quatro serviços e exige banco dedicado. Produção nativa em Windows Server não confirmada; K-02 incerto e K-09 desfavorável.

**DBOS Transact (Python).** [Biblioteca MIT](https://github.com/DBOS-project/dbos-transact-py) que torna funções Python duráveis com checkpoint em PostgreSQL, com filas e agendamento duráveis embutidos, sem servidor de orquestração separado. A [documentação de integração](https://pydantic.dev/docs/ai/integrations/durable_execution/dbos/index.md) mostra uso também com SQLite. Funcionamento em Windows Server não verificado; só faz sentido se o core for escrito em Python (DP-10).

**OpenRPA e OpenCore.** OpenRPA sob [MPL-2.0](https://discourse.openiap.io/t/open-rpa-is-free-or-cost-for-deployment/1118), em C#, com designer visual para Windows; o orquestrador OpenCore mistura código MPL-2.0 com [recursos fechados](https://discourse.openiap.io/t/do-i-need-premium-license/1928) licenciados à parte, e contribuições exigem CLA. Paradigma visual e desktop, distante da v1; pode servir de referência para o executor desktop da v2.

## Comparativo

Nenhum candidato atende ao produto inteiro: três são eliminados por licença ou Windows, e os que passam cobririam no máximo o núcleo de execução durável, não ambientes, promoção, catálogo, pastas, cofre, auditoria e IDE.

| Candidato | K-01 Licença | K-02 Windows nativo | K-04 Contrato neutro | K-06 Modelo do produto | K-07 Esforço 1–2 pessoas | K-09 Dependências extras | Resultado |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n8n | Reprovado | — | — | — | — | — | Eliminado |
| Windmill | Reprovado | Reprovado | — | — | — | — | Eliminado |
| Apache Airflow | Aprovado | Reprovado | — | — | — | — | Eliminado |
| Kestra | Aprovado (núcleo) | Parcial | Médio | Baixo; acesso e auditoria na edição paga | Alto: fork em Java | Baixas a médias | Fraco |
| Prefect | Aprovado | Aprovado | Baixo: fluxos são código Python | Baixo; RBAC e auditoria na nuvem | Alto: adaptar o modelo | Redis em escala | Fraco |
| Temporal | Aprovado | Incerto em produção | Alto (via SDKs) | Só o núcleo durável | Alto: operar o servidor | Altas: vários serviços e banco | Possível só como componente |
| DBOS Transact | Aprovado | A verificar | Alto: o core despacha etapas | Só o núcleo durável | Baixo a médio: biblioteca | Nenhuma além do banco | Candidato a componente |
| OpenRPA e OpenCore | Aprovado com ressalvas (MPL-2.0 e partes fechadas) | Aprovado | Baixo | Baixo; paradigma visual e desktop | Alto | — | Referência para a v2 |

**Leitura.** A parte reaproveitável de terceiros é o núcleo de execução durável (RF-002, RF-003, RF-007, RF-008, RF-009), não o produto. Quem adota uma plataforma completa herda o modelo dela e precisa recriar, em fork, justamente os recursos que ela reserva às edições pagas.

## Estratégias e consequências

A estratégia recomendada é C (construir o produto), com uma decisão separada sobre o núcleo durável, tomada por prova de conceito.

| Estratégia | O que significa | Vantagens | Consequências e riscos |
| --- | --- | --- | --- |
| A. Adotar plataforma completa (Kestra ou Prefect) | Fork ou extensão de um produto existente | Interface, agenda e execução já prontas | Herda modelo, linguagem e limites do terceiro; recursos exigidos (RBAC por pasta, auditoria, ambientes, promoção) teriam de ser recriados em fork, que 1–2 pessoas precisariam sincronizar a cada versão; risco de mudança de licença ou de fronteira open core |
| B. Usar motor durável como componente (Temporal ou DBOS) | O core do AutomatRPA interpreta o fluxo declarativo como um fluxo genérico do motor | Durabilidade e retomada testadas por terceiros | Temporal: operação pesada e produção nativa em Windows não confirmada. DBOS: só com core em Python, suporte a Windows a verificar, projeto e empresa mais jovens |
| C. Construir o núcleo próprio | Máquina de estados persistida, fila e agenda implementadas no core, com bibliotecas de base | Controle total da semântica aprovada (RF-009: interrompida, idempotência, isolamento de agentes); nenhuma dependência estratégica | Maior esforço inicial; defeitos de concorrência e recuperação são responsabilidade do projeto; exige testes de falha injetada rigorosos (RNF-005) |

**Recomendação.** Construir o produto (C). Para o núcleo durável, executar uma prova de conceito comparando uma implementação própria mínima com DBOS Transact, se a ADR-003 escolher Python para o core. Temporal fica fora da v1 pelo peso operacional e pela incerteza em Windows Server. Mesmo com B, a semântica do RF-009 continua sendo do AutomatRPA: o motor guardaria o estado, mas a regra de etapas interrompidas e o isolamento dos agentes seguem próprios.

**Efeito em outras decisões.** A escolha do motor está ligada à linguagem do core (DP-10) e ao banco (DP-16): DBOS implica Python e PostgreSQL ou SQLite; implementação própria deixa ambos livres. Por isso a ordem proposta é ADR-003 (linguagem), depois a prova de conceito do núcleo, depois ADR-004 (banco).

## Riscos e pendências

| ID | Item | Tratamento |
| --- | --- | --- |
| R-15 | Construir o núcleo próprio concentra risco de defeitos de concorrência e recuperação em 1–2 pessoas | Testes de falha injetada desde o primeiro marco (RNF-005); escopo do núcleo mínimo; revisão humana obrigatória (R-03) |
| R-16 | Se usado, um motor de terceiros pode mudar licença, prioridades ou ser descontinuado | Isolar o motor atrás de uma interface interna; preferir licenças permissivas; registrar alternativa de saída na ADR |
| P-01 | Funcionamento do DBOS Transact em Windows Server não verificado | Incluir na prova de conceito |
| P-02 | Produção nativa do servidor Temporal em Windows não confirmada | Reavaliar só se surgir necessidade de escala que justifique |
| P-03 | Informações de licença e suporte de terceiros mudam com o tempo | Reverificar na data da ADR-002 e a cada release do AutomatRPA (RNF-012) |

**Fontes consultadas** (todas acessadas em 20/10/2026): páginas oficiais de [n8n](https://docs.n8n.io/n8n-community-license/sustainable-use-license), [Windmill](https://windmill.dev/platform/self-host), [Apache Airflow](https://github.com/apache/airflow/issues/26274), [Kestra](https://kestra.io/docs/installation/windows), [Prefect](https://docs.prefect.io/v3/how-to-guides/self-hosted/server-windows.md), [Temporal](https://docs.temporal.io/develop/run-a-development-server), [DBOS Transact](https://github.com/DBOS-project/dbos-transact-py) e [OpenIAP](https://discourse.openiap.io/t/do-i-need-premium-license/1928).
