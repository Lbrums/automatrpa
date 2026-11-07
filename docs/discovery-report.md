# Relatório de Descoberta — AutomatRPA

> Atualizado em 2026-10-20 · Autor: Luciano Brum Silva

## Controle do documento

Este relatório encerra a Etapa 1 (Descoberta) e é a fonte de verdade das decisões tomadas até 20/10/2026. Versão 1.0, aguardando revisão dos mantenedores.

Fontes: o documento de problema e objetivos fornecido pelos mantenedores; o documento de requisitos do produto de referência, usado apenas como referência funcional (DEC-01); e as respostas registradas na conversa de descoberta.

| Estado | Significado |
| --- | --- |
| Aprovado | Decidido pelos mantenedores; só muda por nova decisão registrada |
| Proposto | Recomendação técnica ainda não aprovada |
| Hipótese | Premissa plausível que exige validação (teste, protótipo ou medição) |
| Pendente | Decisão necessária, ainda sem resposta |

Identificadores: DEC (decisão), DP (decisão pendente), H (hipótese), RF e RNF (requisitos), UC (caso de uso), C (restrição), R (risco). Os requisitos herdados da referência foram reescritos com numeração própria; os códigos e nomes do produto de referência não são reutilizados.

Atualização: qualquer mudança de decisão gera nova versão deste documento e, quando arquitetural, um ADR.

## 1. Visão consolidada

O projeto é uma plataforma open source de automação de processos empresariais, instalada na infraestrutura da própria empresa. Desenvolvedores escrevem as automações como código; a plataforma as orquestra, agenda, executa de forma isolada e monitora.

A plataforma é independente: o produto de referência serve só como inventário de capacidades (DEC-01). A primeira versão (v1) foca a fundação: formato de fluxo, contrato de etapa, execução confiável e segura, e uma interface web de operação.

Componentes previstos (a topologia é a hipótese H-01, a formalizar em ADR):

- **Core**: serviço Windows sem interface gráfica que orquestra, agenda, enfileira, persiste estado, guarda segredos e expõe a API (DEC-08, DEC-09).
- **API HTTP**: única porta de entrada para operações de domínio, autenticada e auditada.
- **CLI**: cliente da API para operações de domínio, mais comandos de administração local que exigem privilégio do sistema operacional.
- **Interface web**: aplicação estática servida por IIS ou outro servidor, acessada pela rede interna por vários usuários (DEC-10, H-02).
- **Agente executor**: processo que recebe tarefas do core e executa as etapas em processos isolados; na v1 cobre web (Playwright), API e dados.
- **Etapas**: código do desenvolvedor ou da biblioteca padrão, conectado ao agente por um contrato neutro em linguagem; SDK Python na v1 (DEC-05, DEC-13).

```mermaid
%% Topologia proposta da v1 (hipótese H-01)
flowchart TB
    U["Usuários (navegador)"] --> W["Interface web<br/>arquivos estáticos (IIS ou outro)"]
    X["Sistemas externos"] --> API
    C["CLI"] --> API
    W --> API
    subgraph CORE["Core — serviço Windows, sem interface gráfica"]
        API["API HTTP<br/>autenticada e auditada"]
        ORQ["Orquestração, agenda, fila,<br/>estado, cofre"]
        API --> ORQ
    end
    ORQ <--> AG["Agente executor<br/>web (Playwright), API, dados"]
    AG --> E["Etapas isoladas<br/>contrato neutro · SDK Python"]
    ORQ <-.-> AD["Agente desktop (v2)"]
```

Usuários e ferramentas só alcançam a execução pela API do core; o agente desktop aparece tracejado porque entra apenas na v2.

## 2. Problema, objetivos e público-alvo

**Problema.** Falta uma alternativa aberta, moderna e utilizável de imediato às plataformas proprietárias de automação empresarial. As soluções de referência têm código fechado, personalização restrita, suporte e SLA considerados insuficientes, e criam dependência das decisões e condições comerciais do fornecedor.

**Objetivos** (aprovados, do documento de problema):

| ID | Objetivo |
| --- | --- |
| O-01 | Plataforma integralmente open source, com licença compatível com a proposta |
| O-02 | Base funcional utilizável sem modificação pela empresa |
| O-03 | Personalização e extensão por organizações e desenvolvedores |
| O-04 | Interface web para configurar, operar e acompanhar automações |
| O-05 | Automação por interface gráfica (web e desktop), por APIs e de dados |
| O-06 | Orquestração, agenda, execução paralela, monitoramento e tratamento de erro |
| O-07 | Arquitetura modular, segura e preparada para evolução |
| O-08 | Redução da dependência de fornecedores proprietários |

**Público-alvo.**

| Perfil | Papel | Prioridade |
| --- | --- | --- |
| Desenvolvedor de automações | Escreve, testa e publica fluxos e etapas | Principal (DEC-02) |
| Operador | Dispara, agenda e acompanha execuções; diagnostica falhas | Secundário |
| Administrador | Instala, configura, gerencia usuários, credenciais e atualizações | Secundário |
| Contribuidor externo | Corrige, amplia e revisa o código do projeto | Secundário |

**Partes interessadas.** Os 1 a 2 mantenedores fundadores; as empresas adotantes (ainda não identificadas); e a futura oferta de suporte e consultoria dos mantenedores (DP-11, respondida).

**Proposta de valor e suporte.** Código aberto, auditável e extensível, sem custo de licença. O SLA não é atributo do software: ele vem da equipe interna da empresa ou de contrato de suporte, inclusive com os mantenedores. A documentação pública deve deixar isso explícito (R-05).

## 3. Escopo inicial (v1) e exclusões

A v1 demonstra, de ponta a ponta, uma plataforma instalável em Windows Server que orquestra automações escritas em Python, agendadas, monitoradas e seguras (escopo aprovado em DEC-11). Paridade com o produto de referência não é meta da v1.

**Incluído na v1:**

1. Formato declarativo e versionável de fluxo (RF-001, RF-002, RF-003).
2. Contrato de etapa neutro em linguagem e SDK Python (RF-004, RF-005).
3. Execução sob demanda e por agenda (RF-006, RF-007).
4. Fila com prioridade, limites de concorrência e retomada após falha (RF-008, RF-009).
5. Dados entre etapas: parâmetros, variáveis, saídas e arquivos por execução (RF-010).
6. Cofre de credenciais e conexões (RF-011).
7. Agente executor para web (Playwright), API e dados (RF-012, RF-013).
8. Biblioteca padrão mínima: HTTP/REST, SQL, arquivos, CSV/Excel e envio de e-mail (RF-014).
9. Monitoramento, API HTTP, CLI e interface web de operação (RF-015 a RF-018).
10. Usuários locais, papéis e auditoria, em uma organização por instalação (RF-019, RF-020, DEC-12).
11. IDE web de desenvolvimento, modos de instalação e promoção de versões entre ambientes (RF-021; RF-025 a RF-027 na especificação).
12. Instalação reproduzível em um servidor, com logs estruturados e métricas básicas (RNF-006, RNF-010).

**Fora da v1:**

| Item | Situação |
| --- | --- |
| Execução desktop (ex.: SAP GUI) | v2; arquitetura preparada desde a v1 (DEC-06) |
| SDK C# | v2 ou posterior, conforme demanda (DEC-13) |
| Editor visual completo | Posterior; visualização somente leitura pode vir antes (DEC-03) |
| OCR, IA, SharePoint, SMS/voz, LDAP, dashboards | Posterior; candidatos a etapas da comunidade |
| Várias organizações na mesma instalação | Excluído (DEC-12) |
| Alta disponibilidade em cluster | Posterior |
| Core em Linux | Posterior; o projeto deve evitar acoplamento desnecessário ao Windows (RNF-001) |
| Migração de procedimentos do produto de referência | Excluído no momento (DEC-07) |
| Catálogo público de extensões | Posterior |

**Critérios para publicar a v1** (propostos):

- [ ] Cenários de demonstração web, API e dados executam automaticamente no CI.
- [ ] Nenhum endpoint responde sem autenticação; o tráfego de rede exige TLS.
- [ ] Varredura de dependências e de segredos sem achados críticos abertos.
- [ ] Contrato de etapa documentado e versionado como 0.x (instável).
- [ ] Uma pessoa sem contato com os mantenedores instala a plataforma seguindo só a documentação.
- [ ] Arquivos de governança publicados: licença, contribuição, segurança, conduta e governança.

## 4. Requisitos funcionais e não funcionais

> **Histórico da versão 1.0, congelado (DEC-84).** A fonte de verdade dos requisitos é a Especificação de Requisitos.

Resumo de origem. O enunciado vigente, os critérios de aceitação e o estado de cada requisito estão na Especificação de Requisitos, que é a fonte de verdade. Na descoberta, todos os requisitos abaixo estavam em estado **Proposto**: o escopo foi aprovado (DEC-11), mas cada enunciado e critério precisa ser revisado na Etapa 2. Prioridade: P0 = indispensável para a v1; P1 = desejável na v1. Origem: Ref = documento de referência; Prob = documento de problema; Desc = decisão da descoberta.

### 4.1 Requisitos funcionais

| ID | Requisito | Prio. | Origem | Critério de aceitação (resumo) |
| --- | --- | --- | --- | --- |
| RF-001 | Fluxos definidos em formato declarativo, textual e versionável, com esquema publicado | P0 | Desc (DEC-02) | Fluxo válido é aceito; fluxo inválido é rejeitado com mensagem que aponta o campo e a linha |
| RF-002 | Controle de fluxo: sequência, condição, ramos paralelos com junção, laço sobre coleção com limite e parada explícita | P0 | Ref | Cada construção tem cenário de teste com ordem de execução e resultado esperados |
| RF-003 | Tratamento de erro: timeout, retentativas com intervalo, caminho alternativo de erro e ação final por fluxo | P0 | Ref | Falha simulada aciona a política configurada e fica registrada no histórico |
| RF-004 | Contrato de etapa neutro em linguagem: processo separado, protocolo versionado, entradas e saídas tipadas, logs e cancelamento | P0 | Desc (DEC-05) | Etapa de teste em outra linguagem cumpre o contrato sem alterar o core |
| RF-005 | SDK Python para criar etapas e executar e depurar fluxos localmente, sem o core instalado | P0 | Desc (DEC-02) | Exemplo oficial roda localmente com um comando documentado |
| RF-006 | Execução sob demanda pela API, CLI e interface web, com parâmetros | P0 | Ref, Prob | Execução disparada pelos três meios gera o mesmo registro de histórico |
| RF-007 | Agenda periódica com fuso horário, habilitar e desabilitar, e próxima execução calculada | P0 | Ref | Agenda dispara no horário esperado, inclusive na troca de horário de verão |
| RF-008 | Fila com prioridade, limite global e por fluxo, e política para execução sobreposta do mesmo fluxo | P0 | Ref | Com o limite atingido, novas execuções aguardam e respeitam a prioridade |
| RF-009 | Retomada após falha do core ou do agente, com estado persistido por etapa | P0 | Ref | Após reinício forçado, nenhuma etapa concluída roda de novo e a execução segue a política definida |
| RF-010 | Dados entre etapas: parâmetros, variáveis, saídas e arquivos por execução, com retenção configurável | P0 | Ref | Saída de uma etapa fica disponível à seguinte; arquivos expiram conforme a retenção |
| RF-011 | Cofre de credenciais e conexões, entregues à etapa só em tempo de execução | P0 | Ref | Segredo nunca aparece na API de leitura, na interface nem nos logs |
| RF-012 | Agente executor com registro, sinal de vida e recebimento de tarefas; pode rodar no mesmo host do core | P0 | Desc (H-01) | Agente parado tem tarefas redistribuídas ou marcadas conforme a política |
| RF-013 | Automação de navegador com Playwright disponível às etapas | P0 | Prob | Cenário de demonstração web executa em navegador sem interface visível |
| RF-014 | Biblioteca padrão: HTTP/REST, SQL, arquivos, CSV/Excel e envio de e-mail | P0 | Ref | Cada etapa tem testes com dublês das integrações externas |
| RF-015 | Status em tempo real, histórico e logs por execução e por etapa | P0 | Ref | Mudança de status aparece na interface em até 5 s (meta proposta) |
| RF-016 | Interface web de operação: fluxos, disparo, agenda, histórico, logs e credenciais | P0 | Prob | Todas as ações dos UC-03 a UC-06 são possíveis pela interface |
| RF-017 | API HTTP documentada para todas as operações de domínio | P0 | Desc (DEC-08) | Especificação publicada e validada contra a implementação no CI |
| RF-018 | CLI: operações de domínio pela API e administração local com privilégio do sistema | P0 | Desc (DEC-08) | Nenhum comando de domínio contorna autenticação ou auditoria |
| RF-019 | Usuários locais e papéis (proposta: administrador, desenvolvedor, operador, leitor) | P0 | Ref | Cada papel acessa só as ações da matriz de permissões |
| RF-020 | Auditoria de configuração, execução e uso de credenciais | P0 | Ref | Toda alteração registra quem, o quê e quando, sem expor segredos |
| RF-021 | Publicação de fluxos versionados na instalação, com histórico de versões | P0 | Desc (DEC-02) | Uma versão publicada pode ser identificada e restaurada |
| RF-022 | Calendários de dias úteis e feriados nas agendas | P0 | Ref | Agenda configurada para dias úteis não dispara em feriado cadastrado |

### 4.2 Requisitos não funcionais

| ID | Requisito | Prio. | Critério verificável (resumo) |
| --- | --- | --- | --- |
| RNF-001 | Core e agente em Windows Server na v1; código portável, sem acoplamento desnecessário a APIs exclusivas do Windows | P0 | Versões suportadas definidas (DP-19); dependências específicas de Windows isoladas em módulos próprios |
| RNF-002 | Todo acesso autenticado e autorizado; TLS na rede; proteção contra CSRF; sessões com expiração | P0 | Teste automatizado percorre todos os endpoints sem credencial e espera recusa |
| RNF-003 | Segredos cifrados em repouso, chave mestra protegida, nunca enviados ao navegador nem gravados em log | P0 | Varredura de logs e respostas de teste não encontra segredos conhecidos |
| RNF-004 | Isolamento de execução: processo separado, conta de privilégio mínimo, limites de CPU, memória e tempo, diretório por execução | P0 | Etapa maliciosa de teste não lê arquivos de outra execução nem os do core |
| RNF-005 | Confiabilidade: estado persistido, comandos idempotentes, timeouts em todas as integrações | P0 | Testes de falha injetada (queda do core, do agente e da rede) passam |
| RNF-006 | Logs estruturados com identificadores de execução, fluxo e etapa; métricas básicas; retenção configurável | P0 | Uma execução pode ser rastreada ponta a ponta pelo seu identificador |
| RNF-007 | Datas armazenadas em UTC; fuso e horário de verão tratados na agenda | P0 | Testes cobrem as transições de horário de verão de fusos de referência |
| RNF-008 | Leitura e escrita em UTF-8 (com e sem BOM), ISO-8859-1 e ASCII | P0 | Arquivos de teste em cada codificação passam ida e volta sem perda |
| RNF-009 | Testabilidade: cada etapa testável isoladamente, com dublês para sistemas externos | P0 | Cobertura mínima definida no plano de testes, verificada no CI |
| RNF-010 | Instalação e atualização documentadas, sem perder execuções em andamento | P0 | Atualização de versão em ambiente de teste preserva execuções e dados |
| RNF-011 | Versionamento semântico do produto, da API e do contrato de etapa; 0.x declarado instável | P0 | Política de compatibilidade publicada |
| RNF-012 | Cadeia de suprimentos: inventário de dependências (SBOM), licenças compatíveis e varredura de vulnerabilidades | P0 | CI falha com dependência de licença incompatível ou vulnerabilidade crítica |
| RNF-013 | Acessibilidade da interface web (meta proposta: WCAG 2.2 nível AA) | P1 | Verificação automatizada mais revisão manual das telas principais |
| RNF-014 | Capacidade e desempenho | P1 | Metas a definir após medição (DP-18); nenhum número é assumido agora |

## 5. Casos de uso prioritários

Os nove casos de uso abaixo cobrem o ciclo completo da v1: desenvolver, publicar, executar, acompanhar, proteger e recuperar. Estado: Proposto; o detalhamento com fluxos alternativos fica para a Etapa 2.

| ID | Caso de uso | Ator | Fluxo principal | Resultado | Requisitos |
| --- | --- | --- | --- | --- | --- |
| UC-01 | Desenvolver e testar um fluxo na IDE web ou localmente | Desenvolvedor | Escreve fluxo e etapas na IDE web (ou com o SDK local); executa no ambiente de desenvolvimento; salva versões e solicita promoção | Fluxo testado, pronto para publicar | RF-001 a RF-005 |
| UC-02 | Publicar e promover um fluxo | Desenvolvedor | Salva a versão na IDE ou publica do SDK em desenvolvimento; solicita promoção; o aprovador promove para produção | Versão ativa e identificável | RF-017, RF-018, RF-021 |
| UC-03 | Executar um fluxo sob demanda | Operador | Escolhe o fluxo e os parâmetros na interface, CLI ou API e dispara | Execução enfileirada e iniciada conforme prioridade e limites | RF-006, RF-008 |
| UC-04 | Agendar um fluxo | Operador | Define periodicidade e fuso; consulta a próxima execução | Disparos automáticos no horário previsto | RF-007, RF-022 |
| UC-05 | Acompanhar e diagnosticar uma execução | Operador | Acompanha o status em tempo real; abre logs da etapa com falha; reexecuta se a política permitir | Causa da falha identificada | RF-003, RF-015, RF-016 |
| UC-06 | Gerenciar credenciais e conexões | Administrador | Cadastra ou rotaciona um segredo; associa-o a fluxos | Segredo disponível às etapas, nunca visível | RF-011, RNF-003 |
| UC-07 | Instalar e configurar a plataforma | Administrador | Instala core, agente e interface; cria o primeiro administrador pela CLI local; configura TLS | Plataforma operacional na rede interna | RF-018, RNF-002, RNF-010 |
| UC-08 | Recuperar-se de uma queda | Sistema | Core ou agente reinicia; execuções interrompidas são retomadas ou marcadas conforme a política | Nenhuma etapa concluída é repetida | RF-009, RNF-005 |
| UC-09 | Auditar ações | Administrador | Consulta quem configurou, executou ou alterou credenciais, e quando | Trilha de auditoria completa | RF-020 |

## 6. Restrições, dependências e riscos

O maior risco do projeto não é técnico: é a capacidade de 1 a 2 mantenedores, sem patrocínio nem empresa piloto, frente a um escopo amplo (R-02, R-04, R-06).

### 6.1 Restrições

| ID | Restrição | Fonte |
| --- | --- | --- |
| C-01 | Software open source sob Apache-2.0, com DCO (DEC-17) | Prob |
| C-02 | Core e agente em Windows Server na v1 | DEC-09 |
| C-03 | Uma organização por instalação | DEC-12 |
| C-04 | 1 a 2 mantenedores com aprovação; equipe ampliada por agentes de IA; sem prazo nem patrocínio | Desc |
| C-05 | Sem empresa piloto antes da publicação | Desc |
| C-06 | Não reutilizar contratos, esquemas, códigos, textos ou marca do produto de referência | DEC-01 |
| C-07 | Implantação on-premises e em AWS; na v1, ambas sobre Windows Server | Prob, DEC-09 |
| C-08 | Interface acessada pela rede interna por vários usuários | DEC-10 |

### 6.2 Dependências críticas

- **Runtime Python** nos hosts do agente (versões a definir).
- **Playwright e navegadores** compatíveis com Windows Server.
- **Banco de dados do core** (DP-16) e **SGBDs suportados pela etapa SQL** (DP-17).
- **Servidor web** para a interface estática (IIS é um dos alvos suportados).
- **Serviço SMTP** da empresa para a etapa de e-mail.
- **Mecanismo de isolamento de processos no Windows** (DP-20).

### 6.3 Riscos

| ID | Risco | Impacto | Mitigação proposta |
| --- | --- | --- | --- |
| R-01 | Automação de sistemas de terceiros (ex.: SAP) e múltiplas sessões Windows podem ter implicações de licenciamento para a empresa usuária | Médio | Aviso explícito na documentação; responsabilidade do adotante |
| R-02 | Fator ônibus de 1 a 2 pessoas | Alto | Dois administradores em todas as contas; releases automatizadas; documentação de continuidade |
| R-03 | Qualidade, segurança e proveniência de código gerado por IA | Alto | Revisão humana obrigatória nas áreas críticas; política de uso de IA; DCO; verificações no CI |
| R-04 | Requisitos sem validação por usuários reais | Alto | Cenários de demonstração públicos; publicação cedo; retorno dos primeiros adotantes |
| R-05 | Expectativa de SLA que o projeto aberto não oferece | Médio | Proposta de valor explícita; suporte por contrato |
| R-06 | Expansão indefinida do escopo sem prazo | Alto | Escopo da v1 congelado; mudanças só por decisão registrada |
| R-07 | Isolamento insuficiente da execução de código arbitrário no Windows, onde contêineres não atendem bem ao caso | Crítico | Prova de conceito de isolamento antes da implementação (DP-20); revisão de segurança dedicada |
| R-08 | Restrição a Windows Server reduz adoção e aumenta custo em nuvem | Médio | Código portável (RNF-001); Linux como evolução planejada |
| R-09 | Risco residual de propriedade intelectual em relação ao produto de referência | Baixo | Desenvolvimento do zero (DEC-16); o documento de referência fica fora do repositório público |
| R-10 | Custo de manter SDKs em duas linguagens | Médio | Um SDK na v1; segundo SDK só com demanda e testes de conformidade do contrato |
| R-11 | Nome original AutomatOS muito próximo de nomes já em uso: [Automatos](https://www.trustradius.com/products/automatos) (Almaden, software para TI), [Automatos AI](https://alternativeto.net/software/automatos-ai/about/) (open source, Apache-2.0) e [Automatos](https://www.techimply.com/profile/automatos) (empresa brasileira de software) | Alto | Busca de marcas no INPI e em escritórios dos mercados-alvo; verificar domínio, GitHub e registros de pacotes; trocar o nome antes da publicação se houver conflito. **Atualização 30/10/2026:** "Automatos" tem marca registrada no INPI; o nome passou a ser AutomatRPA, sem registro no INPI (DEC-72). Falta a busca nos mercados-alvo, a verificação de domínio e registros de pacotes e o pedido de registro; atenção à semelhança com o produto "Automate" (Fortra), também de RPA |
| R-12 | A IDE web (DEC-25) é o componente de interface mais trabalhoso da v1 | Alto | Capacidades mínimas definidas no RF-025; depuração avançada e editor visual fora da v1 |
| R-13 | No modo Misto, desenvolvimento e produção compartilham core e banco; uma falha de segurança no core afeta ambos | Médio | Separação lógica rigorosa (RF-026); recomendar instalações separadas para maior exigência de segregação |
| R-14 | Windows Server 2019 está só em suporte estendido ([ciclo de vida Microsoft](https://learn.microsoft.com/lifecycle/products/windows-server-2019), fim em 9 de janeiro de 2029), não tem TLS 1.3 nativo e pode limitar versões de Python, navegadores e drivers | Médio | Validar compatibilidade na prova de conceito; RNF-002 exige TLS 1.2 ou superior; descontinuar a 2019 na data da Microsoft (DEC-45) |

## 7. Decisões, hipóteses e pendências

> **Histórico da versão 1.0, congelado (DEC-84).** A fonte de verdade das decisões é o Registro de decisões e ADRs.

Cinquenta e quatro decisões estavam aprovadas na versão 1.0 deste relatório (DEC-19 em diante vêm da Etapa 2). O registro atual é o Registro de decisões e ADRs; todas as pendências desta seção estão resolvidas.

### 7.1 Decisões aprovadas

A lista completa e vigente de decisões (DEC-01 a DEC-54) e as ADRs ficam no documento **AutomatRPA — Registro de decisões e ADRs**, que é a fonte de verdade. Esta seção não repete o conteúdo, para evitar divergência.

### 7.2 Hipóteses a validar

| ID | Hipótese | Como validar |
| --- | --- | --- |
| H-01 | Topologia core + 1..N agentes, no mesmo host ou em outros | Confirmada pela DEC-71 e pela ADR-007, sem ADR própria (DEC-84) |
| H-02 | Interface web estática, servida por IIS ou outro servidor | ADR na concepção |
| H-04 | Contêineres úteis só para executores web e de dados, não para desktop no Windows | Prova de conceito (DP-20) |

### 7.3 Decisões pendentes

| ID | Pendência | Impacto | Recomendação atual |
| --- | --- | --- | --- |
| DP-06 | Resolvida: produto próprio (DEC-47) | Alto | Avaliação comparativa em ADR antes de qualquer código |
| DP-10 | Resolvida: C# sobre .NET 10 LTS (DEC-48) | Alto | Avaliar após DP-06; critérios: Windows Server, manutenção por 1 a 2 pessoas, ecossistema |
| DP-14 | Resolvida: histórico interno, com exportação compatível com Git (DEC-28) | Alto | Avaliar na concepção |
| DP-16 | Resolvida: SQLite na v1 (ADR-004, DEC-68) | Alto | Avaliar na concepção, com Windows Server como restrição |
| DP-17 | Resolvida: SQL Server e PostgreSQL na v1 (DEC-40) | Médio | Definir com base no público-alvo |
| DP-18 | Resolvida: metas finais do RNF-014 (DEC-70), medidas na PoC-01 | Médio | Medir em prova de conceito antes de fixar |
| DP-19 | Resolvida: Windows Server 2019, 2022 e 2025 (DEC-45) | Médio | Definir com a política de suporte |
| DP-20 | Resolvida: Job Object, conta por vaga e integridade baixa (ADR-006, DEC-75) | Crítico | Prova de conceito com execução concorrente de navegadores |

## 8. Próximas etapas

> **Histórico da versão 1.0, congelado (DEC-84).** A situação atual das etapas está no Plano de entregas.

As etapas abaixo eram o plano da versão 1.0 deste relatório. A situação atual de cada uma está no Plano de entregas, seção 2.

1. **Etapa 2 — Requisitos (concluída em 20/10/2026; ver Especificação de Requisitos):** revisar e aprovar cada RF e RNF; detalhar casos de uso com fluxos alternativos; montar a matriz de permissões por papel; iniciar a matriz de rastreabilidade.
2. **Etapa 3 — Concepção:** avaliação comparativa de projetos open source existentes (DP-06); linguagem do core (DP-10); banco de dados (DP-16); formato de fluxo; protocolo do contrato de etapa; publicação de fluxos (DP-14).
3. **Prova de conceito (DP-20, DP-18):** execução concorrente de navegadores no Windows Server com isolamento por processo, medindo CPU, memória e falhas.
4. **Etapa 4 — Decisões:** registrar as ADRs, começando por licença (ADR-001), construir ou estender (ADR-002) e linguagem do core (ADR-003).
5. **Base do repositório:** README, LICENSE, GOVERNANCE, CONTRIBUTING (com política de uso de IA e DCO), SECURITY e CODE\_OF\_CONDUCT.
6. **Etapas 5 a 7:** documentação técnica completa, plano de entregas por marcos verificáveis e revisão de coerência.

Perguntas abertas para os mantenedores:

- [x] Confirmar Python na v1 e C# depois (DEC-13).
- [x] Definir nome e idioma (DEC-14, DEC-15).
- [x] Situação jurídica frente ao produto de referência (DEC-16).
- [x] Licença e governança (DEC-17, DEC-18).
- [ ] Verificar conflito do nome e viabilidade de registro da marca antes de tornar o repositório público e registrar domínio e pacotes (R-11). Nome alterado para AutomatRPA (DEC-72); falta a busca nos mercados-alvo e o pedido de registro.
