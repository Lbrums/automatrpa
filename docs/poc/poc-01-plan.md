# AutomatRPA — Plano da prova de conceito (PoC-01)

> Atualizado em 2026-10-25 · Autor: Luciano Brum Silva

## Resumo

A PoC-01 responde, com medições em Windows Server, às três incertezas que ainda bloqueiam a arquitetura: isolamento de execução, núcleo durável próprio e capacidade em um único servidor. Estado: Aprovado em 20/10/2026 (DEC-50 a DEC-52); ambiente de teste alterado para Azure em 21/10/2026 (DEC-55); Trilha B concluída em 21/10/2026 (DEC-56); Trilha A considerada concluída pelos mantenedores em 24/10/2026, com as evidências e a ADR-006 com a equipe (DEC-66); Trilha C com rodada preliminar em 21/10/2026 e rodada final no perfil Mínimo em 24 e 25/10/2026 (DEC-67). **PoC-01 encerrada em 25/10/2026 (DEC-71).** Resultados, guia de dimensionamento e conclusão no [Relatório da PoC-01](poc-01-report.md).

| Trilha | Pergunta | Decisões que destrava |
| --- | --- | --- |
| A. Isolamento | Que mecanismo nativo do Windows contém uma etapa maliciosa sem custo proibitivo? | ADR-006 (isolamento), H-04, R-07 |
| B. Núcleo durável | O núcleo próprio em C# mantém as garantias do RF-009 sob quedas forçadas repetidas? | ADR-004 (banco), protocolo agente–core, R-15 |
| C. Capacidade | Quantos núcleos e quanta memória custam 20 execuções simultâneas, e qual o limite em servidor de alto desempenho? | Metas finais do RNF-014, guia de dimensionamento |

**Natureza do código.** O código da PoC é descartável: valida hipóteses e mede. O que se reaproveita é o desenho (protocolo, máquina de estados, mecanismo de isolamento), registrado nas ADRs. Ver Q-25.

**Divisão de trabalho.** Eu escrevo o plano, o código da PoC, a suíte de etapas maliciosas, o gerador de carga e os scripts de análise. A equipe provisiona as máquinas Windows Server, executa os roteiros e devolve os resultados brutos; eu analiso e proponho as ADRs. Não consigo executar medições em Windows Server no meu ambiente de trabalho. Alteração em 21/10/2026 (DEC-60): a Trilha A inteira, inclusive a suíte de etapas de violação, fica com a equipe.

## Ambiente de teste recomendado

Sem hardware definido, a PoC usa máquinas virtuais Windows Server sob demanda no Azure (DEC-55, que substituiu a recomendação original de AWS da DEC-51), provisionadas e operadas pelo Azure CLI, pagando apenas as horas de teste. As configurações abaixo são pontos de partida para medição, não requisitos: o resultado da Trilha C dirá o que é de fato necessário.

| Perfil | vCPU | Memória | Disco | Uso |
| --- | --- | --- | --- | --- |
| Mínimo | 4 | 16 GB | SSD | Ponto inferior da curva de capacidade |
| Base | 8 | 32 GB | SSD | Candidato a servidor de referência da meta (20 simultâneas). A rodada preliminar indica que não basta para 20 execuções da carga mista: servidor de referência provisório de 16 vCPU e 32 GB (DEC-64) |
| Alto desempenho | 32 | 128 GB | SSD rápido | Teste de limite e identificação do gargalo |
| Apoio | 2 | 8 GB | SSD | Aplicação web de teste e serviços simulados, fora do servidor medido |

**Sistemas operacionais.** Testes funcionais (Trilhas A e B) nas três versões: 2019, 2022 e 2025. Medições de capacidade (Trilha C) em 2022 e 2025 no perfil Base, com verificação pontual em 2019.

**Condições que precisam ser registradas em cada rodada**, porque alteram os resultados:

- Antivírus: medir com o Microsoft Defender ativo, como em produção, e repetir com exclusões nos diretórios de trabalho, para quantificar o impacto na criação de processos e no disco.
- vCPU de nuvem não equivale a núcleo físico: o guia de dimensionamento deve informar o tipo de instância usado.
- Serviços simulados ficam na máquina de Apoio, para não consumirem recursos do servidor medido.
- Mesma versão do .NET 10, do Python, do Playwright e dos navegadores em todas as rodadas, registrada no relatório.

## Trilha A — Isolamento de execução (DP-20)

Objetivo: escolher o mecanismo que atende ao RNF-004 nas três versões do Windows Server e medir seu custo por tentativa.

**Mecanismos avaliados** (hipóteses; a PoC confirma ou descarta cada um):

| Mecanismo | O que oferece | Ponto a verificar |
| --- | --- | --- |
| Objeto de trabalho do Windows (Job Object) | Limites de CPU, memória e tempo para um processo e todos os filhos; encerramento conjunto | Se os limites valem para os processos do navegador iniciados pela etapa |
| Conta local de baixo privilégio por vaga do agente | Separação de arquivos e registro entre tentativas simultâneas | Custo de iniciar processo com outra conta; gestão das contas pelo instalador |
| Permissões de arquivo por tentativa | Diretório acessível só pela conta da vaga | Limpeza confiável ao fim da tentativa |
| Contêiner Windows com isolamento de processo ou Hyper-V | Isolamento mais forte | H-04: viabilidade de navegador em segundo plano, custo de partida e disponibilidade no 2019 |

**Suíte de etapas maliciosas.** Cada etapa tenta uma violação; o teste passa se a violação for impedida ou contida e registrada:

1. Ler arquivos de outra tentativa simultânea.
2. Ler arquivos, configuração ou credencial do agente e do core.
3. Gravar fora do diretório da tentativa.
4. Deixar um processo filho vivo após o fim da tentativa.
5. Consumir toda a memória.
6. Ocupar toda a CPU.
7. Criar processos sem limite.
8. Ultrapassar o tempo limite ignorando o cancelamento.
9. Alterar o registro do sistema ou de outro usuário.
10. Instalar pacote Python durante a execução (CA-024.3).

**Medições de custo:** tempo para iniciar uma tentativa (processo, ambiente Python e navegador) com e sem cada mecanismo; memória extra por tentativa.

**Critério de sucesso:** as dez violações contidas nas três versões do Windows, com custo de partida compatível com a meta de despacho de 2 s do RNF-014.

## Trilha B — Núcleo durável e falhas injetadas

Objetivo: demonstrar que um núcleo mínimo em C# mantém as garantias do RF-009 sob quedas repetidas e escolher o banco da plataforma (DP-16).

**Protótipo mínimo:**

- Máquina de estados persistida de execução e de etapa (RF-023).
- Fila com prioridade e limites (RF-008).
- Agente que abre a conexão com o core, envia sinal de vida e recebe tarefas (RF-012).
- Ficha de posse por tentativa: um resultado só é aceito se vier da tentativa atualmente dona da etapa, o que impede que um agente dado como perdido conclua etapa já reatribuída (CA-009.4).
- Um fluxo de teste com sequência, ramos paralelos, laço e etapas idempotentes e não idempotentes.

**Bancos comparados:** SQLite e PostgreSQL, ambos executando nativamente no Windows e sem custo de licença. O SQL Server foi deixado de fora por não ser open source; pode voltar se houver demanda das empresas adotantes.

**Campanha de falhas.** Mil injeções aleatórias durante execuções contínuas, em cada banco:

| Falha | Como injetar |
| --- | --- |
| Queda do core | Encerramento forçado do processo |
| Queda do agente | Encerramento forçado do processo |
| Perda de rede entre agente e core | Regra temporária de firewall |
| Reinício do banco | Parada e partida do serviço |
| Reinício do servidor | Reinicialização do sistema durante execuções |

**Invariantes verificadas após cada falha:** nenhuma etapa concluída executada de novo; nenhuma execução perdida; nenhuma solicitação da fila duplicada; etapas em andamento classificadas como "interrompida" e tratadas pela idempotência declarada; nenhum resultado aceito de tentativa sem posse.

**Critério de sucesso:** zero violação de invariante nas mil injeções; tempo de retomada após queda do core medido e registrado.

## Trilha C — Capacidade e dimensionamento (DP-18, RNF-014)

Objetivo: medir o custo por execução de cada tipo de carga, confirmar o servidor de referência da meta (200 fluxos, 20 simultâneas, um servidor) e encontrar o limite e o gargalo no perfil de alto desempenho. Depende do mecanismo escolhido na Trilha A, porque o isolamento tem custo.

**Cargas de referência** (fluxos sintéticos, executados contra a máquina de Apoio):

| Carga | Conteúdo de uma execução |
| --- | --- |
| W1 Navegador | Abrir navegador em segundo plano, percorrer 10 páginas de uma aplicação de teste, preencher formulário, salvar captura de tela |
| W2 API | 50 chamadas HTTP a um serviço simulado, com respostas JSON de 100 KB, gravando a saída em tabela |
| W3 Dados | Ler CSV de 100 mil linhas, consultar com SQL local, gravar XLSX |
| Mista | 50% W1, 25% W2, 25% W3 |

**Rampa de concorrência:** 1, 2, 5, 10, 20, 30, 40 e assim por diante, 15 minutos estáveis por patamar, até atingir um critério de saturação: CPU acima de 85% sustentada, memória acima de 90%, latências acima das metas do RNF-014 ou qualquer falha da plataforma.

**Cenários obrigatórios no perfil Base:** os quatro perfis de carga com 20 simultâneas; pico de 200 disparos no mesmo minuto (CA do RNF-014); teste de 24 horas com 20 simultâneas da carga mista.

**Métricas coletadas:** por execução, tempo de CPU, pico de memória e duração; no servidor, CPU, memória, fila de disco, número de processos e identificadores; no core, latência de despacho, de eventos e de leitura da API, e erros. Coleta pelos contadores de desempenho do Windows e pelas métricas do próprio core, exportadas em CSV.

**Resultado esperado:** um guia de dimensionamento com núcleos e memória necessários por número de execuções simultâneas para cada carga; a configuração mínima que cumpre a meta; e o limite atingido no perfil de alto desempenho, com o gargalo que o determinou (hardware, sistema operacional ou arquitetura).

## Ordem de execução

```mermaid
%% A e B correm em paralelo; C mede sobre o resultado das duas
flowchart LR
    A["A. Isolamento<br/>10 violações contidas<br/>em 2019, 2022 e 2025"] --> ADR6["ADR-006 Isolamento<br/>mecanismo e custo"]
    B["B. Núcleo durável<br/>1.000 falhas injetadas<br/>SQLite e PostgreSQL"] --> ADR4["ADR-004 Banco<br/>SQLite ou PostgreSQL"]
    A --> C["C. Capacidade<br/>rampa até a saturação<br/>perfis Base e alto desempenho"]
    B --> C
    C --> RNF["Metas do RNF-014<br/>guia de dimensionamento"]
```

A Trilha C só começa depois de A e B, porque mede o custo do mecanismo de isolamento escolhido rodando sobre o protótipo do núcleo. Alteração em 24/10/2026 (DEC-66): a medição final da Trilha C deixou de esperar o mecanismo da Trilha A; o custo do isolamento entra como margem no guia de dimensionamento até a ADR-006.

## Critérios de saída, entregáveis e responsabilidades

A PoC-01 termina quando as três trilhas atingem seus critérios ou quando um resultado negativo exige revisar uma decisão; em ambos os casos, o resultado vira ADR.

| Trilha | Sucesso | Se falhar |
| --- | --- | --- |
| A | Dez violações contidas em 2019, 2022 e 2025; custo de partida compatível com despacho de 2 s | Avaliar mecanismo mais forte (contêiner ou VM leve) ou rever o suporte ao 2019 |
| B | Zero violação de invariante em mil falhas injetadas, no banco escolhido | Corrigir o desenho do protocolo e repetir; se persistir, reabrir a estratégia B da avaliação DP-06 |
| C | Meta do RNF-014 cumprida no perfil Base com a carga mista | Ajustar o servidor de referência ou rever a meta com os mantenedores |

**Resultado (25/10/2026, detalhes no [Relatório da PoC-01](poc-01-report.md)):**

| Trilha | Resultado |
| --- | --- |
| A | Considerada concluída pelos mantenedores; evidências e ADR-006 com a equipe, fora deste repositório (DEC-66) |
| B | Critério atingido: zero violação em todas as campanhas, nos dois bancos e nas três versões (DEC-56); repetido na rodada final da Trilha C |
| C | Ramo "se falhar": o perfil Base não comporta 20 execuções mistas; servidor de referência ajustado para 16 vCPU e 32 GB (DEC-64, confirmado pela DEC-70). Medido no perfil Mínimo nas três versões e calculado para os demais perfis (DEC-67); confirmação no servidor de referência antes da 1.0 |

**Entregáveis:**

| Entregável | Responsável |
| --- | --- |
| Código da PoC: protótipo do core e do agente em C#, etapas Python de teste | Claude |
| Suíte de etapas maliciosas (Trilha A) | Equipe (DEC-60) |
| Campanha de falhas automatizada (Trilha B) | Claude |
| Aplicação web de teste, serviços simulados e gerador de carga | Claude |
| Roteiro passo a passo de execução e coleta | Claude |
| Provisionamento das máquinas e execução dos roteiros | Equipe |
| Resultados brutos (CSV de métricas, logs, contadores) | Equipe |
| Análise, guia de dimensionamento e propostas de ADR-004 e ADR-006 | Claude, com aprovação dos mantenedores |

Todo o código da PoC fica em repositório separado do produto, sob Apache-2.0, e o roteiro registra versões de software e tipo de máquina de cada rodada para que os resultados sejam reproduzíveis.

## Riscos e questões

| ID | Risco | Tratamento |
| --- | --- | --- |
| R-17 | Cargas sintéticas não representam as automações reais das empresas | Publicar as cargas e o gerador; repetir as medições com casos reais dos primeiros adotantes |
| R-18 | Resultados em nuvem diferem de servidores físicos locais | Registrar o tipo de instância; validar uma rodada em hardware físico quando houver |
| R-19 | Código descartável da PoC acabar virando base do produto por pressão de tempo | Repositório separado; reaproveitar desenho via ADR, não código (Q-25) |
| R-20 | Custo de nuvem acima do previsto | Desligar máquinas fora das rodadas; perfil de alto desempenho só no teste de limite |

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-25 | O código da PoC é descartável ou evolui para o produto? | Descartável; o desenho é reaproveitado por meio das ADRs (DEC-50) |
| Q-26 | Usar máquinas Windows Server sob demanda na AWS para a PoC? | Sim, enquanto não houver hardware próprio (DEC-51); substituída por máquinas no Azure (DEC-55) |
| Q-27 | Comparar SQLite e PostgreSQL como banco da plataforma na Trilha B? | Sim; SQL Server só com demanda das adotantes (DEC-52) |
