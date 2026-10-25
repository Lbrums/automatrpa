# ADR-004 — Banco da plataforma: SQLite ou PostgreSQL

**Estado:** Aceita em 25/10/2026 (DEC-68), depois da rodada final da Trilha C (DEC-67). Direção aprovada em 22/10/2026 (DEC-61).
**Decisões relacionadas:** DEC-39, DEC-49, DEC-52, DEC-55, DEC-56, DEC-60, DEC-61, DEC-66, DEC-67, DEC-68
**Requisitos afetados:** RF-009, RF-023, RNF-005, RNF-010, RNF-014, RNF-015, RF-011

## Contexto

O banco da plataforma guarda metadados, estados de execução e de etapa, a fila, a trilha de auditoria e as variáveis persistentes pequenas. Dados tabulares das execuções e tabelas persistentes de fluxos ficam fora dele, em arquivos SQLite (DEC-39, AP-07). O core é o único processo que escreve no banco (AP-04) e roda num único servidor Windows Server (DEC-49), com agentes no mesmo servidor ou em outros.

A DEC-52 mandou a PoC-01 comparar SQLite e PostgreSQL, os dois sem custo de licença e nativos no Windows. A Trilha B usou os dois atrás da mesma interface, com o mesmo código do core.

Forças em jogo:

- **Garantias de retomada** (RF-009, RNF-005): nenhuma etapa concluída repetida, nenhuma execução perdida, sob quedas do core, do agente, da rede, do banco e do servidor.
- **Capacidade** (RNF-014): 20 execuções simultâneas, despacho p95 até 2 s, leitura da API p95 até 500 ms, memória estável em 24 h.
- **Operação**: backup e restauração testados (RNF-015, CA-018.4), backup automático antes de migrar e migrações só para frente (RNF-010), instalação e atualização simples para equipes de TI de empresas sem DBA dedicado.
- **Segurança**: nenhuma credencial em linha de comando, variável de ambiente ou arquivo em claro (RF-011); banco sem porta exposta na rede.

## Alternativas

| Opção | A favor | Contra |
| --- | --- | --- |
| A. SQLite (arquivo local, WAL, `synchronous=FULL`) | Sem serviço separado, sem credencial, sem porta; um modo de falha a menos (não existe "reinício do banco"); combina com o escritor único (AP-04); retomada após queda do core igual ou mais rápida na PoC | Um único escritor por arquivo; backup exige a API de backup online; não permite core em mais de um servidor; consultas externas (relatórios) precisam passar pela API |
| B. PostgreSQL (serviço Windows local) | Banco servidor maduro; ferramentas de backup, réplica e monitoração conhecidas; permitiria core em mais de um servidor no futuro | Serviço separado para instalar, atualizar e monitorar; conta de serviço e credencial a gerir; modo de falha extra (perda de conexão com commit ambíguo, serviço que sobe depois do core no boot) |
| C. Os dois, com SQLite como padrão | Escolha por instalação | Matriz de testes, migrações e suporte em dobro, por tempo indeterminado |

## Decisão

**Opção A:** SQLite como banco da plataforma na v1, com o acesso ao banco atrás de uma interface do módulo de persistência, para que uma troca futura não exija mudar o resto do core.

A rodada final da Trilha C confirmou a proposta nas três versões do Windows Server (seção Justificativa). A medição foi feita no perfil Mínimo e sem o mecanismo da Trilha A, conforme as DEC-66 e DEC-67; a seção Validação diz o que ainda é confirmado antes da 1.0.

## Justificativa

**Garantias (Trilha B, Linux e Windows Server 2019, 2022 e 2025; DEC-55).**

| Evidência | SQLite | PostgreSQL |
| --- | --- | --- |
| Violações de invariante em 1.000 falhas injetadas (Linux + 3 versões do Windows) | 0 em 4 campanhas | 0 em 4 campanhas |
| Violações em 20 reinícios reais do servidor (3 versões do Windows) | 0 em 60 | 0 em 60 |
| Modos de falha cobertos | core, agente, rede, servidor | core, agente, rede, reinício do banco, servidor |
| Retomada após queda do core, p50 (ms), WS 2019 / 2022 / 2025 | 667 / 652 / 667 | 1.161 / 664 / 1.162 |
| Retomada após queda do core, máximo (ms), WS 2019 / 2022 / 2025 | 5.060 / 4.355 / 4.840 | 5.156 / 4.264 / 5.724 |
| Primeiro resultado após reinício do servidor, p50 (ms), WS 2019 / 2022 / 2025 | 5.614 / 4.666 / 7.734 | 6.394 / 5.098 / 7.420 |
| Erros transitórios do core | nenhum | `engine_failure` a cada reinício do banco (246 a 267 por campanha) e no boot, quando o PostgreSQL sobe depois do core; todos recuperados |

As garantias são as mesmas nos dois bancos; nenhum dos dois é eliminado por correção. A diferença está em **quantas coisas podem dar errado** e em **quanto custa operar**:

1. **Menos modos de falha.** O SQLite vive dentro do processo do core: queda do core e "queda do banco" são o mesmo evento, já coberto. O PostgreSQL acrescenta perda de conexão com commit ambíguo e ordem de partida no boot, que o core precisou tratar com idempotência e novas tentativas (a Trilha B mostrou que funciona, mas é código e teste a mais para sempre).
2. **Segurança e operação.** Sem serviço, conta, senha nem porta: nada a proteger pelo RF-011 além das permissões do arquivo, que já são as do core. O PostgreSQL exige credencial do core guardada com segurança, atualização do serviço e monitoração separadas.
3. **Escritor único.** O core já é o único escritor (AP-04). A limitação do SQLite (um escritor por vez) coincide com o desenho e não causou disputa de trava nas campanhas.
4. **Um servidor.** A meta é um único servidor (DEC-49). A vantagem do PostgreSQL para core em vários servidores não é requisito da v1.

**Capacidade, rodada final (Trilha C, 24/10/2026; DEC-67).** Perfil Mínimo (4 vCPU, `Standard_D4s_v4`, 16 GB) nas três versões, máquina de Apoio não burstable, Defender ativo sem exclusões, rampa mista com patamares de 15 minutos, mesmo código do core para os dois bancos:

| Medição | SQLite | PostgreSQL |
| --- | --- | --- |
| Último patamar saudável, WS 2019 | 3: 62,1 execuções/min (CPU 83,0%) | 4: 60,7 execuções/min (CPU 84,8%) |
| Último patamar saudável, WS 2022 | 6: 88,1 execuções/min (CPU 84,6%) | 6: 87,2 execuções/min (CPU 83,7%) |
| Último patamar saudável, WS 2025 | 4: 74,0 execuções/min (CPU 84,4%) | 4: 73,0 execuções/min (CPU 82,9%) |
| Despacho p95, máximo entre patamares (meta 2 s) | 107–129 ms | 111–164 ms |
| Leitura da API p95, máximo entre patamares (meta 500 ms) | 39–81 ms | 39–80 ms |
| Pico de 200 disparos com o limite dimensionado (4), WS 2019 / 2022 / 2025 | 200 em todos; tudo final em 118 a 155 s | 200 em todos; tudo final em 129 a 156 s |
| Falhas injetadas (regressão), WS 2019 / 2022 / 2025 | 0 violação em 600 / 600 / 600 | 0 violação em 600 / 600 / 600 |
| Teste longo, WS 2022 (20 h; previsto 24 h, interrompido pelo limite da tarefa agendada da PoC) | 94.882 execuções, despacho p95 de 100 a 101 ms em todas as horas, memória do core estável (+0,14 MB/h após o aquecimento) | não executado |

Os dois bancos continuam equivalentes em vazão (diferença de até 2%) e latência; nenhum foi o gargalo. Detalhes e dados brutos em `poc/poc-01-track-c/FINDINGS.md`, na branch `poc/poc-01-track-c`, e no relatório da PoC-01 (`docs/poc/poc-01-report.md`).

**Capacidade (Trilha C, preliminar, 21/10/2026; sem o mecanismo de isolamento da Trilha A).** Perfil Mínimo (4 vCPU, `Standard_D4s_v4`), Windows Server 2022 e 2025, Defender ativo, rampa da carga mista (50% navegador, 25% API, 25% dados) até a saturação:

| Medição (último patamar saudável) | SQLite | PostgreSQL |
| --- | --- | --- |
| Vazão, WS 2022 (patamar 4 / 6) | 89,1 execuções/min (CPU 82,7%) | 87,4 execuções/min (CPU 83,5%) |
| Vazão, WS 2025 (patamar 2) | 60,7 execuções/min (CPU 68,6%) | 59,6 execuções/min (CPU 67,8%) |
| Despacho p95, máximo entre patamares (meta 2 s) | 103–109 ms | 108–120 ms |
| Leitura da API p95, máximo entre patamares (meta 500 ms) | 33–56 ms | 31–90 ms |
| Pico de 200 disparos: perdidos / duplicados | 0 / 0 | 0 / 0 |
| Pico de 200 disparos: sucesso (WS 2022 / 2025) | 196 / 151 | 168 / 150 |

- **No perfil medido, o banco não é o gargalo:** a CPU das cargas satura primeiro, e os dois bancos ficam a menos de 2% de vazão um do outro, com latências de despacho e de leitura muito abaixo das metas do RNF-014.
- **Pico de 200 disparos:** a variação de sucesso entre rodadas foi maior que a variação entre bancos. As falhas vieram de sobrecarga da CPU (limite de 20 simultâneas em 4 vCPU), não do banco.
- **Inferência por cálculo para os perfis que não couberam na quota:** perfil Base (8 vCPU), cerca de 5 a 6 execuções mistas simultâneas sem pausa; alto desempenho (32 vCPU), cerca de 22 a 25. O cálculo está em `poc/poc-01-track-c/FINDINGS.md`, seção 4, na branch `poc/poc-01-track-c`.

## Consequências

- **Positivas.** Instalação de um único serviço (o core); nenhuma credencial de banco; um modo de falha a menos para testar para sempre; backup como cópia consistente de arquivos (banco da plataforma, SQLite de execuções e de estado, cofre), o que simplifica o CA-018.4.
- **Negativas e custos assumidos.**
  - O backup precisa usar a API de backup online do SQLite (ou `VACUUM INTO`) com o core em funcionamento; copiar o arquivo direto não é consistente. Procedimento e teste entram no RNF-015.
  - O arquivo do banco precisa de atenção com o antivírus. A Trilha B rodou com o Defender ativo e sem exclusões, sem efeito na correção. Na Trilha C preliminar, excluir o diretório de trabalho reduziu a CPU em até 15% e aumentou a vazão em até 10%, conforme o hardware. O guia de instalação deve recomendar a exclusão dos diretórios de dados do core.
  - Relatórios e integrações não leem o banco direto: usam a API pública, coerente com a interface que só fala com a API (AP-06) e com as fronteiras entre módulos (RNF-020).
  - Core em mais de um servidor fica fora da v1; se virar requisito, esta ADR é reaberta (opção B).
- **A fazer em decorrência.**
  - Definir na especificação de backup (RNF-015) o uso da API de backup online e o teste de restauração.
  - Manter a interface de persistência do core; os testes de falha injetada do produto rodam com SQLite (DEC-71).
  - Atualizar a Arquitetura v0 (linha "Banco da plataforma: serviço local ou arquivo, conforme ADR-004").

## Validação

- **Critério original e o que foi feito.** O critério pedia a medição no perfil Base com o mecanismo da Trilha A. A assinatura não comportou o perfil Base e a Trilha A foi concluída fora deste repositório (DEC-66, DEC-67). A rodada final mediu no perfil Mínimo, nas três versões: rampa mista dentro das metas de latência do RNF-014 até a saturação da CPU, pico de 200 disparos sem perda nem duplicação e teste de 24 h com SQLite. Em nenhum ponto o banco foi o gargalo.
- **Antes da 1.0:** repetir a rampa mista com 20 simultâneas e o teste de 24 h no servidor de referência (16 vCPU, 32 GB; DEC-70), com o mecanismo da ADR-006 (R-18).
- **Reabrir se:** a Trilha C mostrar o SQLite como gargalo antes da meta; surgir requisito de core em mais de um servidor ou de alta disponibilidade do core; o crescimento do arquivo ou o backup online não cumprirem o RNF-015.

---
Redigida em 2026-10-22 com os resultados da PoC-01: Trilha B (branch `poc/poc-01-track-b`) e Trilha C preliminar (branch `poc/poc-01-track-c`). Aceita em 2026-10-25 com a rodada final da Trilha C.
