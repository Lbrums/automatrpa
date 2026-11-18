# Estratégia de testes

**Estado:** Aceita em 03/11/2026 (DEC-82). Os mantenedores aprovaram as recomendações das questões Q-TS.1 a Q-TS.8 (seção 10). Este documento é o "plano de testes" que o RNF-009 cita para a cobertura mínima. Nada aqui altera um requisito aprovado.
**Fontes:**

- requisitos: RNF-001, RNF-002, RNF-003, RNF-005, RNF-009 a RNF-014, RNF-016, RNF-017, RNF-019 e RNF-020, e os critérios de aceitação de todos os RF;
- ADRs e decisões: ADR-004 a ADR-012; DEC-55, DEC-67, DEC-70 e DEC-71;
- documentos: Modelo de dados, Especificação da API, Arquitetura v0 (AP-01 a AP-08, T-01 a T-15) e os resultados dos PoC-01 a PoC-08.

## 1. Objetivo e princípios

A estratégia diz o que testar, em que nível, em que ambiente, quando cada teste roda e o que bloqueia a integração de uma mudança. Ela segue cinco princípios:

1. **Cada critério de aceitação vira ao menos um teste automatizado**, com o nome dele (por exemplo, `CA_009_4_returning_agent_cannot_complete_reassigned_step`, regra 3 do CLAUDE.md). Um verificador no CI cruza a especificação com os testes (seção 7).
2. **O Windows Server é o alvo de verdade** (RNF-001). O que é específico do Windows (isolamento, serviços, CNG, firewall, IIS) só conta como verificado quando rodou no Windows Server 2022 ou 2025, as versões testadas no CI (DEC-87). O Linux serve para a lógica que não depende de plataforma (AP-08) e para a velocidade.
3. **Os testes de falha injetada e de recuperação são permanentes** (RNF-005, R-15, DEC-71). O núcleo durável é próprio e é o maior risco técnico do projeto.
4. **Os testes nunca usam dados reais.** Segredos, empresas, pessoas e certificados são obviamente falsos. Segredos "canário" com padrão conhecido permitem procurar vazamentos (RNF-003, CA-020.3).
5. **Um teste instável é um defeito.** Ele é corrigido, não silenciado. Não se repete um teste até passar, nem se desliga um teste para o CI ficar verde (seção 8).

## 2. Níveis de teste

| Nível | O que cobre | Onde roda | Ferramentas propostas |
| --- | --- | --- | --- |
| N0. Verificações estáticas | Formatação, analisadores, tipos estritos (RNF-019), dependências entre módulos (RNF-020), vocabulário dos esquemas publicados (ADR-011), *lint* do OpenAPI, licenças, vulnerabilidades e segredos no código (RNF-012) | Linux | `dotnet format`, analisadores do .NET, `tsc --strict`, ESLint, Ruff e mypy (SDK), Redocly CLI, verificador de dependências entre módulos, varredura de licenças, de vulnerabilidades e de segredos |
| N1. Unidade | Regras puras: expressões CEL e extensões (ADR-005), validador do fluxo, máquinas de estados, fila e prioridade, agendas e calendários com fusos (RNF-007), autorização, formato do cofre (ADR-012), manifesto e envelope da promoção (ADR-010), códigos de erro | Linux e Windows | xUnit; testes de propriedade para máquinas de estados, agendas e parsers; Vitest na interface; pytest no SDK |
| N2. Componente | Um módulo com as dependências reais da máquina: SQLite real (ADR-004), API em processo com autenticação e autorização, canal de eventos (ADR-009), agente com etapas de teste em processo separado, suíte de conformidade do contrato de etapa (CA-004.1, CA-004.2) | Linux e Windows | xUnit com host da API em memória; etapas de teste em Python e numa segunda linguagem sem SDK |
| N3. Plataforma Windows | Isolamento (suíte de contenção dos onze casos, ADR-006), contas de vaga, Job Objects, regras de firewall (RF-029), chaves CNG e TPM (ADR-010, ADR-012), serviços do Windows, IIS na frente (ADR-008, ADR-009) | Windows Server 2022 e 2025 por PR e no fechamento manual (DEC-111) | xUnit; scripts do PowerShell para preparar a máquina |
| N4. Ponta a ponta | Instalador, core e agente como serviços, interface no navegador, CLI e SDK contra uma instalação real: casos de uso UC-01 a UC-09 | Windows Server, fechamento manual e antes da versão (DEC-111) | Playwright (interface, ADR-008), CLI, SDK |
| N5. Falha e recuperação | Queda do core, do agente e da rede em cada ponto de injeção; reconciliação; retomada (RF-009, RNF-005, ADR-007) | Linux e Windows; subconjunto por PR, completo no fechamento (DEC-111) | Pontos de injeção nas compilações de teste e encerramento forçado de processos (Q-TS.4) |
| N6. Carga e duração | RNF-014: 200 fluxos e 200 disparos no mesmo minuto, 20 execuções simultâneas, latências p95, 24 h de memória estável | Windows Server, curta e 24 h no fechamento do M8 e antes da versão; servidor de referência antes da 1.0 (DEC-67, DEC-111) | Gerador de carga próprio, como na Trilha C da PoC-01 |
| N7. Segurança | Matriz de permissões inteira pela API (CA-019.1), rotas sem credencial (RNF-002), vazamento de segredos (RNF-003, CA-011.1, CA-020.3), injeção na interface (T-09), adulteração de pacotes (CA-027.2), robustez de parsers (fuzzing), TLS antigo recusado | Linux e Windows; matriz e vazamento por PR | Testes gerados do OpenAPI; segredos canário; fuzzing; varredura de TLS |
| N8. Atualização, migração e backup | Migração só para frente com backup antes (RNF-010), atualização com execuções em andamento, restauração num servidor limpo (CA-018.4, ADR-012), retenção e apagamento definitivo (CA-010.5) | Windows Server, fechamento manual e antes da versão (DEC-111) | Instalações das versões N-1 e N |
| N9. Compatibilidade | Versões do contrato de etapa e da API (RNF-011, CA-017.5); diferença incompatível no OpenAPI; codificações de arquivo (RNF-008) | Linux | Comparação do OpenAPI com a versão publicada; matriz de versões do contrato |
| N10. Acessibilidade e i18n | Verificação automática sem erros críticos (RNF-013), nenhum texto fixo no código (CA-016.3, RNF-017) | Linux (navegador sem interface) e Windows (Edge e Firefox no fechamento, DEC-111) | axe-core com Playwright; verificador de textos fixos |

Algumas verificações precisam de uma pessoa:

- a revisão manual das telas principais para o WCAG 2.2 AA (RNF-013);
- o teste exploratório antes de cada versão;
- a revisão do guia de instalação, incluindo a guarda da chave de recuperação (ADR-012).

## 3. Testes por área de risco

As áreas abaixo têm testes específicos que vêm dos PoC e das ameaças. A coluna "Base" diz de onde vem o caso inicial.

| Área | Testes obrigatórios | Base |
| --- | --- | --- |
| Núcleo durável (RF-009, RNF-005, R-15) | Queda do core e do agente em cada ponto de injeção, com a verificação de que nenhuma etapa concluída roda de novo; ficha de posse (AP-05); reconciliação no `Hello`; caixa de saída do agente; lease (DEC-69); retomada manual (CA-009.6) | Trilha B da PoC-01 |
| Máquinas de estados (RF-023) | Toda transição da tabela `state_machine` aceita, e toda outra recusada, pelo banco e pela API (CA-023.1) | Modelo de dados, `check_schema.py` |
| Isolamento (RNF-004, ADR-006) | Os onze casos da suíte de contenção, contidos no 2022 e no 2025 (DEC-87); limites de memória e de processos; limpeza da vaga | PoC-04 |
| Saída de rede (RF-029) | Destino fora da lista bloqueado e auditado; destino permitido alcançado (CA-029.1, CA-029.2) | Caso 11 do PoC-04 |
| Cofre (RF-011, ADR-012) | Varredura dos arquivos (CA-011.2); as seis adulterações; rotação com leitores (CA-011.5); queda no meio da rotação; restauração entre servidores (CA-018.4); recusa a uma conta comum | PoC-08 |
| Segredos em trânsito (RF-011, RNF-003) | Segredo canário entregue a uma etapa que o imprime: mascarado nos logs e nas saídas (CA-011.4); ausente das respostas da API, da auditoria, dos logs do core e do agente e dos arquivos da tentativa depois da limpeza | Modelo de ameaças, T-02 e T-03 |
| Promoção (RF-027, ADR-010) | Pacote alterado, assinado por origem não cadastrada, com caminho perigoso ou acima dos limites: recusado (CA-027.2); idempotência; hash igual ao testado (CA-027.4) | PoC-06 |
| Formato e expressões (RF-001, ADR-005, ADR-011) | Corpus de fluxos válidos e inválidos com os diagnósticos esperados; suíte oficial do JSON Schema para o vocabulário usado; limite de custo das expressões (T-15) | PoC-02 e PoC-07 |
| API e autorização (RF-017, RF-019, T-08) | Matriz completa gerada do `x-permission` de cada operação e dos papéis do RF-019 (CA-019.1); recursos de outra pasta respondem 404 (CA-019.7); token de conta de serviço revogado é recusado na hora (CA-019.4); especificação e implementação conferidas (CA-017.1) | Especificação da API |
| Eventos (RF-015, ADR-009) | Latência de até 5 s; `reset` e retomada por posição; autorização por evento (CA-015.4); o fluxo de eventos não renova a sessão | PoC-05 |
| Interface (RF-016, RF-025, ADR-008) | CSP sem `unsafe-inline`; nenhum HTML vindo de dados (T-09); diagnósticos só da API (CA-025.2); teclado e axe | PoC-03 |
| Agendas e calendários (RF-007, RF-022) | Viradas de horário de verão (CA-007.3); "5º dia útil" com feriados (CA-022.1); disparos perdidos com o core parado (DEC-29) | Testes de propriedade com fusos nomeados |
| Capacidade (RNF-014) | Fila absorve 200 disparos, 20 em paralelo, nenhum perdido ou duplicado, latências na meta; 24 h sem crescimento de memória | Trilha C da PoC-01 |

## 4. Ambientes

| Ambiente | Uso | Observação |
| --- | --- | --- |
| Linux, executor hospedado do GitHub Actions | N0, N1, N2, N5 (parte), N7 (parte), N9, N10 | Rápido. Roda a lógica que não depende do Windows |
| Windows Server 2022 e 2025, executores hospedados do GitHub Actions | N1, N2, N3 e N5 (parte) no fechamento de cada marco (DEC-90) | Os executores hospedados têm privilégio de administrador, necessário para criar contas de vaga, Job Objects e regras de firewall. **A confirmar** com o primeiro código do N3 |
| Windows Server 2019 | Nenhum teste automatizado (DEC-87) | Continua suportado (DEC-45). O GitHub retirou o executor hospedado em 30/06/2025, e os mantenedores dispensaram a VM noturna no Azure; o roteiro validado fica na branch `m0/nightly-ws2019` |
| Windows Server 2022 e 2025, VMs no Azure com vTPM | N4, N6 (curta), N8; TPM (ADR-010, ADR-012) | Mesmos scripts de provisionamento dos PoC, que criam e destroem as VMs a cada rodada |
| Servidor de referência (16 vCPU, 32 GB) | N6 completo antes da 1.0 (DEC-67, R-18) | Cota a obter pela equipe |

## 5. Quando cada teste roda

| Momento | Roda | Bloqueia |
| --- | --- | --- |
| Cada PR | Verificações locais do Linux e CI disparado manualmente para o conteúdo do PR; alterações somente de documentação executam docs. Código executa build, incluindo a matriz Windows. Registrar os resultados antes do merge (DEC-111) | Sim: sem merge com CI pendente ou falha |
| Fechamento de cada marco | No GitHub Actions, disparado à mão: N0; N1 e N2 no Linux e no Windows Server 2022 e 2025; N3 no 2022 e no 2025; o N5 completo; N4 e as suítes N6/N8 já entregues; a matriz de permissões e a varredura de segredos do N7; a cobertura das linhas alteradas desde o fechamento anterior | Sim: o marco não é declarado entregue enquanto houver falha (RNF-009, RNF-019) |
| Noturna | Substituída pela execução manual no fechamento e antes de cada versão (DEC-111); nenhuma suíte dispensada | Qualquer falha bloqueia o fechamento e a versão |
| N6 de 24 h | Execução manual no fechamento do M8 e antes da versão no Windows Server 2022; sem agendamento semanal (DEC-111) | Sim |
| Antes de cada versão | Tudo, mais a revisão manual de acessibilidade, o teste exploratório, a SBOM, a assinatura da versão e o *build* reproduzível (RNF-012) | Sim |
| Antes da 1.0 | N6 no servidor de referência (DEC-67) | Sim |

## 6. Cobertura mínima (RNF-009)

O RNF-009 pede uma cobertura mínima definida neste plano e verificada no CI. A regra aprovada (Q-TS.1, DEC-82) combina três regras:

- **Linhas alteradas:** cada PR cobre ao menos 88,2% (DEC-111; piso do M2) das linhas de código de produto que acrescenta ou muda.
- **Piso por módulo:**
  - 85% de linhas e 75% de ramos nos módulos de Orquestração, Fila e agenda, Cofre, Identidade e acesso, Promoção e Auditoria;
  - 70% de linhas nos demais módulos do core, no agente, na CLI e no SDK;
  - 60% nos módulos de plataforma do Windows, que o N3 complementa.

  O piso nunca desce sem aprovação dos mantenedores.
- **Cobertura de requisitos**, que importa mais que a porcentagem:
  - toda transição da máquina de estados tem teste;
  - toda operação do OpenAPI está na matriz de permissões;
  - todo critério de aceitação dos requisitos já implementados tem teste (seção 7).

A medição usa as compilações de teste no Linux e no Windows, somadas. Código gerado (o cliente da API, as classes do Protocol Buffers) fica fora da conta. A cobertura de mutação no núcleo durável é recomendada como P1, na execução manual do fechamento, sem bloquear (Q-TS.5, DEC-111).

## 7. Rastreabilidade dos testes

- Os testes dos critérios de aceitação levam o identificador no nome (`CA_011_5_...`) e, quando a ferramenta permite, numa característica do teste (*trait* ou *tag*).
- Um verificador no CI lê a Especificação de Requisitos e os resultados dos testes. Ele falha quando:
  - um critério de um requisito marcado como implementado na matriz de rastreabilidade não tem teste;
  - um teste cita um critério que não existe.
- A coluna Marco da matriz de rastreabilidade (DEC-83) indica o marco que implementa cada requisito, e o critério de saída de cada marco no Plano de entregas lista os critérios de aceitação. São eles que dizem ao verificador quais critérios já são obrigatórios (ver a Q-R7.1 da Revisão de coerência da Etapa 7).

## 8. Dados, isolamento e estabilidade dos testes

- **Dados falsos.** Empresas, pessoas, certificados e segredos são inventados e evidentes (`FAKE-SECRET-...`, domínios `example.test`). Segredos canário têm um padrão que a varredura procura em logs, respostas, auditoria, banco, arquivos e capturas.
- **Isolamento.** Cada teste de componente cria o seu diretório de dados, o seu banco e as suas contas, e os apaga ao fim. Nenhum teste depende da ordem nem de outro teste.
- **Relógio e aleatoriedade.** A lógica recebe o relógio e o gerador de aleatórios por interface; os testes controlam os dois. Testes de propriedade registram a semente da falha.
- **Instabilidade.** Um teste instável é tratado como defeito, com prazo de correção de cinco dias úteis (Q-TS.6). Não se aceita repetição automática que esconda a falha, nem desligar o teste para integrar.
- **Sistemas externos.** AD, SMTP, bancos da etapa SQL e sites são dublês na unidade e no componente (RNF-009, CA-014.x). No N4 eles são serviços de teste locais (por exemplo, um LDAP e um SMTP de teste), nunca sistemas reais.

## 9. Ferramentas e dependências de teste

Dependências só de teste também seguem o RNF-012: licença compatível, versão fixada com hash e justificativa no PR. Base aprovada (Q-TS.3, DEC-82):

| Uso | Ferramenta | Licença | Observação |
| --- | --- | --- | --- |
| Testes do .NET | xUnit v3 | Apache-2.0 | O PoC-01 usou xUnit 2 |
| Cobertura do .NET | coverlet | MIT | Relatório em Cobertura, somado entre Linux e Windows |
| Testes de propriedade do .NET | CsCheck | Apache-2.0 | Máquinas de estados, agendas e parsers |
| Fuzzing do .NET | SharpFuzz com libFuzzer | MIT; Apache-2.0 com exceção LLVM | Parsers do fluxo, das linhas do protocolo de etapa e do pacote de promoção; no fechamento manual, com orçamento de tempo (DEC-111) |
| Testes de mutação | Stryker.NET | Apache-2.0 | P1, fechamento manual, núcleo durável (DEC-111) |
| SDK Python | pytest | MIT | Mais Ruff e mypy no N0 |
| Interface | Vitest, Playwright, axe-core | MIT, Apache-2.0, MPL-2.0 | Já aprovados pela ADR-008 |
| API | Redocly CLI (*lint*), oasdiff (mudança incompatível) | MIT, Apache-2.0 | O mecanismo do CA-017.1 é escolhido com a primeira rota implementada |

As versões são fixadas no PR que introduzir cada ferramenta.

## 10. Questões para os mantenedores

Respostas: as recomendações abaixo foram aprovadas pelos mantenedores em 03/11/2026 (DEC-82).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-TS.1 | Cobertura mínima: 80% das linhas alteradas por PR, pisos por módulo (85% de linhas e 75% de ramos nos módulos críticos, 70% nos demais, 60% nos de plataforma) e cobertura de requisitos (seção 6)? | Sim. A cobertura de linhas alteradas evita que o piso global esconda código novo sem teste |
| Q-TS.2 | Windows Server 2019 testado em VM sob demanda no Azure, na noturna e antes de cada versão, e não em cada PR? | Sim. O executor hospedado do GitHub não existe mais, e manter um servidor próprio custa mais que uma VM por noite. **Substituída pela DEC-87:** o 2019 fica sem testes automatizados |
| Q-TS.3 | Aprovar as ferramentas da seção 9 como base? | Sim, cada uma fixada e justificada no PR que a introduzir |
| Q-TS.4 | Falhas injetadas por pontos de injeção nas compilações de teste (interface do core sem efeito na compilação de produção) mais encerramento forçado de processos de fora? | Sim, as duas. Os pontos dão precisão, e o encerramento de fora prova que nada depende de cooperação |
| Q-TS.5 | Testes de mutação como P1, na noturna, sem bloquear? | Sim. O custo de tempo é alto para cada PR |
| Q-TS.6 | Teste instável tratado como defeito com prazo de cinco dias úteis, sem repetição automática nem desligamento? | Sim |
| Q-TS.7 | O verificador de rastreabilidade (seção 7) bloqueia o PR desde o primeiro marco? | Sim. É mais barato começar com ele do que recuperar a rastreabilidade depois |
| Q-TS.8 | Os executores hospedados do Windows Server 2022 e 2025 bastam para o N3 em cada PR, ou é preciso VM própria? | Começar com os hospedados e confirmar com o primeiro código de isolamento. Se as contas de vaga ou o firewall não funcionarem neles, o N3 do PR passa para VMs do Azure |

## 11. Rastreabilidade

| Requisito | Onde é atendido |
| --- | --- |
| RNF-009 | Seções 2, 5 e 6; questão Q-TS.1 |
| RNF-001 | Seção 4; N3 e N4 no 2022 e no 2025; 2019 sem testes automatizados (DEC-87) |
| RNF-005, RF-009, R-15 | N5; seção 3 (núcleo durável) |
| RNF-002, RNF-003, RF-011, RF-019, RF-020 | N7; seção 3 (API e autorização, segredos, cofre) |
| RNF-004, RF-029 | N3; suíte de contenção |
| RNF-010, RNF-015, CA-018.4 | N8 |
| RNF-011, CA-017.1, CA-017.5 | N9 |
| RNF-012 | N0; seção 9 |
| RNF-013, RNF-017, CA-016.3 | N10 |
| RNF-014 | N6; servidor de referência antes da 1.0 |
| RNF-019, RNF-020 | N0; PR bloqueado |
