# AutomatRPA — Arquitetura v0 e modelo de ameaças

> Atualizado em 2026-11-04 · Autor: Luciano Brum Silva

## Resumo

A arquitetura v0 tem quatro componentes executáveis (interface web estática, core, agente e CLI), um único serviço central sem microsserviços e uma regra que organiza toda a segurança: o core nunca executa código de etapa; só o agente executa, em processos isolados. Estado: Aceita como base do M0 em 04/11/2026 (DEC-84), com os princípios AP-01 a AP-08 aprovados (DEC-71); os riscos residuais são revistos no fim de cada marco. Base: requisitos aprovados, DEC-01 a DEC-89 e ADR-001 a ADR-013; fonte de verdade dos requisitos continua sendo a Especificação de Requisitos.

O modelo de ameaças encontrou três riscos residuais altos: autoaprovação permite a quem é desenvolvedor e aprovador levar código próprio à produção sem revisão (T-02); uma etapa autorizada pode enviar segredos para fora pela rede, porque o isolamento não controla a saída de rede (T-03); e o hash do pacote de promoção não impede adulteração entre instalações separadas (T-05). As propostas P-01 a P-05 tratam essas e outras lacunas; com a assinatura dos pacotes (ADR-010, DEC-77), o resíduo da T-05 caiu para Baixo.

Revisado em 25/10/2026 com o encerramento da PoC-01 (relatório em `poc/poc-01-report.md`): AP-02 a AP-05 aprovados (DEC-71), banco da plataforma em SQLite (ADR-004) e protocolo e contrato de etapa aceitos (ADR-007). As decisões abertas estão listadas em Princípios e decisões.

## Contexto e limites do sistema

O AutomatRPA é uma instalação por organização (DEC-12), na infraestrutura da própria empresa. Fica dentro do sistema tudo o que o projeto entrega e mantém; fora, tudo o que a plataforma só consome ou aciona.

| Elemento | Dentro ou fora | Relação com o AutomatRPA |
| --- | --- | --- |
| Usuários (desenvolvedor, operador, aprovador, administrador, leitor, auditor) | Fora | Usam a interface web pelo navegador, na rede interna (DEC-10) |
| Sistemas externos que disparam fluxos | Fora | Chamam a API com token de conta de serviço (RF-017) |
| Administrador com acesso ao servidor | Fora | Usa a CLI local para operações privilegiadas (RF-018) |
| Active Directory | Fora | Autenticação corporativa via LDAP (DEC-36) |
| Servidor SMTP da empresa | Fora | Notificações da plataforma (DEC-43) |
| Sistemas da empresa e sites | Fora | Alvo das etapas: bancos, APIs, aplicações web |
| Repositório de pacotes Python | Fora | Origem opcional para homologar bibliotecas (DEC-23) |
| Interface web, core, agente, CLI, SDK, etapas oficiais | Dentro | Código do projeto |
| Código das etapas escritas pelos usuários | Dentro da execução, fora da confiança | Executa nos agentes e é tratado como não confiável |

## Componentes e responsabilidades

```mermaid
%% Componentes da v1 e fronteiras de confiança.
%% Todo acesso passa pela API; só o agente executa código.
flowchart TB
    U["Usuários (navegador)"]
    X["Sistemas externos"]
    ADM["Administrador local"]
    subgraph SC["Servidor do core (fronteira de confiança)"]
        W["Interface web<br/>arquivos estáticos servidos pelo core"]
        CLI["CLI<br/>domínio e admin local"]
        subgraph CORE["Core: serviço Windows em C# (.NET 10)"]
            API["API HTTP: autenticação, autorização e auditoria"]
            ORQ["Orquestração"]
            FILA["Fila e agenda"]
            COF["Cofre"]
            CAT["Catálogo"]
            AUD["Auditoria"]
        end
        DB[("Banco da plataforma")]
        FS[("Artefatos e SQLite")]
    end
    subgraph SA["Servidor do agente (fronteira de confiança)"]
        AG["Supervisor do agente<br/>vagas, ambientes Python"]
        T["Tentativas isoladas<br/>código não confiável"]
    end
    ALVO["Sistemas da empresa e sites"]
    U --> API
    U -.-> W
    X --> API
    ADM --> CLI
    CLI -- "comandos de domínio" --> API
    CLI -. "administração local (pipe nomeado, ADR-013)" .-> CORE
    CORE --> DB
    CORE --> FS
    AG -- "conexão iniciada pelo agente" --> API
    AG --> T --> ALVO
    style T stroke-dasharray: 5 5
```

Usuários, sistemas externos e os comandos de domínio da CLI só alcançam o core pela API; os comandos de administração local do RF-018 não têm rota na API e chegam ao core por um pipe nomeado servido pelo próprio core, aberto só a administradores elevados e ao SYSTEM da mesma máquina (ADR-013, DEC-85); o código das etapas roda apenas nas tentativas isoladas do agente, destacadas por serem a principal fonte de risco.

| Componente | Responsabilidade | Não faz | Requisitos |
| --- | --- | --- | --- |
| Interface web | Telas de operação, desenvolvimento (IDE), administração e auditoria | Guardar segredos; acessar algo além da API | RF-016, RF-025 |
| API | Entrada única: autentica, autoriza por recurso, audita e valida | Lógica de negócio fora dos módulos | RF-017, RF-019, RF-020 |
| Orquestração | Interpreta versões de fluxo, máquina de estados, políticas de erro, retomada, versões e pedidos de promoção | Executar etapas | RF-001 a RF-003, RF-009, RF-023, RF-027 |
| Fila e agenda | Prioridade, limites, despacho com ficha de posse, agendas e calendários | Escolher o que executar além da política | RF-007, RF-008, RF-022 |
| Cofre | Guarda cifrada e entrega de segredos só a tentativas autorizadas | Devolver valores por qualquer interface | RF-011 |
| Identidade e acesso | Usuários, grupos do AD, contas de serviço, tokens, sessões, concessões de papéis e pastas | Decidir sobre recursos de outros módulos além da permissão | RF-019 |
| Configuração | Modo da instalação, ambientes, configurações, destinos de rede e calendários | Guardar valores secretos | RF-010, RF-022, RF-026, RF-029 |
| Catálogo | Bibliotecas e navegadores homologados, distribuição aos agentes | Instalar pacotes por pedido de etapa | RF-024, RF-013 |
| Promoção | Chave de promoção da instalação, origens cadastradas, exportação e importação de pacotes assinados (ADR-010) | Ativar versões sem aprovação (DEC-27) | RF-027 |
| Auditoria | Trilha somente de acréscimo | Permitir alteração de registros | RF-020 |
| Banco da plataforma | Metadados, estados, fila, auditoria | Guardar dados de negócio das execuções | ADR-004 |
| Artefatos e SQLite | Arquivos, tabelas de execução e estado persistente de fluxos | Ser acessado fora do core | RF-010, RF-028 |
| Supervisor do agente | Conexão ao core, vagas, ambientes Python, início e limpeza de tentativas | Gravar no banco; guardar segredos em disco | RF-012 |
| Tentativas isoladas | Executar uma etapa com conta de vaga e limites | Alcançar outras tentativas, o agente ou o core | RF-004, RF-013, RNF-004 |
| CLI | Comandos de domínio pela API e administração local privilegiada | Contornar autenticação ou auditoria | RF-018 |
| SDK Python | Criar, testar e publicar etapas e fluxos fora da plataforma | Publicar em produção | RF-005 |

## Fluxo de execução de uma etapa

Cada etapa passa por dez passos; o estado é gravado antes de cada confirmação, de modo que uma queda em qualquer ponto é recuperável (RF-009, RNF-005).

1. **Disparo.** Agenda, interface, CLI ou API cria uma solicitação de execução; a chave de idempotência evita duplicatas (RF-017). Estado: Enfileirada.
2. **Fila.** O módulo de fila ordena por prioridade e chegada e aplica os limites global e por fluxo (RF-008).
3. **Planejamento.** A orquestração interpreta a versão do fluxo e marca como Pendentes as etapas cujas dependências terminaram (RF-002).
4. **Despacho.** Uma etapa vai para um agente do mesmo ambiente com vaga e capacidade exigida. O core grava uma ficha de posse (número de tentativa) antes de enviar.
5. **Preparação no agente.** O agente monta ou reaproveita o ambiente Python do catálogo (RF-024), cria o diretório da tentativa e recebe do core, no próprio despacho, apenas os segredos declarados pela etapa que o fluxo pode usar (RF-011, DEC-88).
6. **Execução isolada.** O agente inicia o processo da etapa com conta de vaga e limites de recursos (RNF-004) e conversa com ela pelo contrato neutro (RF-004).
7. **Acompanhamento.** Logs, progresso e sinal de vida fluem da etapa ao agente e do agente ao core; o core publica eventos para a interface (RF-015).
8. **Resultado.** O agente envia saídas e artefatos com a ficha de posse. O core só aceita o resultado se a ficha ainda for a vigente; tabelas vão para o SQLite da execução (DEC-39).
9. **Limpeza.** O agente encerra todos os processos da tentativa e apaga o diretório e os segredos em memória.
10. **Próximo passo.** A orquestração aplica a política de erro (RF-003) ou planeja as etapas seguintes; ao fim, a execução chega a um estado final (RF-023) e as notificações são enviadas (DEC-43).

## Princípios e decisões arquiteturais

Oito princípios orientam esta versão, todos aprovados.

| ID | Princípio | Justificativa | Estado |
| --- | --- | --- | --- |
| AP-01 | O core nunca executa código de etapa | Mantém o cofre e o banco fora do alcance de código não confiável (RNF-004) | Aprovado |
| AP-02 | Core como monólito modular: um único serviço com módulos de fronteira explícita, sem microsserviços | Meta de um servidor (DEC-49) e equipe de 1 a 2 pessoas; módulos permitem separar depois, se medições exigirem (RNF-020) | Aprovado (DEC-71) |
| AP-03 | O agente sempre inicia a conexão com o core, em canal cifrado com autenticação mútua | Nenhuma porta de entrada no servidor do agente; facilita aprovação pela segurança (RF-012) | Aprovado (DEC-71; ADR-007) |
| AP-04 | O core é o único que escreve no banco e no armazenamento de arquivos | Simplifica consistência e recuperação; agentes não têm credencial de banco | Aprovado (DEC-71) |
| AP-05 | Toda mudança de estado é persistida antes de ser confirmada, e resultados exigem ficha de posse vigente | Garantias do RF-009 sem depender de mecanismo de terceiros (DEC-48) | Aprovado (DEC-71), validado nas Trilhas B e C |
| AP-06 | Interface web estática, que só conversa com a API pública | Toda ação é testável e auditável pela API (RF-016, RF-017) | Aprovado |
| AP-07 | Dados tabulares de execução e estado persistente de fluxos ficam em arquivos SQLite, fora do banco da plataforma | O banco guarda só metadados e não cresce com dados de negócio (DEC-39, RF-028) | Aprovado |
| AP-08 | Código específico do Windows isolado em módulos de plataforma | Permite Linux no futuro (RNF-001) | Aprovado |

**Pendente de ADR:** nenhuma. Decidido com o PoC-09: canal de administração local entre a CLI e o core, por pipe nomeado com gRPC e autorização pelo token do Windows (ADR-013, DEC-85). Decidido com o PoC-08: cifra do cofre e proteção da chave mestra, por envelope AES-256-GCM e chave RSA CNG não exportável do serviço do core, com chave de recuperação fora do servidor (ADR-012, DEC-81). Decidido com o PoC-07: validador de JSON Schema do produto (ADR-011, DEC-78). Decidido com o PoC-06: assinatura dos pacotes de promoção, por envelope DSSE com ECDSA P-256, chave CNG não exportável da conta de serviço do core e origens cadastradas pela CLI local (ADR-010, DEC-77). Decidido com o PoC-05: canal de eventos em tempo real, por *Server-Sent Events* sobre a API pública (ADR-009, DEC-76). Decidido com o PoC-04: mecanismo de isolamento de execução no Windows (ADR-006, DEC-75, validado pela suíte de contenção dos onze casos nas três versões). Decididos com a PoC-01: banco da plataforma (ADR-004, SQLite) e protocolo agente–core e contrato de etapa (ADR-007). Decidido com o PoC-02: formato do fluxo e linguagem de expressões (ADR-005). Decidido com o PoC-03: tecnologia da interface web e do editor da IDE, e hospedagem da interface pelo core (ADR-008).

## Implantação em um único servidor

A topologia de referência (DEC-49) põe tudo em um Windows Server, com contas separadas por componente; agentes em outros servidores continuam possíveis e são recomendados quando a segregação importa mais que o custo.

| Componente | Execução | Conta | Acessa |
| --- | --- | --- | --- |
| Interface web | Arquivos estáticos servidos pelo próprio core, na mesma origem da API (ADR-008); o IIS pode ficar na frente como proxy reverso opcional, com a configuração da ADR-009 para o canal de eventos (ARR sem acúmulo de respostas, HTTP/2 desligado no http.sys) | Conta de serviço do core (ou do IIS, quando usado) | Só os arquivos da interface; o `index.html` é gerado a cada resposta com o *nonce* da CSP |
| Core | Serviço Windows | Conta de serviço própria, sem privilégio de administrador | Banco, armazenamento de arquivos, chave mestra, chave de promoção (ADR-010), AD e SMTP |
| Banco da plataforma | Arquivo SQLite local (ADR-004) | Conta de serviço do core | Acessível só pelo core, sem porta exposta na rede |
| Agente | Serviço Windows | Conta de serviço própria | Conexão ao core; ambientes Python; diretórios de tentativa |
| Tentativas | Processos filhos do agente, num Job Object por tentativa | Uma conta local de baixo privilégio por vaga, com token de integridade baixa (ADR-006, DEC-75) | Só o próprio diretório e a rede permitida (RF-029) |
| CLI local | Linha de comando | Administrador do sistema operacional | Comandos privilegiados, sempre auditados |

**Rede.** Expostas na rede interna: só a interface web e a API, ambas em HTTPS. A porta usada pelos agentes é aberta apenas se houver agentes em outros servidores.

**Modo Misto (DEC-26).** Recomenda-se ao menos um agente por ambiente; no servidor único, o agente de desenvolvimento e o de produção usam contas e diretórios distintos. Para segregação forte, a documentação recomenda instalações separadas (R-13).

## Modelo de ameaças

Método: STRIDE (falsificação de identidade, adulteração, repúdio, divulgação de informação, negação de serviço e elevação de privilégio) aplicado a cada fronteira de confiança. A ameaça dominante não vem de fora: é código legítimo de etapa, escrito por quem tem acesso, tentando alcançar o que não deveria.

**Ativos protegidos:** segredos de produção; dados de negócio em saídas, artefatos e capturas; integridade das versões em produção; trilha de auditoria; chave mestra; chave de promoção da instalação de origem (ADR-010); disponibilidade das execuções agendadas.

**Adversários considerados:** atacante na rede interna sem credencial; desenvolvedor mal-intencionado ou descuidado; dependência Python comprometida; site malicioso visitado pelo navegador de uma etapa; usuário autenticado tentando exceder suas permissões; administrador com acesso ao servidor.

**Fronteiras de confiança:** navegador–API; sistema externo–API; agente–core; processo da etapa–agente; core–banco e arquivos; core–AD e SMTP; CLI local–core.

| ID | STRIDE | Ameaça | Mitigação | Residual |
| --- | --- | --- | --- | --- |
| T-01 | Falsificação | Processo na rede se passa por agente e recebe etapas com segredos | Credencial de máquina revogável, canal com autenticação mútua (RF-012, AP-03); cadastro do agente por código de uso único com validade | Baixo |
| T-02 | Divulgação | Desenvolvedor escreve etapa que lê e envia segredos de produção | Ambientes separados, lista de fluxos autorizados, promoção por aprovador (RF-026, RF-027, DEC-34) | Alto com autoaprovação (DEC-27): quem é desenvolvedor e aprovador promove o próprio código sem revisão |
| T-03 | Divulgação | Etapa autorizada envia segredo ou dados para fora pela rede | Mascaramento evita o vazamento em logs; a regra de saída por conta de vaga (ADR-006, DEC-75) bloqueia os destinos fora da lista permitida, validada pelo caso 11 da suíte de contenção | Médio: falta implementar o RF-029 no produto (nomes de host, auditoria e registro do bloqueio) |
| T-04 | Elevação | Etapa escapa do isolamento e alcança o agente ou outras tentativas | Processo por tentativa, conta de vaga, limites, diretório próprio; o core não executa código (AP-01) | Contido pelo mecanismo da ADR-006 (DEC-75), confirmado pela suíte de contenção nas três versões; falta o RF-029 em produção e o guia de segurança |
| T-05 | Adulteração | Pacote de promoção alterado entre instalações separadas | Hash de integridade (RF-027); assinatura DSSE com a chave da origem, cadastrada na produção pela CLI local, e importação defensiva (P-01, ADR-010) | Baixo: quem altera o pacote não tem a chave da origem; resta o administrador do Windows na origem (T-14, aceito), contido pela aprovação em produção (DEC-27) |
| T-06 | Adulteração | Biblioteca homologada contém código malicioso | Catálogo só pela CLI, hashes fixados, SBOM (RF-024, RNF-012) | Médio: a homologação precisa de critério de revisão |
| T-07 | Elevação | Site malicioso explora falha do navegador de uma etapa | Contexto isolado por tentativa e conta de vaga (RF-013) | Médio: navegadores congelados no catálogo envelhecem; exige rotina de atualização (proposta P-03) |
| T-08 | Elevação | Usuário acessa fluxos, execuções ou artefatos de pasta sem permissão, manipulando identificadores na API | Autorização por recurso em toda rota (RF-019); teste da matriz inteira (CA-019.1, CA-019.7) | Baixo |
| T-09 | Adulteração | Conteúdo de log, saída ou página capturada injeta script na interface ou na IDE | Exibição sempre como texto, política de segurança de conteúdo (RF-016) | Baixo |
| T-10 | Negação de serviço | Fluxo ou cliente da API esgota vagas, fila ou disco | Limites por fluxo, espera máxima, retenção, limite de taxa (RF-008, RF-017); quota de disco por execução e por agente (RF-010, P1, DEC-53) | Médio: a quota de disco e o limite de taxa entram na v1 (DEC-146) e estão implementados no M8 (DEC-147, provisória) |
| T-11 | Repúdio | Ação crítica sem registro, ou registro alterado diretamente no banco | Trilha somente de acréscimo (RF-020); encadeamento por hash é P1 | Médio até o encadeamento |
| T-12 | Divulgação | Roubo do backup junto com a chave mestra | A chave mestra só sai do servidor como cópia cifrada com a chave de recuperação, cuja chave privada fica fora do servidor, cifrada por frase secreta (ADR-012); no servidor, a chave mestra é protegida por uma chave CNG que só o serviço e o SYSTEM usam | Baixo se o arquivo de recuperação e a frase forem guardados separados do backup |
| T-13 | Divulgação | Credenciais de LDAP ou SMTP interceptadas | LDAPS e TLS obrigatórios (RNF-002) | Baixo |
| T-14 | Elevação | Quem é administrador do Windows no servidor controla tudo | Por desenho: CLI local auditada; documentação de endurecimento do servidor | Aceito |
| T-15 | Negação de serviço | Expressão de fluxo escrita para esgotar CPU ou memória do core, que é quem a avalia | CEL não tem laços nem recursão; tamanho máximo da expressão, limite de custo por avaliação, expressões regulares sem retrocesso, sem relógio, sem acesso a segredos, rede ou disco (ADR-005) | Baixo |

## Riscos residuais e propostas de alteração

O modelo de ameaças revelou cinco lacunas nos requisitos aprovados. Cada proposta altera ou cria requisito e precisa de aprovação.

| ID | Proposta | Ameaça | Requisito afetado | Recomendação |
| --- | --- | --- | --- | --- |
| P-01 | Pacotes de promoção entre instalações separadas assinados com a chave da instalação de origem; a produção só importa pacotes de origens cadastradas pela CLI | T-05 | RF-027 (alteração) | P0 |
| P-02 | Controle de saída de rede por vaga do agente: por padrão, etapas só alcançam destinos permitidos na configuração do ambiente | T-03 | Novo RF-029 | P1, com aviso explícito na documentação enquanto não existir |
| P-03 | Rotina de atualização de segurança de navegadores e bibliotecas: o catálogo avisa sobre versões com vulnerabilidade conhecida e a documentação define prazo recomendado | T-06, T-07 | RF-024 (alteração) | P0 para o aviso; o prazo é decisão de cada empresa |
| P-04 | Recomendação explícita de desativar a autoaprovação em produção quando o desenvolvedor também é aprovador, com alerta na interface | T-02 | RF-027 (documentação e aviso) | P0 |
| P-05 | Quota de disco por execução e por agente | T-10 | RF-010 (alteração) | P1 |

## Questões

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-28 | Aprovar as propostas P-01 a P-05? | Aprovadas (DEC-53): P-01 virou alteração do RF-027 e ADR-010; P-02 virou o RF-029; P-03 alterou o RF-024; P-04 alterou o RF-027; P-05 alterou o RF-010 |
| Q-29 | Aprovar AP-02 a AP-05 como base da PoC-01? | Aprovados (DEC-54), sujeitos às medições; aprovados em definitivo com o encerramento da PoC-01 (DEC-71) |
