# AutomatRPA — Especificação de Requisitos

> Atualizado em 2026-11-04 · Autor: Luciano Brum Silva

## Convenções e glossário

Esta especificação refina os requisitos do núcleo de execução e de operação (RF-001 a RF-020, RF-022), acrescenta os RF-023 a RF-029 e revisa os requisitos não funcionais (RNF-001 a RNF-020). É a fonte de verdade dos requisitos que detalha; o Relatório de Descoberta (v0.5) mantém só o resumo e a origem de cada um.

| Estado (aprovação em 20/10/2026, salvo indicação) | Requisitos |
| --- | --- |
| Aprovado | RF-001 a RF-005, RF-007 a RF-020, RF-022 a RF-029, RNF-001 a RNF-020 (RF-001 em 30/10/2026, com a ADR-005, DEC-73; RF-018 e RF-020 alterados em 31/10/2026, com a ADR-010, DEC-77; RF-019 e RNF-002 alterados em 03/11/2026, com a Especificação da API, DEC-80; RF-018 e RF-020 alterados em 03/11/2026, com a ADR-012, DEC-81; RF-018, RF-020 e CA-018.4 alterados em 04/11/2026, com a Revisão de coerência da Etapa 7, DEC-84; critério do RNF-001 alterado em 04/11/2026, DEC-87) |
| Consolidado | RF-006 (execução sob demanda), coberto por RF-010, RF-016, RF-017 e RF-018 |
| Substituído | RF-021 (publicação de fluxos), substituído por RF-025 e RF-027 |

Todas as decisões citadas (DEC-nn) estão no Registro de decisões e ADRs, que é a fonte de verdade das decisões.

Critérios de aceitação são numerados CA-\<requisito>.\<n> e devem virar testes automatizados. Itens marcados com Q-nn dependem de uma resposta na seção final. Nenhuma tecnologia é escolhida aqui: formato, transporte e armazenamento são decisões de concepção (ADRs).

O termo em inglês é o nome canônico no código e na documentação técnica (DEC-15).

| Termo | Inglês | Definição |
| --- | --- | --- |
| Fluxo | flow | Definição declarativa de um processo automatizado: parâmetros, etapas, controle e saídas |
| Versão de fluxo | flow version | Instância imutável de um fluxo publicada na instalação; toda execução aponta para exatamente uma |
| Execução | run | Uma instância de execução de uma versão de fluxo, com parâmetros, estado e histórico |
| Etapa | step | Nó do fluxo que executa um tipo de etapa com entradas definidas |
| Tipo de etapa | step type | Unidade de código reutilizável, com manifesto, versão e contrato de entradas e saídas |
| Execução de etapa | step run | Uma execução de uma etapa dentro de uma execução de fluxo; pode ter várias tentativas |
| Tentativa | attempt | Cada execução física de uma execução de etapa (primeira execução ou retentativa) |
| Agente | agent | Processo que recebe execuções de etapa do core e as executa em processos isolados |
| Vaga | slot | Unidade de capacidade de um agente: quantas execuções de etapa ele aceita ao mesmo tempo |
| Artefato | artifact | Arquivo produzido ou consumido por uma execução, guardado no espaço da execução |
| Expressão | expression | Fórmula sem efeitos colaterais usada em condições e no mapeamento de dados |

## RF-001 — Definição declarativa de fluxos

**Enunciado.** O sistema deve aceitar fluxos definidos em formato textual declarativo, validados contra um esquema publicado e versionado. A definição textual é a fonte única de verdade do fluxo (DEC-02).

**Justificativa.** Permite versionar em Git, revisar, testar em CI e, no futuro, editar visualmente sem dois modelos concorrentes. Prioridade P0. Depende de RF-004 (tipos de etapa) e RF-011 (credenciais).

**Conteúdo mínimo de uma definição:**

- Identificador do fluxo e versão do esquema usada.
- Parâmetros de entrada: nome, tipo, obrigatoriedade e valor padrão.
- Etapas: identificador único no fluxo, tipo de etapa com versão, entradas e política de erro (RF-003).
- Estrutura de controle (RF-002).
- Saídas do fluxo, mapeadas a partir de saídas de etapas.
- Referências a credenciais e conexões **por nome**, nunca por valor.

**Expressões.** Condições e mapeamentos usam uma linguagem de expressão restrita: sem efeitos colaterais, sem acesso a rede ou disco, com tempo de avaliação limitado. Lógica além disso pertence a uma etapa, não ao fluxo. Isso evita que o formato vire uma linguagem de programação paralela.

**Validação estática** (antes de qualquer execução): sintaxe; conformidade com o esquema; identificadores únicos; referências resolvíveis a parâmetros e saídas de etapas anteriores; tipos de etapa existentes nas versões pedidas; compatibilidade de tipos entre saídas e entradas; credenciais referenciadas existentes (só na publicação).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-001.1 | Um fluxo válido é aceito e recebe um identificador de versão imutável |
| CA-001.2 | Cada erro de validação informa arquivo, localização (linha e caminho no documento) e motivo |
| CA-001.3 | A validação local pelo SDK ou pela CLI dá o mesmo resultado que a validação na publicação |
| CA-001.4 | Uma versão de esquema não suportada é rejeitada com mensagem explícita |
| CA-001.5 | Uma expressão que excede o limite de avaliação falha de forma controlada, sem afetar outras execuções |
| CA-001.6 | O esquema é publicado em formato legível por máquina e documentado com exemplos |

**Formato e expressões.** Definidos na ADR-005 (DEC-73, responde a Q-01): YAML num subconjunto restrito, com JSON Schema publicado; estrutura em árvore de blocos; expressões em CEL com extensões da plataforma e limite de custo; um único validador para core, CLI, IDE e SDK.

## RF-002 — Controle de fluxo

**Enunciado.** O formato de fluxo deve oferecer construções estruturadas de controle, com semântica definida e determinística: dadas as mesmas entradas e os mesmos resultados de etapas, o caminho percorrido é sempre o mesmo.

**Justificativa.** Cobre as capacidades de orquestração da referência (sequência, decisão, junção, laço, parada) sem saltos arbitrários, que tornam fluxos difíceis de validar, testar e retomar. Prioridade P0. Ver Q-02.

| Construção | Semântica |
| --- | --- |
| Sequência | Uma etapa só começa após a conclusão das etapas de que depende |
| Condição | Uma expressão booleana escolhe um entre dois ou mais ramos; os ramos não escolhidos ficam com estado "ignorada" |
| Paralelo | Dois ou mais ramos executam ao mesmo tempo, sujeitos aos limites de RF-008 |
| Junção | Aguarda todos os ramos de entrada concluírem; ramos ignorados contam como concluídos |
| Laço sobre coleção | Repete um bloco para cada item de uma lista ou linha de tabela, em série ou em paralelo com grau máximo; limite de iterações obrigatório |
| Parada | Encerra a execução imediatamente com resultado declarado (sucesso ou falha) e mensagem |
| Subfluxo | Executa outra versão de fluxo como uma etapa, passando parâmetros e recebendo saídas (P0, síncrono, com profundidade máxima de chamadas; DEC-20) |

**Regras adicionais:**

- Falha em um ramo paralelo: por padrão, os ramos irmãos em andamento são cancelados e a falha propaga ao bloco. Uma opção por bloco permite aguardar os demais antes de propagar. Ramos irmãos em andamento incluem etapas em execução e etapas aguardando retentativa (DEC-58).
- Laço sem limite explícito recebe o limite padrão da instalação; atingir o limite é uma falha, não um encerramento silencioso.
- Ciclos só existem dentro de laços e retentativas; ciclos no grafo de etapas são rejeitados na validação (RF-001).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-002.1 | Cada construção tem cenário de teste com ordem de execução e estados finais esperados |
| CA-002.2 | Duas execuções com entradas e resultados de etapas iguais produzem o mesmo caminho |
| CA-002.3 | Uma junção após uma condição conclui corretamente com o ramo não escolhido ignorado |
| CA-002.4 | Um laço que atinge o limite falha com mensagem indicando o limite e a iteração |
| CA-002.5 | Uma falha em um ramo paralelo cancela os irmãos em até o prazo de cancelamento de RF-004 |
| CA-002.6 | Um grafo com ciclo fora de laço é rejeitado na validação |

## RF-003 — Tratamento de erro

**Enunciado.** O sistema deve aplicar, por etapa, bloco e fluxo, políticas declaradas de tempo limite, retentativa, captura de erro e ação final, e nunca deixar uma falha sem registro.

**Justificativa.** Automações dependem de sistemas externos instáveis; a referência oferece reagendamento, retomada e notificação em erro. Prioridade P0.

**Classificação de erros.** Toda falha tem uma categoria, informada pela etapa (RF-004) ou pelo sistema:

| Categoria | Exemplo | Retentativa padrão |
| --- | --- | --- |
| Transitória | Rede indisponível, serviço respondeu "tente mais tarde" | Sim |
| Tempo limite | Etapa excedeu o tempo máximo | Sim |
| Permanente | Dado inválido, credencial recusada, regra de negócio violada | Não |
| Interrompida | Agente ou core caiu durante a etapa (RF-009) | Conforme idempotência (Q-05) |
| Interna | Defeito da plataforma | Não |

**Políticas configuráveis:**

- **Tempo limite** por etapa e por execução. Sempre existe um limite efetivo: na ausência de valor no fluxo, vale o padrão da instalação.
- **Retentativa**: número máximo, intervalo inicial, crescimento (fixo ou exponencial), intervalo máximo e categorias que a disparam.
- **Captura**: um bloco protegido declara etapas de tratamento, que recebem etapa, categoria e mensagem do erro. Após o tratamento, o bloco termina como falho (padrão) ou como recuperado, conforme declarado.
- **Ação final do fluxo**: etapas executadas ao fim, em caso de falha ou sempre (ex.: notificar por e-mail, disparar outro fluxo).
- **Retentativa da execução inteira** com atraso, equivalente ao reagendamento em erro da referência.

**Registro.** Cada falha registra execução, etapa, tentativa, categoria, mensagem e horário. Mensagens passam por mascaramento de segredos antes de serem gravadas (RNF-003).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-003.1 | Uma falha transitória simulada é repetida o número configurado de vezes, nos intervalos configurados |
| CA-003.2 | Uma falha permanente não é repetida, salvo configuração explícita |
| CA-003.3 | Ao exceder o tempo limite, o processo da etapa é encerrado e a tentativa fica como "tempo esgotado" |
| CA-003.4 | Etapas de captura recebem os dados do erro e o bloco termina no estado declarado |
| CA-003.5 | A ação final executa tanto em falha quanto em parada explícita com falha |
| CA-003.6 | Um segredo presente na mensagem de erro não aparece no registro gravado |

## RF-004 — Contrato de etapa neutro em linguagem

**Enunciado.** Toda etapa deve executar em processo próprio, separado do core e do agente, e se comunicar com o agente exclusivamente por um protocolo versionado e independente de linguagem.

**Justificativa.** Viabiliza SDKs em Python e C# sem alterar o core (DEC-05, DEC-13) e é a base do isolamento de segurança (RNF-004). É uma API pública: mudanças incompatíveis seguem a política de versionamento (RNF-011). Prioridade P0.

**Manifesto do tipo de etapa.** Cada tipo de etapa declara: nome, versão, descrição, entradas e saídas com tipos, credenciais exigidas, ambiente de execução (linguagem e versão), dependências, se é idempotente (Q-05) e capacidades exigidas do agente (ex.: navegador).

**Tipos de dados mínimos:** texto, inteiro, decimal, booleano, data e hora com fuso, lista, objeto, tabela (linhas e colunas tipadas) e referência a artefato. Volumes grandes trafegam como artefatos, nunca dentro das mensagens; o tamanho máximo de mensagem é definido em ADR.

**Mensagens do protocolo:**

| Direção | Mensagem | Conteúdo |
| --- | --- | --- |
| Agente → etapa | Início | Versão do protocolo, entradas, contexto (execução, etapa, tentativa, diretório de trabalho), credenciais declaradas |
| Etapa → agente | Log | Nível, mensagem e campos estruturados |
| Etapa → agente | Progresso | Indicação opcional de andamento |
| Etapa → agente | Sinal de vida | Periódico; ausência por tempo configurado = etapa travada |
| Etapa → agente | Resultado | Saídas tipadas e artefatos produzidos |
| Etapa → agente | Erro | Categoria (RF-003), mensagem e detalhes |
| Agente → etapa | Cancelamento | Pedido de encerramento gracioso; após o prazo, o processo é terminado à força |

**Credenciais.** São entregues só às etapas que as declaram, só durante a tentativa, e o agente não as grava em disco. O SDK não as inclui em logs por padrão.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-004.1 | Uma suíte pública de conformidade do contrato existe e o SDK Python passa nela |
| CA-004.2 | Uma etapa mínima escrita em outra linguagem, sem SDK, passa na suíte sem alteração do core ou do agente |
| CA-004.3 | Uma etapa com versão de protocolo incompatível é recusada antes de iniciar, com erro explícito |
| CA-004.4 | Uma etapa que ignora o cancelamento é terminada após o prazo configurado |
| CA-004.5 | Uma etapa sem sinal de vida pelo tempo configurado é encerrada como "tempo esgotado" |
| CA-004.6 | Uma saída que não corresponde ao tipo declarado no manifesto faz a etapa falhar como erro permanente |
| CA-004.7 | Uma etapa não recebe credenciais que não declarou |

**Fora deste requisito:** transporte, serialização e empacotamento das dependências são decididos em ADR (transporte e serialização na ADR-007, Parte 2, DEC-69). As bibliotecas permitidas seguem o RF-024.

## RF-008 — Fila, prioridade e concorrência

**Enunciado.** Toda solicitação de execução, manual, agendada ou via API, deve entrar em uma fila persistente e ser despachada conforme prioridade, ordem de chegada e limites de capacidade declarados.

**Justificativa.** Controla consumo de recursos e evita que um fluxo monopolize os agentes; a referência oferece prioridade, pools, limites e espera por máquina livre. Prioridade P0. Depende de RF-012 (agentes).

**Regras de despacho:**

- **Prioridade** em três níveis: alta, normal (padrão) e baixa. Dentro do mesmo nível, vale a ordem de chegada. Ver Q-07.
- **Limites em dois níveis**: execuções de fluxo simultâneas (global e por fluxo); e execuções de etapa simultâneas por agente (vagas). Ramos paralelos de uma execução também consomem vagas.
- **Capacidades**: uma etapa só vai para um agente que oferece as capacidades exigidas no manifesto (ex.: navegador; na v2, desktop).
- **Sobreposição** do mesmo fluxo, configurável: permitir até o limite, enfileirar ou descartar a nova solicitação (com registro do descarte).
- **Espera máxima** na fila, configurável; ao esgotar, a execução fica "expirada" e a política de erro do fluxo é aplicada.
- **Cancelamento** de execução enfileirada ou em andamento, por usuário com permissão.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-008.1 | Com o limite global atingido, novas execuções aguardam e saem na ordem prioridade, depois chegada |
| CA-008.2 | O limite por fluxo é respeitado mesmo com vagas livres para outros fluxos |
| CA-008.3 | Um agente nunca recebe mais execuções de etapa do que suas vagas |
| CA-008.4 | Uma etapa que exige capacidade ausente em todos os agentes fica aguardando e o motivo aparece no status |
| CA-008.5 | Cada política de sobreposição tem teste com o resultado esperado e registro auditável |
| CA-008.6 | Uma execução que excede a espera máxima termina como "expirada" |
| CA-008.7 | A fila sobrevive ao reinício do core sem perder nem duplicar solicitações |

## RF-009 — Retomada após falha

**Enunciado.** O sistema deve persistir o estado de cada execução a cada transição, de modo que a queda do core, de um agente ou da rede não perca execuções nem repita etapas concluídas.

**Justificativa.** Confiabilidade é requisito central de uma plataforma de automação. Prioridade P0.

**Limite honesto da garantia.** Uma etapa que estava em andamento no momento da queda tem resultado desconhecido: pode ter concluído o efeito externo (ex.: enviado um e-mail) sem ter informado o agente. Nenhum sistema garante "exatamente uma vez" nesse caso. A especificação garante:

1. Etapas concluídas e registradas **nunca** são executadas de novo na retomada automática.
2. Etapas interrompidas recebem a categoria "interrompida" e seguem a política do manifesto: as idempotentes são repetidas; as demais falham e seguem RF-003 (Q-05).

**Cenários cobertos:**

| Evento | Comportamento |
| --- | --- |
| Core reinicia | Restaura fila, execuções e agendas a partir do estado persistido e reconcilia com os agentes |
| Agente para de responder | Após o tempo de sinal de vida, suas etapas viram "interrompida" |
| Agente volta após ser dado como perdido | Encerra processos de etapas que já foram reatribuídas, evitando execução duplicada |
| Rede entre core e agente cai | Resultados produzidos durante a queda são entregues ao reconectar, sem duplicar registros |
| Retomada manual | Um usuário com permissão retoma uma execução falha a partir da etapa que falhou, reaproveitando as saídas das etapas concluídas (Q-04) |

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-009.1 | Teste de falha injetada: o core é encerrado à força no meio de execuções; após reiniciar, nenhuma etapa concluída roda de novo |
| CA-009.2 | Um agente encerrado à força tem suas etapas marcadas como "interrompida" dentro do tempo configurado |
| CA-009.3 | Uma etapa idempotente interrompida é repetida; uma não idempotente falha com categoria "interrompida" |
| CA-009.4 | Um agente que volta após ser dado como perdido não conclui etapas já reatribuídas |
| CA-009.5 | O resultado de uma etapa enviado durante a queda de rede é registrado uma única vez |
| CA-009.6 | A retomada manual reaproveita as saídas e artefatos das etapas concluídas, desde que ainda dentro da retenção |

**Relação com agendas.** O tratamento de disparos perdidos enquanto o core estava parado pertence ao RF-007 e será especificado na próxima rodada (Q-08).

## RF-023 — Modelo de estados (novo)

**Enunciado.** Execuções e execuções de etapa devem seguir máquinas de estados publicadas, com transições válidas explícitas e significado documentado de cada estado.

**Justificativa.** A referência tinha estados sem significado documentado (seu RO-04 era uma dúvida aberta). Estados claros sustentam a interface, a API, os eventos em tempo real e a retomada. Prioridade P0. Origem: lacuna identificada no refinamento.

```mermaid
%% Estados da execução: 6 estados, 4 finais
stateDiagram-v2
    [*] --> Enfileirada
    Enfileirada --> EmExecucao: despacho
    Enfileirada --> Cancelada: cancelamento
    Enfileirada --> Expirada: espera máxima esgotada
    EmExecucao --> Concluida
    EmExecucao --> Falhou
    EmExecucao --> Cancelada: cancelamento
    Falhou --> EmExecucao: retomada manual
    EmExecucao: Em execução (running)
    Enfileirada: Enfileirada — aguarda prioridade e vaga
    Concluida: Concluída — fim sem falha não tratada
    Falhou: Falhou — falha não tratada ou parada
    Cancelada: Cancelada — por usuário ou API
    Expirada: Expirada — espera máxima esgotada
    Concluida --> [*]
    Falhou --> [*]
    Cancelada --> [*]
    Expirada --> [*]
```

A única saída de um estado final é a retomada manual de uma execução que falhou, que a devolve a "Em execução" mantendo o mesmo identificador (Q-04).

**Estados da execução:**

| Estado | Inglês | Significado |
| --- | --- | --- |
| Enfileirada | queued | Aguarda prioridade e vaga |
| Em execução | running | Despachada e ainda não terminada |
| Concluída | succeeded | Fim sem falha não tratada |
| Falhou | failed | Falha não tratada ou parada |
| Cancelada | cancelled | Por usuário ou API |
| Expirada | expired | Espera máxima esgotada |

Os nomes em inglês são usados na API, nos eventos e no código (DEC-57).

**Estados da execução de etapa:**

| Estado | Inglês | Significado |
| --- | --- | --- |
| Pendente | pending | Aguarda dependências ou vaga em agente |
| Em execução | running | Uma tentativa está em andamento |
| Aguardando retentativa | waiting\_retry | A tentativa falhou e a próxima está agendada (RF-003) |
| Concluída | succeeded | Terminou com saídas válidas |
| Falhou | failed | Esgotou as tentativas ou teve falha não repetível |
| Ignorada | skipped | Ficou em ramo não escolhido por uma condição |
| Cancelada | cancelled | Interrompida por cancelamento da execução ou de ramo irmão |

"Tempo esgotado" e "interrompida" são categorias de falha de uma tentativa (RF-003), não estados.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-023.1 | Uma transição não prevista na máquina de estados é recusada e registrada como erro interno |
| CA-023.2 | Toda transição gera um evento com estado anterior, novo estado e horário, consumido pela interface e pela API |
| CA-023.3 | As máquinas de estados estão publicadas na documentação e na especificação da API |

## RF-024 — Catálogo de bibliotecas homologadas (novo)

**Enunciado.** Etapas só podem usar bibliotecas Python presentes no catálogo homologado da instalação. Incluir, atualizar ou remover bibliotecas é possível exclusivamente pela CLI do core, por administrador com privilégio local no servidor.

**Justificativa.** Decisão DEC-23 (resposta à Q-06): manter apenas bibliotecas homologadas. Reduz o risco de cadeia de suprimentos (RNF-012) e dá controle corporativo sobre o que roda nos agentes. Prioridade P0. Depende de RF-004, RF-018 e RF-020.

**Regras:**

- Cada entrada do catálogo registra nome, versão exata, hash, licença, origem, quem homologou e quando.
- A homologação cobre o conjunto resolvido completo, inclusive dependências transitivas. Homologar só o nome principal deixaria as dependências fora de controle.
- Origens aceitas: repositório configurável (público ou espelho interno) ou pacote local, para instalações sem internet.
- Os agentes obtêm bibliotecas apenas do core, nunca diretamente de repositórios externos, e verificam o hash.
- O agente monta o ambiente de cada tipo de etapa somente a partir do catálogo. O ambiente é somente leitura para a etapa, que não consegue instalar pacotes em tempo de execução.
- Versões do interpretador Python seguem o mesmo controle. O catálogo avisa quando uma biblioteca ou navegador homologado tem vulnerabilidade conhecida, a partir de uma base de vulnerabilidades configurável, e a documentação recomenda prazos de atualização (DEC-53).
- A publicação de um tipo de etapa com dependência fora do catálogo é recusada, com a lista do que falta.
- Desenvolvedores consultam e exportam o catálogo em modo somente leitura (API, interface e SDK) para reproduzir o ambiente na própria máquina (padrão provisório).
- A remoção de uma biblioteca é recusada enquanto houver tipo de etapa publicado que dependa dela (padrão provisório).

**Limitação conhecida.** Código copiado de uma biblioteca para dentro do pacote da etapa não é detectável de forma confiável. A mitigação é controlar quem publica tipos de etapa (Q-09) e exigir revisão de código.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-024.1 | Alterar o catálogo pela API, pela interface ou sem privilégio local no servidor é recusado |
| CA-024.2 | Publicar tipo de etapa com dependência fora do catálogo falha listando as faltantes |
| CA-024.3 | Uma etapa que tenta instalar pacote durante a execução falha sem alterar o ambiente |
| CA-024.4 | Um pacote com hash divergente é recusado pelo core e pelo agente |
| CA-024.5 | A homologação a partir de pacote local funciona em servidor sem acesso à internet |
| CA-024.6 | Toda alteração no catálogo gera registro de auditoria com autor, ação e horário |
| CA-024.7 | Homologar uma biblioteca sem suas dependências transitivas é recusado, salvo inclusão explícita delas na mesma operação |

## RF-025 — IDE web de desenvolvimento (novo)

**Enunciado.** A interface web deve permitir desenvolver, testar e versionar fluxos e tipos de etapa integralmente, sem Python instalado na estação do desenvolvedor. O SDK local continua disponível como alternativa opcional (DEC-25).

**Justificativa.** Elimina a dependência da estação, garante que todo desenvolvimento use o ambiente e o catálogo oficiais (RF-024) e mantém a opção local para quem prefere suas ferramentas. Prioridade P0. Depende de RF-001, RF-004, RF-024 e RF-026.

**Capacidades da v1:**

- Editar arquivos de fluxo e de etapa, com realce de sintaxe e validação em tempo real (RF-001).
- Consultar o catálogo de bibliotecas homologadas.
- Executar um fluxo inteiro ou uma etapa isolada, sempre no ambiente de desenvolvimento.
- Ver logs, entradas, saídas e artefatos de cada etapa.
- Reexecutar uma etapa com as entradas capturadas de uma execução anterior.
- Ver capturas de tela e rastros de execução de navegador produzidos pelo Playwright.
- Salvar versões, com histórico interno, comparação entre elas e exportação em texto compatível com Git (DEC-28).
- Solicitar promoção para produção (RF-027).

**Fora da v1:** pontos de parada e execução passo a passo; navegador ao vivo na tela; edição simultânea por várias pessoas; editor visual de fluxos.

**SDK local.** Usa o mesmo formato, o mesmo contrato e o catálogo exportado; publica apenas no ambiente de desenvolvimento, pela CLI ou API. Nada publicado localmente vai direto para produção.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-025.1 | Um desenvolvedor sem Python na estação conclui o UC-01 usando só o navegador |
| CA-025.2 | Os erros de validação mostrados no editor são os mesmos da publicação (CA-001.2) |
| CA-025.3 | Execuções disparadas pela IDE nunca usam agentes ou credenciais de produção |
| CA-025.4 | Uma etapa pode ser reexecutada com entradas capturadas, sem rodar o fluxo inteiro |
| CA-025.5 | Capturas de tela de uma etapa de navegador ficam visíveis na IDE |
| CA-025.6 | O mesmo fluxo publicado pela IDE e pelo SDK local gera conteúdo idêntico |

## RF-026 — Modos de instalação e ambientes (novo)

**Enunciado.** Na configuração inicial, feita pela CLI local do core, o administrador escolhe o modo da instalação: Produção, Desenvolvimento ou Misto (DEC-26).

**Justificativa.** Uma IDE que executa código do desenvolvedor exige separar desenvolvimento e produção; sem isso, uma etapa de teste pode expor segredos de produção. Prioridade P0.

| Aspecto | Produção | Desenvolvimento | Misto |
| --- | --- | --- | --- |
| Execução pela IDE web | Desativada | Ativa | Ativa, só no ambiente de desenvolvimento |
| Origem das versões | Promoção | IDE web ou SDK local | IDE ou SDK em desenvolvimento; promoção interna para produção |
| Credenciais | Só de produção | Só de desenvolvimento | Conjuntos separados por ambiente |
| Agentes | Só de produção | Só de desenvolvimento | Cada agente pertence a um único ambiente |

**Regras do modo Misto:** credenciais, agentes, filas, limites, artefatos e histórico são separados por ambiente; permissões são concedidas por ambiente; uma credencial lógica (mesmo nome) tem valores distintos em cada ambiente; uma execução de desenvolvimento nunca recebe credencial de produção.

**Limitação.** No modo Misto, os dois ambientes compartilham o mesmo core e o mesmo banco. Uma falha de segurança no core afeta ambos. A documentação deve recomendar instalações separadas para empresas com exigência maior de segregação.

**Mudança de modo** só pela CLI local, com auditoria (padrão provisório).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-026.1 | Uma execução de desenvolvimento que referencia credencial só existente em produção falha sem receber o valor |
| CA-026.2 | Um agente de desenvolvimento nunca recebe etapas de produção, e vice-versa |
| CA-026.3 | Em instalação de Produção, a execução pela IDE é recusada pela API, não apenas ocultada na interface |
| CA-026.4 | Mudar o modo pela API ou pela interface é recusado; pela CLI local, gera registro de auditoria |

## RF-027 — Promoção entre ambientes (novo)

**Enunciado.** Uma versão só chega à produção por promoção explícita, feita por usuário com permissão de aprovação (DEC-27). O autor pode aprovar a própria promoção, sempre com registro de auditoria; a instalação pode desativar a autoaprovação pela CLI local (padrão provisório). O que roda em produção é exatamente o que foi testado.

**Justificativa.** Substitui o mecanismo de versões e implantação da referência e fecha o caminho de código não revisado para produção. Prioridade P0.

**Pacote de promoção:** versão do fluxo, versões dos tipos de etapa usados, bibliotecas exigidas e credenciais referenciadas por nome, com hash de integridade. No modo Misto, a promoção é interna. Entre instalações separadas, o pacote é exportado do desenvolvimento e importado na produção; ele é assinado com a chave da instalação de origem, e a produção só importa pacotes de origens cadastradas pela CLI local (DEC-53, ADR-010). Com a autoaprovação ativa em produção, a interface exibe alerta recomendando desativá-la (DEC-53).

**Validação no destino, antes de ativar:** integridade do pacote; todas as bibliotecas no catálogo de produção; todas as credenciais referenciadas cadastradas em produção; compatibilidade de versões de contrato.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-027.1 | Promoção por usuário sem permissão de aprovação é recusada |
| CA-027.2 | Um pacote alterado após a exportação é recusado na importação |
| CA-027.3 | A promoção falha listando bibliotecas ou credenciais ausentes em produção |
| CA-027.4 | O conteúdo da versão ativa em produção tem o mesmo hash da versão testada em desenvolvimento |
| CA-027.5 | A versão anterior em produção pode ser reativada em uma operação, com registro de auditoria |

## RF-005 — SDK Python local (opcional)

**Enunciado.** O SDK Python deve permitir criar, validar, executar e testar fluxos e tipos de etapa na estação do desenvolvedor, sem o core, e publicar apenas no ambiente de desenvolvimento.

**Justificativa.** Caminho opcional ao lado da IDE web (DEC-25), para quem usa ferramentas próprias, testes locais e CI. Prioridade P0, porque o mesmo SDK é usado internamente pela IDE e pelas etapas oficiais.

**Regras:**

- A validação local é idêntica à da publicação (CA-001.3).
- Execuções locais usam valores de credenciais fornecidos pelo próprio desenvolvedor; o SDK nunca busca segredos no core.
- O SDK compara as dependências do projeto com o catálogo exportado (RF-024) e avisa sobre bibliotecas fora dele.
- Publicação só no ambiente de desenvolvimento, pela CLI ou API; promoção segue o RF-027.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-005.1 | O exemplo oficial roda localmente com um comando documentado, sem o core |
| CA-005.2 | Uma dependência fora do catálogo gera aviso local e recusa na publicação (CA-024.2) |
| CA-005.3 | Nenhuma operação do SDK obtém valores de segredos do core |
| CA-005.4 | Publicar a partir do SDK em instalação de Produção é recusado |

**RF-006 — Execução sob demanda (consolidado).** O disparo manual com parâmetros já está coberto pela interface (RF-016), pela API com chave de idempotência (RF-017), pela CLI (RF-018) e pela validação de parâmetros (CA-010.1). Não há requisito separado.

## RF-007 — Agendamento

**Enunciado.** Um fluxo pode ter uma ou mais agendas. Cada agenda define regra de recorrência, fuso horário, parâmetros da execução e estado (ativa ou pausada), e o sistema calcula e exibe a próxima execução.

**Justificativa.** Disparo agendado é a forma principal de operação da referência. Prioridade P0. Depende de RF-008 e RF-022.

**Regras de recorrência mínimas:**

- Diária, semanal (dias da semana) e mensal (dia do mês, ou último dia, penúltimo e assim por diante).
- Horário fixo ou intervalo dentro de uma janela (ex.: a cada 15 minutos entre 08:00 e 18:00).
- Execução única em data e hora.
- Expressão periódica livre para casos avançados.
- Restrição a dias úteis com calendário de feriados (RF-022, elevado a P0 pela DEC-30).

**Fuso e horário de verão.** Cada agenda usa um fuso nomeado (ex.: America/Sao\_Paulo). Um horário que não existe na virada do horário de verão executa no primeiro instante válido seguinte. Um horário que se repete executa uma única vez.

**Comportamento:**

- Cada disparo vira uma solicitação na fila e obedece à política de sobreposição do fluxo (RF-008).
- Disparos perdidos enquanto o core estava parado seguem a política da agenda e são sempre registrados (DEC-29): executar uma vez se o atraso estiver dentro da tolerância configurada, senão ignorar.
- Agendas pertencem a um ambiente e não viajam no pacote de promoção (DEC-32).
- Criar, alterar, pausar ou excluir uma agenda gera registro de auditoria.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-007.1 | Cada regra de recorrência tem teste com a sequência das próximas execuções esperadas |
| CA-007.2 | A próxima execução exibida coincide com o disparo real |
| CA-007.3 | Nas viradas de horário de verão de um fuso de teste, nenhum disparo é perdido nem duplicado |
| CA-007.4 | Um disparo que encontra o fluxo já em execução segue a política de sobreposição |
| CA-007.5 | Após o core ficar parado durante horários agendados, os disparos perdidos seguem a política e aparecem no histórico |
| CA-007.6 | Uma agenda pausada não dispara e mostra que está pausada |

## RF-010 — Dados entre etapas

**Enunciado.** O sistema deve permitir passar dados entre etapas por parâmetros da execução, saídas de etapas e artefatos, e oferecer configurações por ambiente para valores compartilhados entre fluxos.

**Justificativa.** Cobre as variáveis, tabelas de resultado e arquivos da referência com um modelo mais simples e sem variáveis mutáveis compartilhadas. Prioridade P0. Depende de RF-001 e RF-004.

| Mecanismo | Escopo | Mutável | Uso |
| --- | --- | --- | --- |
| Parâmetro | Uma execução | Não | Entrada informada no disparo, validada contra o tipo declarado |
| Saída de etapa | Uma execução | Não | Referenciada por etapas posteriores por expressão |
| Artefato | Uma execução | Não | Arquivos e tabelas grandes produzidos ou baixados |
| Configuração | Um ambiente | Só por administrador | Valores não secretos comuns a vários fluxos (ex.: endereço de um sistema) |

**Regras:**

- Saídas são imutáveis: uma etapa nunca altera a saída de outra. Isso elimina condições de corrida entre ramos paralelos (padrão provisório).
- Dentro de um laço, cada iteração tem suas próprias saídas; o laço produz a lista dos resultados.
- Saídas tabulares ficam no armazenamento tabular da execução: um arquivo SQLite por execução, com uma tabela por saída, guardado com os artefatos e apagado com a retenção. O banco da plataforma guarda só metadados (DEC-39).
- Configurações nunca guardam segredos; segredos ficam no cofre (RF-011). Valores que os próprios fluxos precisam gravar e reler entre execuções seguem o RF-028.
- Artefatos e saídas ficam disponíveis pela interface e pela API, conforme permissão, até o fim da retenção configurada por ambiente.
- Ao fim da retenção, artefatos e saídas são apagados de forma definitiva e o histórico mantém só os metadados. Quota de disco configurável por execução e por agente (P1, DEC-53).

**Dados pessoais (LGPD).** Saídas, artefatos e logs podem conter dados pessoais de terceiros. A retenção configurável, o apagamento definitivo e o controle de acesso por permissão são os meios de a empresa usuária cumprir suas obrigações; a documentação deve dizer isso de forma explícita.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-010.1 | Um parâmetro com tipo inválido é recusado no disparo, antes de entrar na fila |
| CA-010.2 | A saída de uma etapa fica acessível às etapas posteriores e não pode ser alterada por elas |
| CA-010.3 | Uma tabela acima do limite de mensagem é entregue como artefato sem ação do autor |
| CA-010.4 | Cada iteração de um laço em paralelo tem saídas próprias, sem interferência |
| CA-010.5 | Após a retenção, artefatos e saídas não são recuperáveis pela interface, pela API nem no disco |
| CA-010.6 | Alterar uma configuração exige papel de administrador e gera registro de auditoria |

## RF-011 — Cofre de credenciais e conexões

**Enunciado.** O sistema deve guardar segredos cifrados, separados por ambiente, entregá-los apenas às etapas autorizadas durante a execução e nunca devolvê-los por nenhuma interface.

**Justificativa.** Automações acessam sistemas críticos; a referência mantinha senhas em texto claro. Prioridade P0. Depende de RF-004, RF-020 e RF-026.

**Conteúdo do cofre:**

- **Segredos tipados**: usuário e senha, token ou chave de API, certificado com chave privada, par de chaves SSH, credenciais de cliente OAuth e texto secreto genérico.
- **Conexões**: parâmetros não secretos (ex.: servidor, porta, banco) mais a referência a um segredo. Fluxos referenciam a conexão pelo nome.

**Regras:**

- Segredos são de escrita única: podem ser criados, substituídos e excluídos, mas o valor nunca volta pela API, pela interface, pela CLI ou pela IDE. Metadados (nome, tipo, datas, uso) são visíveis.
- Cada segredo tem uma lista de fluxos autorizados por ambiente. Uma etapa de fluxo fora da lista não recebe o valor (padrão provisório; no ambiente de desenvolvimento a lista pode ser livre).
- Cifra em repouso com chave mestra protegida por mecanismo do sistema operacional; o mecanismo é o da ADR-012 (DEC-81). Cofres externos ficam fora da v1, com interface de provedor prevista na arquitetura (DEC-31).
- Rotação da chave mestra pela CLI local, sem indisponibilidade das execuções em andamento.
- Substituir o valor de um segredo não exige alterar fluxos.
- Cada entrega a uma etapa é auditada (execução, etapa, segredo, horário), sem registrar o valor.
- Valores entregues a uma execução são mascarados nos logs e saídas dela.
- O backup do cofre é inútil sem a chave mestra; o procedimento de guarda da chave faz parte da documentação de instalação.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-011.1 | Nenhum endpoint, comando ou tela devolve o valor de um segredo |
| CA-011.2 | O arquivo do banco ou do cofre, lido sem a chave mestra, não revela nenhum valor |
| CA-011.3 | Uma etapa de fluxo não autorizado não recebe o segredo e falha como erro permanente |
| CA-011.4 | Um log que imprime o valor entregue mostra o valor mascarado |
| CA-011.5 | Após a rotação da chave mestra, todos os segredos continuam utilizáveis e execuções em andamento não falham |
| CA-011.6 | Cada entrega de segredo gera registro de auditoria sem o valor |

## RF-019 — Usuários, papéis e permissões

**Enunciado.** Todo acesso à plataforma deve ser feito por uma identidade autenticada (pessoa ou conta de serviço) e autorizado por papéis concedidos por ambiente, segundo uma matriz de permissões publicada.

**Justificativa.** Ambientes (RF-026), promoção com aprovador (RF-027) e cofre (RF-011) dependem de controle de acesso fino; a referência deixava comandos críticos sem autenticação. Prioridade P0. Depende de RF-017, RF-018 e RF-026.

**Identidades:**

- **Pessoas**: contas locais na v1, com senha guardada por algoritmo de hash próprio para senhas, bloqueio após tentativas falhas e segundo fator opcional por código temporário (padrão provisório). Autenticação corporativa: Active Directory via LDAP na v1, com papéis concedíveis a grupos do AD; OIDC e SAML em versão posterior (DEC-36).
- **Contas de serviço**: para sistemas externos que disparam fluxos ou leem resultados pela API, com token de escopo restrito, prazo de validade e revogação imediata.
- **Primeiro administrador**: criado só pela CLI local na configuração inicial (UC-07).

**Papéis.** Concedidos por ambiente; uma pessoa pode ter vários. O Auditor existe para separar quem administra de quem fiscaliza.

| Ação | Administrador | Desenvolvedor | Aprovador | Operador | Leitor | Auditor |
| --- | --- | --- | --- | --- | --- | --- |
| Gerenciar usuários, papéis e contas de serviço | Sim | — | — | — | — | — |
| Gerenciar configurações, agentes e retenção | Sim | — | — | — | — | — |
| Criar ou substituir segredos e conexões | Sim | — | — | — | — | — |
| Usar a IDE e salvar versões (desenvolvimento) | — | Sim | — | — | — | — |
| Executar fluxos ou etapas em desenvolvimento | — | Sim | — | Sim | — | — |
| Solicitar promoção | — | Sim | — | — | — | — |
| Aprovar promoção e reverter versão | — | — | Sim | — | — | — |
| Disparar, cancelar e retomar execuções | — | — | — | Sim | — | — |
| Cancelar e retomar as execuções que disparou em desenvolvimento | — | Sim | — | — | — | — |
| Gerenciar agendas | — | — | — | Sim | — | — |
| Ver status e histórico de execuções | Sim | Sim | Sim | Sim | Sim | Sim |
| Ver logs, saídas e artefatos | — | Sim | Sim | Sim | — | — |
| Consultar e exportar a trilha de auditoria | — | — | — | — | — | Sim |
| Ler o texto das versões de fluxos e de tipos de etapa | — | Sim | Sim | — | — | — |
| Ver metadados de segredos e conexões, nunca o valor | Sim | Sim | Sim | — | — | — |
| Consultar o catálogo de bibliotecas, só leitura | Sim | Sim | Sim | — | — | — |
| Ler as configurações do ambiente | Sim | Sim | Sim | Sim | — | — |
| Configurar limites, prioridade padrão e notificações de um fluxo | Sim | — | — | Sim | — | — |
| Gerenciar calendários e feriados | Sim | — | — | — | — | — |
| Consultar, corrigir e limpar o estado persistente | Sim | — | — | — | — | — |
| Gerenciar a lista de destinos de rede permitidos | Sim | — | — | — | — | — |
| Importar pacote de promoção | — | — | Sim | — | — | — |
| Ler métricas e saúde detalhada | Sim | — | — | Sim | — | — |

As dez últimas linhas e a do cancelamento pelo Desenvolvedor foram acrescentadas pela DEC-80 (Especificação da API, seção 3.2), que também dá o nome técnico de cada permissão.

**Regras:**

- Gerir o catálogo de bibliotecas e mudar o modo da instalação não são papéis da aplicação: exigem a CLI local com privilégio do sistema operacional (DEC-23, DEC-35).
- O Leitor vê status e histórico, mas não saídas nem artefatos, que podem conter dados pessoais (padrão provisório).
- O Administrador não lê a trilha de auditoria por padrão; a mesma pessoa só acumula os dois papéis se isso for concedido explicitamente, e a concessão fica auditada.
- Toda recusa de permissão é registrada (RF-020).
- Usuários são da instalação, e papéis são por ambiente. Quem tem o papel Administrador em algum ambiente cria usuários; conceder um papel num ambiente exige ser Administrador nesse ambiente (DEC-80).
- Contas de serviço não recebem papéis. O token delas tem um escopo de permissões por ambiente e por fluxo ou pasta, limitado a disparar execuções, ver status e histórico, ver logs, saídas e artefatos e ler métricas (DEC-80).
- Fluxos ficam organizados em pastas. Papéis podem ser concedidos para o ambiente inteiro ou para uma pasta; quem não tem papel numa pasta não vê seus fluxos, execuções, logs nem artefatos (DEC-37).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-019.1 | Um teste automatizado percorre a matriz inteira e confirma cada permissão e cada recusa, pela API |
| CA-019.2 | Um papel concedido em desenvolvimento não dá acesso à produção no modo Misto |
| CA-019.3 | Após o número configurado de tentativas falhas, a conta é bloqueada e o evento é auditado |
| CA-019.4 | Um token de conta de serviço revogado é recusado imediatamente |
| CA-019.5 | Um token só executa as ações e fluxos do seu escopo |
| CA-019.6 | Não é possível criar o primeiro administrador pela API ou pela interface |
| CA-019.7 | Um operador com papel só na pasta A não lista, não executa e não vê artefatos de fluxos da pasta B |
| CA-019.8 | Um usuário do AD recebe os papéis do seu grupo no login; ao sair do grupo, perde o acesso no login seguinte |
| CA-019.9 | Com o AD indisponível, o administrador local continua conseguindo entrar |

## RF-020 — Auditoria

**Enunciado.** O sistema deve registrar em trilha somente de acréscimo toda ação relevante de segurança, configuração e operação, com autor, momento, alvo e resultado, sem nunca registrar valores secretos.

**Justificativa.** Responsabilização, investigação de incidentes e conformidade das empresas usuárias. Prioridade elevada de P1 para P0, porque vários requisitos aprovados dependem dela (RF-011, RF-024, RF-026, RF-027).

**Eventos registrados:** autenticação (sucesso e falha); mudanças em usuários, papéis e contas de serviço; configurações e retenção; criação, substituição, exclusão e uso de segredos; rotação da chave mestra, troca do protetor, substituição da chave de recuperação e restauração do cofre (ADR-012); rotação das senhas das contas de vaga (ADR-006, DEC-84); alterações no catálogo de bibliotecas; mudança de modo; criação, rotação e exclusão da chave de promoção; cadastro e remoção de origens de promoção; importação de pacotes de promoção, aceita ou recusada, com o motivo (ADR-010); salvamento, promoção, aprovação e reversão de versões; agendas; disparo, cancelamento e retomada de execuções; download de artefatos; e toda permissão recusada.

**Campos de cada registro:** momento (UTC), identidade (pessoa, conta de serviço ou usuário do sistema operacional na CLI local), ação, alvo, ambiente, origem (interface, API, CLI e endereço de rede), resultado (permitido, recusado, falhou) e identificador de correlação.

**Regras:**

- Nenhuma interface permite alterar ou excluir registros; só o expurgo por retenção, que também é registrado.
- Retenção configurável e independente da retenção de execuções.
- Exportação em formato estruturado pelo Auditor.
- Encadeamento por hash entre registros, para evidenciar adulteração direta no banco (P1, padrão provisório).
- Envio contínuo para sistema externo de registro, como syslog ou SIEM (P1, padrão provisório).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-020.1 | Cada tipo de evento listado tem teste que confirma a criação do registro com todos os campos |
| CA-020.2 | Não existe operação na API, na interface ou na CLI que altere ou exclua um registro |
| CA-020.3 | Nenhum registro contém o valor de um segredo, verificado por varredura nos testes |
| CA-020.4 | Uma ação recusada por permissão gera registro com resultado "recusado" |
| CA-020.5 | Ações pela CLI local registram o usuário do sistema operacional que as executou |

## RF-012 — Agente executor

**Enunciado.** O agente deve ser um serviço instalável que se registra no core com identidade própria, pertence a um único ambiente, declara capacidades e vagas, e executa etapas em processos isolados.

**Justificativa.** Separa orquestração de execução e prepara executores heterogêneos, como o desktop da v2 (H-01, DEC-06). Prioridade P0. Depende de RF-004, RF-024 e RF-026.

**Regras:**

- Instalado como serviço Windows, com conta de privilégio mínimo (RNF-004).
- Registro com credencial de máquina emitida pela CLI local do core e revogável a qualquer momento.
- O agente abre a conexão com o core, de modo que não precisa de porta de entrada aberta no seu servidor; o canal é cifrado e autenticado nos dois sentidos (padrão provisório; detalhes em ADR).
- Declara ambiente (fixo), capacidades (versões de Python, navegador; desktop na v2), vagas e versão própria; o core recusa agentes de versão incompatível.
- Monta o ambiente Python de cada tipo de etapa só a partir do catálogo recebido do core (RF-024) e o reaproveita entre execuções.
- Cria um diretório de trabalho por tentativa; ao terminar, envia os artefatos ao core e apaga o diretório.
- Pode ser colocado em drenagem: para de receber etapas, conclui as atuais e então pode ser atualizado ou desligado sem perder execuções.
- O inventário (estado, versão, vagas em uso, etapas atuais, último sinal de vida) fica visível na interface de administração.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-012.1 | Um agente com credencial revogada não consegue mais se conectar nem receber etapas |
| CA-012.2 | Um agente de versão incompatível é recusado com mensagem explícita |
| CA-012.3 | O agente funciona sem nenhuma porta de entrada aberta no seu servidor |
| CA-012.4 | Após cada tentativa, o diretório de trabalho não existe mais no disco do agente |
| CA-012.5 | Um agente em drenagem não recebe etapas novas e conclui as atuais |
| CA-012.6 | Duas etapas simultâneas no mesmo agente não leem os arquivos uma da outra |

## RF-013 — Automação de navegador

**Enunciado.** Etapas Python devem poder automatizar navegadores com Playwright, com contexto de navegador isolado por tentativa e evidências de execução guardadas como artefatos.

**Justificativa.** Automação de interfaces web é uma das três modalidades do projeto (O-05). Prioridade P0. Depende de RF-012 e RF-024.

**Regras:**

- O Playwright e os binários dos navegadores entram no catálogo homologado e são instalados só pela CLI do core, como qualquer biblioteca (DEC-23).
- Cada tentativa recebe um contexto de navegador novo (perfil, cookies, cache, downloads), descartado ao fim.
- Reaproveitar uma sessão autenticada entre execuções só é possível se o fluxo declarar isso; o estado da sessão é tratado como segredo e guardado no cofre, porque cookies de sessão equivalem a credenciais.
- Em falha, a captura de tela da página é salva automaticamente. O rastro completo de execução é opcional por etapa; vídeo fica para P1.
- Arquivos baixados pelo navegador vão para o diretório da tentativa e podem virar artefatos.
- Cada navegador aberto ocupa uma vaga com capacidade "navegador" no agente (RF-008).
- Na v1, navegadores executam só em segundo plano; janela visível chega com a sessão interativa do executor desktop da v2 (DEC-38).

**Evidências e privacidade.** Capturas e rastros podem mostrar dados pessoais e senhas digitadas; seguem a retenção e as permissões de artefatos (RF-010, RF-019), e o rastro omite os valores de segredos entregues à etapa.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-013.1 | O cenário de demonstração web executa no agente sem intervenção humana |
| CA-013.2 | Duas execuções simultâneas do mesmo fluxo não compartilham cookies nem sessão |
| CA-013.3 | Uma falha em etapa de navegador gera captura de tela visível na IDE e na interface de operação |
| CA-013.4 | Um navegador que não está no catálogo não pode ser usado |
| CA-013.5 | Uma sessão reaproveitada só é entregue a fluxos autorizados no cofre |

## RF-014 — Biblioteca padrão de etapas

**Enunciado.** O projeto deve fornecer tipos de etapa oficiais para HTTP/REST, SQL, arquivos, CSV/Excel e envio de e-mail, versionados, documentados e testados com dublês das integrações.

**Justificativa.** Cobre as operações mais frequentes da referência sem exigir código do desenvolvedor, e serve de exemplo de uso do contrato (RF-004). Prioridade P0.

| Tipo de etapa | Capacidades da v1 | Regras de segurança |
| --- | --- | --- |
| HTTP/REST | Métodos GET, POST, PUT, PATCH, DELETE; cabeçalhos; autenticação nenhuma, básica, token e OAuth 2 client credentials; corpo JSON, formulário, multipart e arquivo; resposta para saídas, tabela ou artefato | Validação de certificado TLS ligada por padrão; desligá-la exige opção explícita e gera aviso no log |
| SQL (banco externo) | Consulta que gera tabela; comando que devolve linhas afetadas; conexão do cofre; SQL Server e PostgreSQL na v1 (DEC-40) | Só parâmetros vinculados; montar SQL concatenando valores de entrada não é suportado |
| SQL local | Consulta SQL sobre as tabelas produzidas por etapas anteriores da mesma execução, e sobre tabelas persistentes do fluxo quando declaradas (RF-028) | Acesso restrito ao armazenamento da própria execução e do próprio fluxo |
| Arquivos | Copiar, mover, excluir, listar, compactar e extrair ZIP, ler e gravar texto com codificação (RNF-008), calcular hash | Fora do diretório da tentativa, só em caminhos permitidos por configuração do ambiente, inclusive compartilhamentos de rede |
| CSV e Excel | Ler e gravar CSV (delimitador, aspas, codificação, cabeçalho) e XLSX (planilha por nome ou posição, intervalo) | Arquivos protegidos por senha usam segredo do cofre |
| E-mail | Envio por SMTP com TLS ou STARTTLS e autenticação; corpo texto ou HTML; anexos a partir de artefatos; vários destinatários | Credencial SMTP só pelo cofre |

**Fora da v1, com caminho alternativo:** leitura de caixa de e-mail, SFTP e FTP, execução de comandos no servidor e formato XLS antigo. Até virarem etapas oficiais, o desenvolvedor pode implementá-los em Python com bibliotecas do catálogo. Bancos externos suportados na v1: SQL Server e PostgreSQL; Oracle e MySQL em seguida (DEC-40).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-014.1 | Cada tipo de etapa tem documentação com exemplo e testes com dublês das integrações |
| CA-014.2 | Uma requisição HTTP a servidor com certificado inválido falha, salvo opção explícita |
| CA-014.3 | Um valor de entrada com conteúdo de injeção de SQL é tratado como dado, nunca como comando |
| CA-014.4 | Uma operação de arquivo fora dos caminhos permitidos é recusada como erro permanente |
| CA-014.5 | CSV e XLSX gravados e relidos preservam valores, tipos e codificação |

## RF-022 — Calendários de dias úteis e feriados

**Enunciado.** O sistema deve manter calendários nomeados por ambiente, com dias úteis da semana e feriados, usados por agendas e consultáveis por expressões de fluxo.

**Justificativa.** Elevado a P0 pela DEC-30: processos corporativos no Brasil dependem de dias úteis. Depende de RF-007.

**Regras:**

- Cada calendário define os dias da semana úteis e uma lista de feriados com data e nome, editável e importável por arquivo.
- O projeto fornece uma semente opcional de feriados nacionais brasileiros, inclusive os móveis; feriados estaduais e municipais ficam a cargo da empresa (padrão provisório).
- Agendas podem usar: só dias úteis; N-ésimo dia útil do mês; último dia útil do mês.
- Quando o disparo cai em dia não útil, a agenda escolhe pular, antecipar para o dia útil anterior ou adiar para o seguinte.
- Expressões de fluxo podem perguntar se uma data é dia útil e qual o próximo ou anterior.
- Alterações em calendários são auditadas (RF-020).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-022.1 | Uma agenda "5º dia útil" dispara na data correta em meses com feriado nos primeiros dias |
| CA-022.2 | Cada política para dia não útil (pular, antecipar, adiar) tem teste com a data esperada |
| CA-022.3 | A semente nacional calcula corretamente os feriados móveis de pelo menos dez anos de teste |
| CA-022.4 | Incluir um feriado recalcula as próximas execuções afetadas |

## RF-028 — Estado persistente entre execuções (novo)

**Enunciado.** Um fluxo pode, opcionalmente, gravar e reler dados entre execuções: variáveis persistentes (chave e valor) e tabelas persistentes. Fluxos que não declaram estado persistente não têm nenhum.

**Justificativa.** Algumas automações precisam lembrar o que fizeram (ex.: último registro processado, comparação com a execução anterior); outras não (DEC-41). Cobre as variáveis globais e a comparação entre execuções da referência. Prioridade: variáveis P0, tabelas P1 (DEC-42).

| Mecanismo | Escopo | Quem grava | Armazenamento |
| --- | --- | --- | --- |
| Variável persistente do fluxo | Um fluxo em um ambiente | Etapas do próprio fluxo | Banco da plataforma (valores pequenos) |
| Variável persistente global | Um ambiente | Fluxos autorizados na declaração da variável | Banco da plataforma (valores pequenos) |
| Tabela persistente do fluxo | Um fluxo em um ambiente | Etapas do próprio fluxo | Um SQLite por fluxo e ambiente, fora do banco da plataforma |

**Regras:**

- Estado persistente pertence ao ambiente: valores gravados em desenvolvimento nunca vão para produção, e não viajam no pacote de promoção.
- Leituras e gravações são atômicas. Além de gravar, há operação condicional ("grava só se o valor atual for X"), para que execuções paralelas do mesmo fluxo não sobrescrevam umas às outras sem perceber.
- Uma gravação é um efeito externo: a etapa que grava estado deve declarar se é idempotente (DEC-22), porque uma retentativa pode gravar de novo.
- Valores têm tamanho máximo; volumes maiores vão para tabelas persistentes.
- Estado persistente não guarda segredos (RF-011).
- Administradores podem consultar, corrigir e limpar o estado pela interface; toda alteração manual é auditada (RF-020).
- Configurações (RF-010) continuam somente leitura para fluxos; variáveis persistentes são o mecanismo gravável.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-028.1 | Um fluxo sem declaração de estado persistente não consegue gravar estado |
| CA-028.2 | Um valor gravado por uma execução é lido pela execução seguinte do mesmo fluxo e ambiente |
| CA-028.3 | Uma gravação condicional com valor esperado desatualizado falha sem alterar o valor |
| CA-028.4 | Um fluxo fora da lista de autorizados não grava uma variável global |
| CA-028.5 | Valores de desenvolvimento não aparecem em produção no modo Misto |
| CA-028.6 | Uma correção manual de valor pelo administrador gera registro de auditoria |

## RF-015 — Monitoramento, histórico e notificações

**Enunciado.** O sistema deve mostrar o estado das execuções em tempo real, manter histórico pesquisável com logs e evidências, e notificar responsáveis quando um fluxo falhar.

**Justificativa.** Sustenta o diagnóstico de falhas (UC-05) e cobre status em tempo real, logs, estatísticas e e-mail em erro da referência. Prioridade P0. Depende de RF-019 e RF-023.

**Capacidades:**

- **Tempo real**: cada transição de estado (RF-023) chega à interface em até 5 segundos (meta proposta), sem recarregar a página.
- **Painel de operação**: execuções em andamento; fila com posição e motivo da espera (ex.: sem vaga, capacidade ausente); falhas recentes; estado dos agentes.
- **Histórico**: filtros por fluxo, pasta, estado, período, origem do disparo (agenda, manual, API) e ambiente.
- **Detalhe da execução**: diagrama somente leitura do fluxo com o estado de cada etapa (DEC-44), tentativas, durações, logs, saídas e artefatos, conforme permissões. Um resultado que chegou depois que a tentativa foi reatribuída, e por isso foi recusado (RF-009), aparece no detalhe da tentativa com o horário de recebimento (DEC-59).
- **Logs**: acompanhamento ao vivo, filtro por nível e busca por texto.
- **Métricas**: execuções por estado e período, duração média, taxa de falha por fluxo, tamanho da fila e uso de vagas; expostas também em formato aberto para ferramentas externas de monitoramento.
- **Notificações**: por fluxo, e-mail para usuários ou grupos em falha, expiração ou disparo de agenda perdido, sem exigir etapas no fluxo (DEC-43, P0).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-015.1 | Em teste de carga de referência, 95% das transições aparecem na interface em até 5 segundos |
| CA-015.2 | Uma execução na fila mostra a posição e o motivo da espera |
| CA-015.3 | Cada filtro do histórico tem teste com o resultado esperado |
| CA-015.4 | Um usuário sem papel na pasta não recebe eventos em tempo real de fluxos dela |
| CA-015.5 | Uma falha configurada para notificar gera e-mail com fluxo, execução, etapa e link para o detalhe, sem dados das saídas |
| CA-015.6 | As métricas expostas batem com os números do histórico no mesmo período |
| CA-015.7 | Um resultado recusado por ter chegado depois da reatribuição da tentativa aparece no detalhe da tentativa, com o horário de recebimento |

## RF-016 — Interface web

**Enunciado.** A interface web deve ser uma aplicação estática que usa exclusivamente a API pública (RF-017), organizada em áreas de Operação, Desenvolvimento, Administração e Auditoria, exibidas conforme os papéis do usuário.

**Justificativa.** É o único ponto de interação das pessoas com a plataforma (DEC-08, DEC-10). Usar só a API pública garante que tudo o que a interface faz também possa ser automatizado e testado. Prioridade P0.

| Área | Conteúdo | Papéis |
| --- | --- | --- |
| Operação | Painel, execuções, histórico, agendas, disparo manual | Operador, Leitor, Aprovador |
| Desenvolvimento | IDE web (RF-025), catálogo de bibliotecas em leitura, promoções | Desenvolvedor, Aprovador |
| Administração | Usuários, papéis, pastas, segredos, conexões, configurações, calendários, agentes, retenção, estado persistente | Administrador |
| Auditoria | Trilha de auditoria e exportação | Auditor |

**Regras:**

- Esconder uma ação na tela é conveniência; a permissão é sempre verificada na API.
- Todos os textos externalizados para tradução; v1 publicada em pt-BR (DEC-15). Datas e horas no fuso do usuário, com o fuso indicado.
- Sessão em cookie protegido contra leitura por script, enviado só por canal cifrado e restrito ao próprio site; proteção contra CSRF; política de segurança de conteúdo restritiva; nenhum segredo guardado no navegador.
- Navegadores suportados: versões atuais de Edge, Chrome e Firefox (padrão provisório).
- Uso em desktop; telas de celular fora da v1 (padrão provisório).
- Meta de acessibilidade WCAG 2.2 nível AA (RNF-013).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-016.1 | Uma varredura do código da interface não encontra chamadas fora da especificação pública da API |
| CA-016.2 | Um usuário que força a chamada de uma ação oculta pela interface recebe recusa da API |
| CA-016.3 | Nenhum texto visível está fixo no código, verificado por teste automatizado |
| CA-016.4 | O cabeçalho de política de segurança de conteúdo bloqueia scripts de origem externa |
| CA-016.5 | As telas principais passam na verificação automática de acessibilidade sem erros críticos |

## RF-017 — API HTTP

**Enunciado.** Toda operação de domínio deve estar disponível em uma API HTTP pública, versionada e descrita em especificação legível por máquina, usada pela interface web, pela CLI e por sistemas externos.

**Justificativa.** Ponto único de controle de acesso e auditoria (DEC-08) e meio de integração com outros sistemas, como o disparo e a leitura de resultados pela API da referência. Prioridade P0. Depende de RF-019 e RF-020.

**Regras:**

- Não existem rotas privadas: interface e CLI usam a mesma especificação publicada.
- A especificação é validada contra a implementação a cada mudança no CI.
- Versão explícita da API; mudanças incompatíveis só em nova versão, com período de descontinuação publicado (RNF-011).
- Autenticação por sessão (interface) ou token (CLI e contas de serviço).
- Erros em formato estruturado com código, mensagem e identificador de correlação; nunca detalhes internos ou rastros de pilha.
- Listas com paginação e filtros.
- Disparos de execução aceitam chave de idempotência: o mesmo disparo repetido por falha de rede gera uma única execução.
- Sistemas externos podem disparar um fluxo com parâmetros, consultar o estado e ler saídas, dentro do escopo do token.
- Eventos em tempo real por canal de notificação da própria API (RF-015).
- Limite de taxa por identidade, para proteger o core (P1, padrão provisório).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-017.1 | A especificação publicada e a implementação são verificadas uma contra a outra no CI, e a divergência falha o build |
| CA-017.2 | Dois disparos com a mesma chave de idempotência geram uma única execução |
| CA-017.3 | Nenhuma resposta de erro contém rastro de pilha ou caminho interno |
| CA-017.4 | Um sistema externo com token restrito a um fluxo dispara e lê o resultado só desse fluxo |
| CA-017.5 | Uma rota descontinuada continua funcionando até a data publicada e avisa o cliente na resposta |

## RF-018 — CLI

**Enunciado.** A CLI deve oferecer dois grupos de comandos: operações de domínio, que usam a API com as mesmas permissões e auditoria da interface; e administração local, executável apenas no servidor do core por usuário administrador do sistema operacional, com um grupo próprio para o servidor do agente (DEC-84). Os comandos locais chegam ao core e ao agente pelo canal da ADR-013 (DEC-85).

**Justificativa.** Concretiza a DEC-08 e é o único caminho para operações sensíveis (DEC-23, DEC-26, DEC-35). Prioridade P0.

| Grupo | Comandos da v1 |
| --- | --- |
| Domínio (via API) | Entrar e sair; listar e validar fluxos; publicar no desenvolvimento a partir do SDK local; disparar, cancelar e retomar execuções; consultar estado e logs; exportar versões |
| Administração local | Configuração inicial (modo, primeiro administrador, certificado TLS); catálogo de bibliotecas e navegadores; emissão e revogação de credenciais de agentes; rotação da chave mestra, chave de recuperação do cofre (criação na configuração inicial e substituição), troca do protetor da chave mestra e restauração do cofre (ADR-012); chave de promoção (criação, rotação e exportação da chave pública, ADR-010); origens de promoção (cadastro com conferência da impressão digital, listagem e remoção, ADR-010); mudança de modo; ativar ou desativar autoaprovação; backup e restauração; diagnóstico |
| Administração local do agente (no servidor do agente, DEC-84) | Rotação das senhas das contas de vaga (ADR-006, Q-06.5); diagnóstico do agente |

**Regras:**

- Saída legível por pessoas ou estruturada (JSON) para scripts, e códigos de saída documentados.
- Modo não interativo para todos os comandos, exceto a configuração inicial.
- Segredos nunca são aceitos como argumento de linha de comando, que fica no histórico do terminal; só por digitação oculta ou entrada padrão.
- Nenhum comando imprime valores de segredos.
- Comandos de administração local registram na auditoria o usuário do sistema operacional (CA-020.5).
- Backup consistente cobre banco da plataforma, armazenamento de execuções e estado, e cofre cifrado; a restauração tem procedimento documentado e testado.

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-018.1 | Comandos de administração local falham quando executados fora do servidor do core ou sem privilégio de administrador do sistema |
| CA-018.2 | Comandos de domínio respeitam a mesma matriz de permissões da API (CA-019.1) |
| CA-018.3 | Tentar passar segredo como argumento é recusado com orientação de uso correto |
| CA-018.4 | Um backup restaurado em servidor limpo, com o arquivo de recuperação do cofre e a frase secreta (ADR-012), reproduz fluxos, versões, histórico e segredos |
| CA-018.5 | Todo comando com saída estruturada produz JSON válido e documentado |

## Requisitos não funcionais (revisão)

Os RNF do Relatório de Descoberta foram revisados à luz das decisões DEC-19 a DEC-44, e seis foram acrescentados (RNF-015 a RNF-020). As metas numéricas ficaram abertas até a medição da PoC-01 (DP-18) e foram fixadas pela DEC-70 (RNF-014). Estado: Aprovado em 20/10/2026 (ver tabela de estados em Convenções e glossário).

| ID | Requisito | Critério verificável | Prio. |
| --- | --- | --- | --- |
| RNF-001 | Core e agente em Windows Server 2019, 2022 e 2025 (DEC-45); uma versão deixa de ser suportada quando a Microsoft encerra seu suporte estendido; código dependente do Windows isolado em módulos próprios | Testes de instalação e execução no CI no Windows Server 2022 e 2025; o 2019 continua suportado, sem testes automatizados (DEC-87); nenhuma chamada específica do Windows fora dos módulos de plataforma | P0 |
| RNF-002 | Todo acesso autenticado e autorizado; única exceção: a verificação de vida do core, que só devolve o estado (DEC-80); TLS 1.2 ou superior em todo tráfego de rede; sessão expira por inatividade configurável | Teste percorre todos os endpoints sem credencial e espera recusa, exceto a verificação de vida; varredura confirma ausência de TLS antigo | P0 |
| RNF-003 | Nenhum segredo em texto claro em arquivo de configuração, log, resposta ou navegador; a configuração do próprio core usa armazenamento protegido do sistema operacional | Varredura de configuração, logs e respostas de teste não encontra segredos conhecidos | P0 |
| RNF-004 | O core nunca executa código de etapa; etapas rodam só em agentes, em processo por tentativa, conta de privilégio mínimo, limites de CPU, memória e tempo, e diretório próprio | Etapa maliciosa de teste não lê arquivos de outra tentativa, do agente nem do core, e é encerrada ao exceder limites | P0 |
| RNF-005 | Estado persistido antes de confirmar cada transição; comandos idempotentes; tempo limite em toda chamada externa; encerramento gracioso | Testes de falha injetada (core, agente, rede) dos RF-009 e RF-017 passam | P0 |
| RNF-006 | Logs estruturados com identificadores de execução, etapa e tentativa; métricas em formato aberto; verificação de saúde do core e dos agentes | Uma execução é rastreável de ponta a ponta pelo identificador de correlação | P0 |
| RNF-007 | Datas armazenadas em UTC; fusos nomeados nas agendas e na exibição | Testes de viradas de horário de verão (CA-007.3) passam | P0 |
| RNF-008 | Leitura e gravação em UTF-8 com e sem BOM, ISO-8859-1, Windows-1252 e ASCII | Arquivos de teste em cada codificação fazem ida e volta sem perda | P0 |
| RNF-009 | Testes automatizados obrigatórios: unidade, integração, conformidade do contrato de etapa, falhas injetadas e segurança; cobertura mínima definida no plano de testes | CI bloqueia a entrega do marco quando um tipo de teste falha ou a cobertura cai abaixo da meta; em cada PR, as mesmas verificações rodam localmente no Linux (DEC-90) | P0 |
| RNF-010 | Instalador do core e do agente; atualização com drenagem, sem perder execuções; backup automático antes de migrar o banco; migrações só para frente, com retorno pela restauração | Atualização em ambiente de teste com execuções em andamento termina sem perda nem duplicação | P0 |
| RNF-011 | Versionamento semântico do produto, da API e do contrato de etapa; sem garantia de compatibilidade nas versões 0.x; a partir da 1.0, recurso descontinuado funciona por pelo menos duas versões menores e seis meses (DEC-46) | Política publicada; teste de compatibilidade entre versões do contrato | P0 |
| RNF-012 | Cadeia de suprimentos: dependências fixadas com hash; SBOM por release; licenças compatíveis com Apache-2.0; varredura de vulnerabilidades e de segredos no CI; releases assinadas e build reproduzível | CI falha com licença incompatível, vulnerabilidade crítica ou segredo no código; assinatura verificável em cada release | P0 |
| RNF-013 | Acessibilidade WCAG 2.2 nível AA na interface | Verificação automática sem erros críticos e revisão manual das telas principais | P1 |
| RNF-014 | Capacidade (valores finais da PoC-01, DEC-70): até 200 fluxos publicados por ambiente e 20 execuções simultâneas sustentadas sem degradação; latências p95: despacho com vaga livre até 2 s, disparo de agenda até 5 s após o horário, eventos até 5 s, leituras da API até 500 ms; memória do core estável em 24 h. Meta válida em um único servidor com core e agente (DEC-49), no servidor de referência de 16 vCPU e 32 GB para a carga mista com ciclo de trabalho de cerca de 40% (DEC-64); o guia de dimensionamento do relatório da PoC-01 dá os valores para outras cargas e servidores. O limite global de concorrência padrão do instalador é de 1,25 execução por vCPU, até 20, ajustável, com alerta quando a CPU passa de 85% de forma sustentada (DEC-63) | Teste de carga no CI noturno: 200 fluxos publicados e 200 disparos no mesmo minuto; a fila absorve, 20 executam em paralelo, nenhum disparo é perdido ou duplicado e as latências ficam dentro das metas; teste de 24 h sem crescimento contínuo de memória. Antes da 1.0, o teste roda no servidor de referência (DEC-67) | P0 |
| RNF-015 | Backup e restauração de banco, armazenamentos de execução e estado, e cofre, com procedimento testado; RPO e RTO definidos por cada empresa | CA-018.4 passa; documentação explica como atingir RPO e RTO escolhidos | P0 |
| RNF-016 | Privacidade (LGPD): retenção configurável, apagamento definitivo, mascaramento de segredos, auditoria de downloads de artefatos, minimização de dados em logs e notificações | Testes CA-010.5, CA-015.5 e CA-020.1 passam; guia de privacidade publicado | P0 |
| RNF-017 | Internacionalização da interface e da documentação de uso, com pt-BR na v1 (DEC-15) | Nenhum texto visível fixo no código (CA-016.3) | P0 |
| RNF-018 | Documentação como código, versionada com cada release: instalação, operação, desenvolvimento de fluxos e etapas, API, ADRs e guia de contribuição | Cada requisito aprovado tem documentação de uso associada na matriz de rastreabilidade | P0 |
| RNF-019 | Análise estática, formatação automática e verificação de tipos obrigatórias no CI; toda mudança integrada por pull request | CI bloqueia a entrega do marco quando uma dessas verificações falha; em cada PR, elas rodam localmente no Linux (DEC-90) | P0 |
| RNF-020 | Arquitetura modular com dependências explícitas entre módulos; nenhum módulo acessa o armazenamento interno de outro diretamente | Verificação automática de dependências entre módulos no CI | P1 |

## RF-029 — Controle de saída de rede (novo)

**Enunciado.** As tentativas de etapa só podem abrir conexões de rede para destinos permitidos na configuração do ambiente; conexões a outros destinos são bloqueadas e registradas.

**Justificativa.** O modelo de ameaças mostrou que uma etapa autorizada a usar um segredo pode enviá-lo para fora pela rede, e que o isolamento por processo não impede isso (T-03). Prioridade P1, aprovada pela DEC-53; enquanto não existir, a documentação deve avisar explicitamente sobre esse risco.

**Regras:**

- Lista de destinos permitidos por ambiente (nome de host, endereço, porta), opcionalmente restringida por fluxo.
- Aplicação no nível do sistema operacional, por conta de vaga do agente; o mecanismo é a regra do Firewall do Windows por conta de vaga da ADR-006 (DEC-75).
- Etapas de navegador costumam precisar de muitos destinos: a lista pode ser ampla, mas fica explícita e auditada.
- Toda conexão bloqueada é registrada com execução, etapa e destino (RF-020).

**Critérios de aceitação:**

| ID | Critério |
| --- | --- |
| CA-029.1 | Uma etapa que tenta conectar a destino fora da lista é bloqueada e o bloqueio é auditado |
| CA-029.2 | Uma etapa conecta normalmente a destino permitido |
| CA-029.3 | Alterar a lista exige papel de administrador e é auditado |

## Matriz de rastreabilidade

Cada requisito aprovado está ligado a casos de uso, decisões, critérios de aceitação (que viram testes), componentes e documentação. A coluna de componentes segue a topologia da Arquitetura v0 (H-01). A coluna Marco dá o marco do Plano de entregas que implementa o requisito (DEC-83); com setas, o primeiro marco entrega a parte inicial e o último fecha o requisito. A Estratégia de testes usa essa coluna para saber quais critérios de aceitação já são obrigatórios (DEC-82).

Siglas de documentação: GD = guia de desenvolvimento; GO = guia de operação; GA = guia de instalação e administração; RA = referência da API; GS = guia de segurança e privacidade.

### Requisitos funcionais

| Req. | Casos de uso | Decisões | Critérios | Componentes | Docs | Marco |
| --- | --- | --- | --- | --- | --- | --- |
| RF-001 | UC-01, UC-02 | DEC-02, DEC-19, DEC-73 (ADR-005) | CA-001.1 a 6 | Core, IDE, SDK, CLI | GD | M1 → M4 |
| RF-002 | UC-01 | DEC-19, DEC-20, DEC-58 | CA-002.1 a 6 | Core | GD | M4 |
| RF-003 | UC-05 | DEC-22 | CA-003.1 a 6 | Core, Agente | GD, GO | M4 |
| RF-004 | UC-01 | DEC-05, DEC-13 | CA-004.1 a 7 | Agente, SDK | GD | M1 → M6 |
| RF-005 | UC-01 | DEC-25 | CA-005.1 a 4 | SDK, CLI | GD | M6 |
| RF-007 | UC-04 | DEC-29, DEC-32 | CA-007.1 a 6 | Core, Web | GO | M5 |
| RF-008 | UC-03 | DEC-24 | CA-008.1 a 7 | Core | GO, GA | M1 → M4 |
| RF-009 | UC-08 | DEC-21, DEC-22 | CA-009.1 a 6 | Core, Agente | GO, GA | M1 → M4 |
| RF-010 | UC-01, UC-05 | DEC-33, DEC-39 | CA-010.1 a 6 | Core, Agente | GD, GS | M4 |
| RF-011 | UC-06 | DEC-31, DEC-34, DEC-81 (ADR-012) | CA-011.1 a 6 | Core, Agente, CLI | GA, GS | M2 |
| RF-012 | UC-07 | DEC-06, DEC-26 | CA-012.1 a 6 | Agente, CLI | GA | M1 → M2 |
| RF-013 | UC-01, UC-05 | DEC-38 | CA-013.1 a 5 | Agente | GD | M3 → M6 |
| RF-014 | UC-01 | DEC-39, DEC-40 | CA-014.1 a 5 | Etapas oficiais | GD | M6 |
| RF-015 | UC-05 | DEC-43, DEC-44, DEC-59 | CA-015.1 a 7 | Core, Web | GO | M3 → M5 |
| RF-016 | UC-03 a UC-06, UC-09 | DEC-10, DEC-15 | CA-016.1 a 5 | Web | GO | M3 → M5 |
| RF-017 | UC-02, UC-03 | DEC-08 | CA-017.1 a 5 | Core (API) | RA | M3 em diante |
| RF-018 | UC-02, UC-07 | DEC-08, DEC-23, DEC-35, DEC-77, DEC-81, DEC-84, DEC-85 (ADR-013) | CA-018.1 a 5 | CLI | GA | M2 → M3 → M8 |
| RF-019 | Todos | DEC-27, DEC-36, DEC-37, DEC-80 | CA-019.1 a 9 | Core, Web | GA, GS | M3 → M7 |
| RF-020 | UC-09 | DEC-35, DEC-77, DEC-81, DEC-84 | CA-020.1 a 5 | Core, CLI | GA, GS | M3 → M7 |
| RF-022 | UC-04 | DEC-30 | CA-022.1 a 4 | Core, Web | GO | M5 |
| RF-023 | UC-05 | DEC-21, DEC-57 | CA-023.1 a 3 | Core | RA, GO | M1 → M3 |
| RF-024 | UC-01, UC-07 | DEC-23 | CA-024.1 a 7 | CLI, Core, Agente | GA | M6 |
| RF-025 | UC-01 | DEC-25, DEC-28 | CA-025.1 a 6 | IDE, Web, Core | GD | M6 |
| RF-026 | UC-07 | DEC-26, DEC-35 | CA-026.1 a 4 | Core, CLI | GA | M7 |
| RF-027 | UC-02 | DEC-27, DEC-28, DEC-32, DEC-53, DEC-77 | CA-027.1 a 5 | Core, IDE, CLI | GD, GO | M7 |
| RF-028 | UC-01 | DEC-41, DEC-42 | CA-028.1 a 6 | Core, Agente | GD | M4 |
| RF-029 | UC-01, UC-05 | DEC-53, DEC-75 (ADR-006) | CA-029.1 a 3 | Agente, Core | GA, GS | M2 (mecanismo) → M7 |

Acréscimo de 20/10/2026: RF-029 (linha acima, com a DEC-75 acrescentada pela ADR-006). As alterações de RF-010, RF-024 e RF-027 pela DEC-53 mantêm as linhas acima.

Acréscimo de 31/10/2026: a ADR-010 (DEC-77) alterou o RF-018 (comandos da chave e das origens de promoção) e o RF-020 (eventos da chave, das origens e das importações); as linhas de RF-018, RF-020 e RF-027 citam a DEC-77.

Acréscimo de 03/11/2026: a Especificação da API (DEC-80) alterou o RF-019 (onze linhas da matriz de permissões, criação de usuários, concessão de papéis e escopo das contas de serviço) e o RNF-002 (exceção da verificação de vida); a linha do RF-019 cita a DEC-80, e o CA-019.1 percorre a matriz pela permissão declarada em cada operação do OpenAPI.

Acréscimo de 03/11/2026: a ADR-012 (DEC-81) decidiu o mecanismo do cofre do RF-011 e alterou o RF-018 (comandos da chave de recuperação, do protetor e da restauração do cofre) e o RF-020 (eventos correspondentes); as linhas de RF-011, RF-018 e RF-020 citam a DEC-81.

Acréscimo de 04/11/2026: a Revisão de coerência da Etapa 7 (DEC-84) alterou o RF-018 (grupo de administração local do agente), o RF-020 (rotação das senhas de vaga) e o CA-018.4 (restauração com o arquivo de recuperação), e passou o RF-023 a M1 → M3; a ADR-013 (DEC-85) decidiu o canal dos comandos locais do RF-018. As linhas de RF-018, RF-020 e RF-023 citam essas decisões.

### Requisitos não funcionais

| Req. | Requisitos que sustenta | Componentes | Verificação | Marco |
| --- | --- | --- | --- | --- |
| RNF-001 | Todos | Core, Agente, CLI | Testes de instalação no Windows Server 2022 e 2025 no CI; 2019 sem testes automatizados (DEC-87) | M0 em diante |
| RNF-002 | RF-016, RF-017, RF-019 | Core, Web | Teste de endpoints sem credencial; varredura de TLS | M3 em diante |
| RNF-003 | RF-011, RF-018 | Todos | Varredura de segredos em logs, respostas e configuração | M3 em diante |
| RNF-004 | RF-004, RF-012, RF-025 | Agente | Etapa maliciosa de teste; suíte de contenção da ADR-006 (DEC-75) | M2 |
| RNF-005 | RF-009, RF-017 | Core, Agente | Testes de falha injetada | M1 em diante |
| RNF-006 | RF-015 | Core, Agente | Rastreio ponta a ponta por correlação | M5 |
| RNF-007 | RF-007, RF-022 | Core | CA-007.3 | M5 |
| RNF-008 | RF-014 | Etapas oficiais | Testes de ida e volta por codificação | M6 |
| RNF-009 | Todos | CI | Bloqueio de integração no CI | M0 em diante |
| RNF-010 | RF-012, RF-018 | Core, Agente, CLI | Teste de atualização com execuções em andamento | M3 → M8 |
| RNF-011 | RF-004, RF-017 | Core, SDK | Testes de compatibilidade de versões | M3 em diante |
| RNF-012 | RF-024 | CI, releases | Licenças, vulnerabilidades, segredos e assinatura no CI | M0 → M8 |
| RNF-013 | RF-016, RF-025 | Web, IDE | Verificação automática e revisão manual | M3 → M8 |
| RNF-014 | RF-008, RF-012, RF-013 | Core, Agente | Teste de carga no CI noturno; servidor de referência antes da 1.0 (DEC-67, DEC-70) | M1 (medição) → M8 |
| RNF-015 | RF-018 | Core, CLI | CA-018.4 | M3 → M8 |
| RNF-016 | RF-010, RF-013, RF-015, RF-020 | Core, Agente | CA-010.5, CA-015.5, CA-020.1 | M4 → M8 |
| RNF-017 | RF-016 | Web, IDE | CA-016.3 | M3 em diante |
| RNF-018 | Todos | Repositório | Verificação desta matriz a cada release | M8 |
| RNF-019 | Todos | CI | Bloqueio de integração no CI | M0 em diante |
| RNF-020 | Todos | Core | Verificação de dependências entre módulos no CI | M0 em diante |

**Lacunas conhecidas.** Nenhuma na coluna de componentes: ela segue a topologia da Arquitetura v0, e a H-01 foi confirmada (DEC-84). Os marcos de implementação estão na coluna Marco (DEC-83), e os critérios de cada marco nos critérios de saída do Plano de entregas.

## Questões para aprovação

As seis questões da primeira rodada foram respondidas em 20/10/2026 (DEC-19 a DEC-24); Q-09 e Q-10 foram respondidas em seguida (DEC-27, DEC-28). As questões da segunda rodada (Q-08, Q-11, Q-12, Q-13) seguiram as recomendações (DEC-29 a DEC-32). Q-14 e Q-15 seguiram as recomendações (DEC-36, DEC-37). Q-16 e Q-17 foram respondidas (DEC-38 a DEC-40); Q-18 virou o RF-028 (DEC-41). Q-19 seguiu a recomendação (DEC-42). Q-20 e Q-21 seguiram as recomendações (DEC-43, DEC-44). Q-22 e Q-23 foram respondidas (DEC-45, DEC-46). Cada resposta será registrada como decisão e os requisitos afetados passarão a **Aprovado**.

| ID | Questão | Resposta ou recomendação | Afeta |
| --- | --- | --- | --- |
| Q-22 | Quais versões de Windows Server o core e o agente suportam na v1? | 2019, 2022 e 2025 (DEC-45); a 2019 sai do suporte com o fim do suporte estendido da Microsoft, em 9 de janeiro de 2029 | RNF-001 |
| Q-23 | Qual a política de descontinuação? | Sem garantia nas versões 0.x; a partir da 1.0, pelo menos duas versões menores e seis meses (DEC-46) | RNF-011 |
| Q-20 | Notificação nativa por e-mail em falha na v1? | Sim, P0 (DEC-43) | RF-015 |
| Q-21 | Diagrama somente leitura do fluxo na v1? | Sim, versão simples (DEC-44) | RF-015, RF-016 |
| Q-19 | Variáveis persistentes P0 e tabelas P1; globais graváveis só por fluxos autorizados? | Sim (DEC-42) | RF-028 |
| Q-18 | Dados persistentes entre execuções? | Funcionalidade opcional por fluxo, incluindo variáveis globais persistentes (DEC-41, RF-028) | RF-010, RF-028 |

| ID | Questão | Resposta ou recomendação | Afeta |
| --- | --- | --- | --- |
| Q-16 | Navegador com janela visível (não apenas em segundo plano) entra na v1? | Não; só segundo plano na v1 (DEC-38). Risco aceito: alguns sites bloqueiam navegadores em segundo plano | RF-013 |
| Q-17 | Quais bancos de dados a etapa SQL suporta na v1? | Bancos externos: SQL Server e PostgreSQL na v1; Oracle e MySQL em seguida (DEC-40). Dados intermediários: SQLite por execução, fora do banco da plataforma (DEC-39) | RF-014 |
| Q-14 | Autenticação corporativa na v1? | Active Directory via LDAP; OIDC e SAML depois (DEC-36) | RF-019 |
| Q-15 | Acesso restrito por grupo de fluxos na v1? | Sim, por pastas (DEC-37) | RF-019 |
| Q-02 | Só construções estruturadas, sem saltos arbitrários? | Sim (DEC-19) | RF-002 |
| Q-03 | Subfluxo na v1? | Sim, P0, síncrono, com profundidade máxima (DEC-20) | RF-002 |
| Q-04 | Retomada manual a partir da etapa que falhou na v1? | Sim, P0 (DEC-21) | RF-009 |
| Q-05 | Etapa sem declaração de idempotência é não idempotente? | Sim (DEC-22) | RF-003, RF-004, RF-009 |
| Q-06 | Acesso a repositório de pacotes ou instalação sem internet? | Ambos, com bibliotecas instaladas só pela CLI do core e catálogo homologado (DEC-23, RF-024) | RF-004, RF-024 |
| Q-07 | Prioridade estrita ou envelhecimento? | Estrita (DEC-24) | RF-008 |
| Q-08 | Disparos de agenda perdidos com o core parado? | Executar uma vez dentro da tolerância configurável, senão ignorar; sempre registrar (DEC-29) | RF-007, RF-009 |
| Q-09 | Quem promove versões para a produção? | Papel de aprovador; autoaprovação permitida, com auditoria (DEC-27) | RF-019, RF-027 |
| Q-10 | Onde fica o histórico de versões? | Interno, com exportação compatível com Git (DEC-28) | RF-025, RF-027 |
| Q-11 | Calendário de feriados e dias úteis vira P0? | Sim (DEC-30) | RF-007, RF-022 |
| Q-12 | Cofres externos na v1? | Não; interface de provedor prevista (DEC-31) | RF-011 |
| Q-13 | Agendas no pacote de promoção ou por ambiente? | Por ambiente (DEC-32) | RF-007, RF-027 |
| Q-01 | Formato concreto do fluxo e sintaxe das expressões | YAML restrito com JSON Schema e expressões em CEL (ADR-005, DEC-73) | RF-001 |
