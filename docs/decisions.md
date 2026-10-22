# AutomatOS — Registro de decisões e ADRs

> Atualizado em 2026-10-21 · Autor: Luciano Brum Silva

## Como usar este registro

Este registro é a fonte de verdade de todas as decisões do projeto: substitui as tabelas de decisões do Relatório de Descoberta e das especificações, que passam a apontar para cá.

- **DEC-nn** registra uma decisão aprovada pelos mantenedores, em uma linha, com a referência de onde foi discutida.
- **ADR-nnn** documenta uma decisão arquitetural significativa no formato contexto, alternativas, decisão, justificativa e consequências.
- Uma decisão nunca é apagada: quando muda, recebe estado "Substituída por" e a nova decisão aponta para a antiga.
- Estados de ADR: Proposta, Aceita, Substituída, Rejeitada.
- Este registro está em `docs/decisions.md`; os ADRs ficam em `docs/adr/ADR-nnn-titulo.md`, a partir do modelo `docs/adr/TEMPLATE.md` (RNF-018).

## Registro de decisões

Sessenta e cinco decisões aprovadas: DEC-01 a DEC-54 em 20/10/2026, DEC-55 a DEC-60 em 21/10/2026 e DEC-61 a DEC-65 em 22/10/2026, agrupadas por tema. A DEC-51 foi substituída pela DEC-55; a DEC-02 e a DEC-33 foram complementadas por decisões posteriores.

| ID | Decisão | Referência |
| --- | --- | --- |
| DEC-01 | Plataforma independente; o produto de referência é só referência funcional | Relatório de Descoberta |
| DEC-02 | Criação híbrida: formato declarativo como fonte única, SDK de etapas, edição visual opcional; público principal são desenvolvedores (complementada pela DEC-25) | Relatório de Descoberta |
| DEC-03 | Prioridade: formato e SDK, interface de operação, visualização somente leitura, editor visual | Relatório de Descoberta |
| DEC-04 | Automação de interface gráfica abrange web e desktop | Relatório de Descoberta |
| DEC-05 | Contrato de etapa neutro em linguagem, com SDKs para Python e C# | RF-004 |
| DEC-06 | Execução desktop na v2 | Relatório de Descoberta |
| DEC-07 | Migração de procedimentos do produto de referência fora do escopo, no momento | Relatório de Descoberta |
| DEC-08 | Core sem interface gráfica, operado por CLI; usuários pela interface web | Arquitetura v0 |
| DEC-09 | Core em Windows Server na v1 | RNF-001 |
| DEC-10 | Interface acessada pela rede interna por vários usuários | RF-016 |
| DEC-11 | Escopo da v1 conforme o Relatório de Descoberta, seção 3 | Relatório de Descoberta |
| DEC-12 | Uma organização por instalação | Relatório de Descoberta |
| DEC-13 | SDK Python na v1; SDK C# depois | RF-005 |
| DEC-14 | Nome AutomatOS, sujeito a verificação de conflito (R-11) | Relatório de Descoberta |
| DEC-15 | Código e documentação técnica em inglês; interface internacionalizada, v1 em pt-BR | RNF-017 |
| DEC-16 | Desenvolvimento do zero, sem nada derivado do produto de referência | Relatório de Descoberta |
| DEC-17 | Licença Apache-2.0 com DCO, sem CLA | ADR-001 |
| DEC-18 | Governança por mantenedores fundadores; diferenciação comercial pela marca e pela autoria | ADR-001 |
| DEC-19 | Só construções estruturadas de controle, sem saltos arbitrários | RF-002 |
| DEC-20 | Subfluxo síncrono na v1, com profundidade máxima | RF-002 |
| DEC-21 | Retomada manual a partir da etapa que falhou | RF-009 |
| DEC-22 | Etapa sem declaração de idempotência é não idempotente | RF-003, RF-009 |
| DEC-23 | Bibliotecas Python só por catálogo homologado, gerido pela CLI | RF-024 |
| DEC-24 | Prioridade de fila estrita | RF-008 |
| DEC-25 | IDE web como caminho principal; SDK local opcional, só em desenvolvimento | RF-025 |
| DEC-26 | Modo da instalação na configuração inicial: Produção, Desenvolvimento ou Misto | RF-026 |
| DEC-27 | Promoção exige aprovador; autoaprovação permitida e auditada | RF-027 |
| DEC-28 | Histórico de versões interno, exportável em texto compatível com Git | RF-025, RF-027 |
| DEC-29 | Disparo de agenda perdido: executar uma vez dentro da tolerância, senão ignorar; sempre registrar | RF-007 |
| DEC-30 | Calendários de dias úteis e feriados como P0 | RF-022 |
| DEC-31 | Cofres externos fora da v1, com interface de provedor prevista | RF-011 |
| DEC-32 | Agendas por ambiente, fora do pacote de promoção | RF-007 |
| DEC-33 | Saídas de etapas imutáveis; valores comuns em configurações por ambiente (complementada pela DEC-41) | RF-010 |
| DEC-34 | Lista de fluxos autorizados por segredo; livre em desenvolvimento | RF-011 |
| DEC-35 | Mudança de modo só pela CLI local, auditada | RF-026 |
| DEC-36 | Active Directory via LDAP na v1; OIDC e SAML depois | RF-019 |
| DEC-37 | Pastas de fluxos com papéis por pasta | RF-019 |
| DEC-38 | Navegador só em segundo plano na v1 | RF-013 |
| DEC-39 | Dados tabulares em SQLite por execução; banco da plataforma só com metadados; etapa SQL local | RF-010, RF-014 |
| DEC-40 | Etapa SQL com SQL Server e PostgreSQL na v1 | RF-014 |
| DEC-41 | Estado persistente opcional por fluxo, incluindo variáveis globais | RF-028 |
| DEC-42 | Variáveis persistentes P0, tabelas P1; globais graváveis só por fluxos autorizados | RF-028 |
| DEC-43 | Notificação nativa por e-mail em falha (P0) | RF-015 |
| DEC-44 | Diagrama somente leitura do fluxo na v1 | RF-015 |
| DEC-45 | Windows Server 2019, 2022 e 2025; cada versão sai com o fim do suporte da Microsoft | RNF-001 |
| DEC-46 | Sem garantia de compatibilidade em 0.x; a partir da 1.0, duas versões menores e seis meses | RNF-011 |
| DEC-47 | Construir o AutomatOS como produto próprio | ADR-002 |
| DEC-48 | Core, agente e CLI em C# sobre .NET 10 LTS; núcleo durável próprio | ADR-003 |
| DEC-49 | Meta de 200 fluxos e 20 execuções simultâneas em um servidor | RNF-014 |
| DEC-50 | Código da PoC-01 descartável | Plano da PoC-01 |
| DEC-51 | PoC em máquinas Windows Server sob demanda na AWS (**Substituída por DEC-55**) | Plano da PoC-01 |
| DEC-52 | PoC compara SQLite e PostgreSQL | Plano da PoC-01 |
| DEC-53 | Propostas P-01 a P-05 do modelo de ameaças aprovadas | Arquitetura v0 |
| DEC-54 | Princípios AP-02 a AP-05 como base da PoC-01, sujeitos às medições | Arquitetura v0 |
| DEC-55 | PoC em máquinas Windows Server sob demanda no Azure, provisionadas e operadas pelo Azure CLI; substitui a DEC-51. Não altera a restrição de implantação do produto (C-07) | Plano da PoC-01; aprovada pelos mantenedores em 21/10/2026 |
| DEC-56 | ADR-007: Parte 1 (agente–core) aceita, com regras de lease, recusa de despacho e conexão; HTTP/2 com TLS verificado no Windows Server 2019, sem necessidade da contingência WebSocket. Parte 2 segue proposta até a medição da Trilha A | ADR-007; PoC-01 Trilha B (Q-B1, Q-B2, Q-B6 a Q-B9); aprovada em 21/10/2026 |
| DEC-57 | Nomes em inglês dos estados da execução: queued, running, succeeded, failed, cancelled, expired | RF-023; PoC-01 Trilha B (Q-B3); aprovada em 21/10/2026 |
| DEC-58 | Na falha de um ramo paralelo, irmãos aguardando retentativa contam como em andamento e são cancelados | RF-002; PoC-01 Trilha B (Q-B4); aprovada em 21/10/2026 |
| DEC-59 | Resultado recusado por chegar após a reatribuição aparece no detalhe da tentativa, sem estado nem notificação novos | RF-015, RF-009; PoC-01 Trilha B (Q-B5); aprovada em 21/10/2026 |
| DEC-60 | Trilha A da PoC-01 fica pendente, com a equipe; a preparação da Trilha C pode começar antes, mas sua medição final espera o mecanismo da Trilha A | Plano da PoC-01; aprovada em 21/10/2026 |
| DEC-61 | Banco da plataforma: SQLite na v1, atrás de uma interface do módulo de persistência (direção aprovada da ADR-004; aceitação formal após a medição final da Trilha C) | ADR-004; PoC-01 Trilhas B e C; aprovada em 22/10/2026 |
| DEC-62 | ADR-007, regra 8: o core só trata uma tentativa como desconhecida pelo agente quando o sinal de vida comprova que o despacho foi recebido; o agente registra a tentativa ao receber o despacho e encerra a tentativa antiga ao receber uma nova da mesma etapa | ADR-007; PoC-01 Trilha C (Q-C1, defeito C-5); aprovada em 22/10/2026 |
| DEC-63 | O limite global de concorrência de cada instalação vem da capacidade do servidor (padrão do instalador a partir do guia de dimensionamento), com alerta quando a CPU passa de 85% de forma sustentada; a prioridade dos processos de etapa em relação ao core e ao agente é insumo da ADR-006 | RNF-014, RF-008; PoC-01 Trilha C (Q-C2); aprovada em 22/10/2026 |
| DEC-64 | Dimensionamento pelo ciclo de trabalho (fração do tempo de uma execução usando CPU) de cada tipo de carga. Premissa inicial, a validar com os primeiros adotantes (R-17): navegador 30%, API 10%, dados 90% (carga mista cerca de 40%). Servidor de referência provisório: 16 vCPU e 32 GB, até a medição final da Trilha C | RNF-014; PoC-01 Trilha C (Q-C3); aprovada em 22/10/2026 |
| DEC-65 | Rodada final da Trilha C: assinatura com quota regional de pelo menos 40 vCPU em família de uso geral, máquina de Apoio não burstable de 2 vCPU, patamares de 15 minutos e teste de 24 horas; a obtenção da assinatura é providência da equipe | Plano da PoC-01; PoC-01 Trilha C (Q-C4); aprovada em 22/10/2026 |

## ADRs registrados

Cada ADR vive em um arquivo próprio em `docs/adr/`.

| ADR | Título | Estado |
| --- | --- | --- |
| [ADR-001](adr/ADR-001-license-apache-2-dco.md) | Licença Apache-2.0 com DCO | Aceita em 20/10/2026 |
| [ADR-002](adr/ADR-002-build-own-product.md) | Construir o AutomatOS como produto próprio | Aceita em 20/10/2026 |
| [ADR-003](adr/ADR-003-csharp-dotnet-10.md) | C# sobre .NET 10 no core, no agente e na CLI | Aceita em 20/10/2026 |
| [ADR-004](adr/ADR-004-platform-database.md) | Banco da plataforma: SQLite ou PostgreSQL | Proposta; direção (SQLite) aprovada em 22/10/2026 (DEC-61) |
| [ADR-007](adr/ADR-007-agent-core-protocol-and-step-contract.md) | Protocolo agente–core e contrato de etapa | Parte 1 aceita em 21/10/2026 (DEC-56), regra 8 revisada em 22/10/2026 (DEC-62); Parte 2 proposta |

## ADRs pendentes

| ADR | Tema | Depende de | Momento |
| --- | --- | --- | --- |
| ADR-004 | Banco da plataforma: SQLite ou PostgreSQL | Medição final da Trilha C (DEC-65) | Proposta registrada em `adr/ADR-004-…`; aceitar após a Trilha C final |
| ADR-005 | Formato do fluxo e linguagem de expressões (destrava RF-001) | Nenhuma | Antes da implementação |
| ADR-006 | Mecanismo de isolamento de execução no Windows | Trilha A da PoC-01, pendente com a equipe (DEC-60) | Após a Trilha A |
| ADR-007 (Parte 2) | Contrato agente–etapa | Trilha A da PoC-01 (custo no início da tentativa) | Parte 1 aceita (DEC-56); aceitar a Parte 2 após a Trilha A |
| ADR-008 | Tecnologia da interface web e do editor da IDE | Nenhuma | Antes da implementação da interface |
| ADR-009 | Canal de eventos em tempo real para a interface | ADR-008 | Antes da implementação da interface |
| ADR-010 | Assinatura de pacotes de promoção e gestão das chaves (P-01) | ADR-003 | Antes da implementação do RF-027 |
