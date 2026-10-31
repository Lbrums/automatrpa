# ADR-006 — Mecanismo de isolamento de execução no Windows

**Estado:** Proposta em 30/10/2026. As evidências da Trilha A não constam deste repositório (DEC-66). Por isso, esta proposta se apoia no protótipo PoC-04 (branch `poc/poc-04-isolation`, nunca integrada; DEC-50), que mediu funcionamento e custo de cada mecanismo no Windows Server 2019, 2022 e 2025. A aceitação depende da suíte de etapas de violação da Trilha A, que fica com a equipe (DEC-60), rodar contra o mecanismo proposto nas três versões (seção Validação).
**Decisões relacionadas:** DEC-50, DEC-53, DEC-55, DEC-60, DEC-63, DEC-66, DEC-69, DEC-70
**Requisitos afetados:** RNF-004, RF-012, RF-029, RF-010 (P-05), RF-013, CA-024.3, RNF-014

## Contexto

O RNF-004 exige que o core nunca execute código de etapa (AP-01). Cada tentativa roda no agente:

- em processo próprio;
- com uma conta de privilégio mínimo;
- com limites de CPU, memória e tempo;
- com um diretório próprio.

O critério de aceitação diz que uma etapa maliciosa de teste não lê arquivos de outra tentativa, do agente nem do core, e é encerrada ao exceder limites. O código de etapa não é confiável (modelo de ameaças: T-04, T-07; T-03 pela rede).

Restrições já aprovadas, que esta ADR não reabre:

- Windows Server 2019, 2022 e 2025, no próprio servidor ou em servidores de agentes (DEC-45, DEC-49).
- Agente em C# como serviço Windows com conta própria sem administrador (RF-012, ADR-003); contrato agente–etapa por entrada e saída padrão, segredos só pela entrada padrão (ADR-007 Parte 2).
- Etapas em Python, com Playwright e Chromium sem interface para automação web (DEC-06, DEC-13, RF-013).
- Meta de despacho de 2 s no p95 (RNF-014) e servidor de referência de 16 vCPU (DEC-70); a prioridade dos processos de etapa é insumo desta ADR (DEC-63).
- Controle de saída de rede por vaga, aplicado no sistema operacional (RF-029, P1); o mecanismo é decidido junto com esta ADR.

O plano da PoC-01 listava quatro mecanismos (Job Object, conta por vaga, permissões por tentativa e contêiner Windows) e a suíte de dez violações. A Trilha A foi considerada concluída pelos mantenedores com as evidências fora do repositório (DEC-66). Para não decidir às cegas, o PoC-04 mediu o que é possível medir sem a suíte: com que identidade a etapa roda, se Python e Chromium funcionam, quanto custa a partida e se a regra de rede por vaga funciona.

## Alternativas

Todos os mecanismos medidos têm em comum um Job Object por tentativa, com:

- encerramento conjunto quando o agente fecha o Job;
- limites de memória do Job e de número de processos;
- sem saída do Job (*breakaway*);
- notificações por porta de conclusão;
- herança só das três pontas de pipe.

| Opção | A favor | Contra |
| --- | --- | --- |
| M0. Só Job Object (etapa na conta do agente) | Mais simples; limites e encerramento conjunto | A etapa roda com a identidade do agente: lê o diretório do agente, a credencial dele e as outras tentativas. Não atende ao RNF-004 |
| M1. Job Object + conta local por vaga | Separação de arquivos e processos por usuário do Windows; regra de firewall por usuário (RF-029); custo sem diferença mensurável | A conta de integridade média ainda grava onde o Windows permite a qualquer usuário (por exemplo, pastas públicas e temporárias do sistema) |
| **M2. M1 + token de integridade baixa** | Tudo de M1, e a etapa só grava em objetos com rótulo baixo: o diretório da tentativa. Funciona com Python, Playwright e Chromium nas três versões, sem custo mensurável | Exige o rótulo no diretório da tentativa na criação e permissões de travessia nos diretórios pai (F-4, F-5) |
| M3. M1 + AppContainer por vaga | Isolamento mais forte de arquivos, registro, objetos nomeados e rede por pacote | Não funciona com APIs documentadas: o perfil do AppContainer precisa estar no registro do usuário da vaga, que não está carregado; criar o processo é recusado (F-7) |
| M4. AppContainer na conta do agente (sem contas de vaga) | Dispensa contas e senhas; Python funciona; a regra de firewall por pacote funciona | O Playwright não inicia o Chromium, mesmo com quatro contornos (pipes nomeados do asyncio e do Node.js, caminhos reais, diretório temporário) (F-7) |
| Contêiner Windows (processo ou Hyper-V) | Isolamento de sistema de arquivos e rede por contêiner | Não medido no PoC-04. Exige o recurso de contêineres, um motor (Docker ou containerd) e imagens de gigabytes alinhadas à versão de cada host. Hyper-V exige virtualização aninhada em nuvem. H-04 continua sem prova. Peso operacional desproporcional para uma instalação em um servidor (DEC-49) |

## Decisão

Proposta: **M2**. Cada tentativa roda num Job Object, sob a conta local da vaga do agente, com o token rebaixado para integridade baixa, num diretório próprio criado com permissões explícitas. Ao fim da tentativa, o agente encerra o Job, encerra o que restar sob a conta da vaga e apaga o diretório. A saída de rede (RF-029) é controlada por regra do Firewall do Windows por conta de vaga.

### Regras

1. **Contas de vaga.**
   - O instalador cria uma conta local por vaga, sem grupo além do padrão, com senha aleatória longa.
   - Direitos da conta: só "fazer logon como lote", com negação de logon interativo, de rede e de área de trabalho remota.
   - A senha fica protegida com DPAPI no escopo da conta do agente, num arquivo legível só pelo agente, por SYSTEM e por Administradores. Nunca aparece em linha de comando, variável de ambiente ou log.
   - A rotação é feita pela CLI local (RF-018), com auditoria (RF-020).
   - Nunca usar logon de serviço para a vaga: ele dá integridade alta e o privilégio de personificação (F-1).
2. **Agente.**
   - O agente faz o logon de cada vaga uma vez, na partida, e guarda o token.
   - Na hora de criar o processo, duplica o token e o rebaixa para integridade baixa.
   - A conta do serviço do agente recebe os direitos de substituir o token de processo e de ajustar cotas, verificados pelo instalador (F-2).
3. **Criação do processo.**
   - O processo é criado suspenso, atribuído ao Job e só então retomado.
   - O ambiente é montado do zero: `TEMP`, `USERPROFILE` e `APPDATA` apontam para o diretório da tentativa, sem segredos (ADR-007).
   - Herdam-se só as três pontas de pipe.
   - O agente concede às contas de vaga acesso à estação de janela e à área de trabalho dele, necessário para o navegador (F-10).
4. **Job Object.**
   - Limites: encerramento conjunto ao fechar o Job, encerramento em exceção não tratada, sem *breakaway*, limite de memória do Job e limite de processos.
   - Notificações pela porta de conclusão: ao exceder memória ou número de processos, o agente encerra o Job e registra a falha da tentativa como limite excedido (RNF-004).
   - Teto rígido de CPU por Job disponível como configuração, desligado por padrão.
   - Prioridade normal: a Trilha C não mediu ganho com prioridade abaixo do normal (DEC-70).
   - Os valores padrão estão na Q-06.3.
5. **Diretório da tentativa.**
   - Criado com o descritor completo, porque um descritor passado na criação substitui a herança (F-3). Entradas:
     - agente, SYSTEM e Administradores: controle total;
     - conta da vaga: modificar;
     - `OWNER RIGHTS`: modificar, para a etapa não poder trancar arquivos contra o agente;
     - rótulo de integridade baixa com herança, aplicado na criação (F-4).
   - Os diretórios pai concedem só atravessar e ler atributos às contas de vaga, sem listar (F-5).
6. **Fim da tentativa.**
   - O agente encerra o Job e espera zero processos ativos.
   - Em seguida, personificando a vaga, encerra os processos da conta da vaga que estejam fora do Job.
   - Por fim, apaga o diretório.
   - Uma vaga roda uma tentativa por vez.
7. **Diretórios do agente e do core.**
   - ACL protegida, sem herança, definida pelo instalador por API e verificada depois de aplicada (F-6).
   - Ambientes Python e navegadores: leitura e execução para as vagas; escrita só para o agente (RF-012, CA-024.3).
8. **Saída de rede (RF-029).**
   - Uma regra de bloqueio de saída do Firewall do Windows para as contas de vaga (`-LocalUser`) cobre todo destino fora da lista permitida do ambiente (F-9).
   - O agente traduz a lista do ambiente em endereços e atualiza a regra quando a lista muda.
   - Nomes de host, registro e auditoria do bloqueio ficam para a implementação do RF-029.
9. **Navegador.** A escolha entre o *sandbox* próprio do Chromium e as restrições de interface do Job está na Q-06.2 (F-8).

## Justificativa

Critérios, em ordem:

1. Funcionar com Python, Playwright e Chromium nas três versões.
2. Separar identidade, arquivos e processos entre tentativas, agente e core (RNF-004).
3. Custo de partida compatível com o despacho de 2 s (RNF-014).
4. Operação viável numa instalação em um único servidor.

Resultados do PoC-04 (30/10/2026; uma VM `Standard_B2s_v2` por versão, com 2 vCPU, Defender ativo, .NET 10.0.13, Python 3.13.7 e Playwright 1.64.0):

| Versão | Mecanismo | Identidade da etapa | Python (p50 / p95 ms) | Chromium (p50 / p95 ms) | Dois Chromium simultâneos (p50 ms) |
| --- | --- | --- | --- | --- | --- |
| 2019 | M0 | conta do agente, média | 76 / 93 | 1.581 / 1.615 | 2.704 |
| 2019 | M1 | conta da vaga, média | 77 / 98 | 1.578 / 1.592 | 2.717 |
| 2019 | **M2** | conta da vaga, **baixa** | 77 / 86 | 1.585 / 1.615 | 2.703 |
| 2022 | M0 | conta do agente, média | 80 / 97 | 1.174 / 1.187 | 2.031 |
| 2022 | M1 | conta da vaga, média | 81 / 106 | 1.176 / 1.185 | 1.993 |
| 2022 | **M2** | conta da vaga, **baixa** | 81 / 93 | 1.180 / 1.192 | 1.990 |
| 2025 | M0 | conta do agente, média | 77 / 89 | 1.226 / 1.237 | 2.085 |
| 2025 | M1 | conta da vaga, média | 77 / 95 | 1.219 / 1.244 | 2.040 |
| 2025 | **M2** | conta da vaga, **baixa** | 77 / 92 | 1.227 / 1.250 | 2.059 |

- Nas três versões, M3 não cria o processo e M4 roda Python mas não o Chromium.
- Preparar o diretório da tentativa custa cerca de 2 ms, e o fim da tentativa outros 2 ms. O logon da vaga custa de 0,7 a 1,9 ms, pago uma vez por vaga.
- A memória de pico do navegador por tentativa ficou entre 222 e 232 MB em todos os mecanismos.
- Todos os diretórios de tentativa foram removidos, e nenhum processo ficou no Job depois do encerramento.
- A regra de firewall por conta de vaga bloqueou o destino fora da lista e manteve o permitido nas três versões.

M2 é o mecanismo mais restritivo que funciona com toda a pilha da v1, e o custo dele não se distingue de M0. O AppContainer daria isolamento mais forte, mas exigiria mudanças em componentes de terceiros (asyncio do Python e libuv do Node.js) e não funciona com a conta da vaga por APIs documentadas. Contêineres Windows trariam o peso de um motor de contêineres e de imagens por versão do sistema, sem medição que o justifique (AP-02, CLAUDE.md: nada de nova infraestrutura sem razão medida).

## Consequências

- **Positivas:**
  - Identidade, arquivos e processos separados por vaga, com a etapa sem privilégios.
  - Gravação restrita ao diretório da tentativa por desenho do Windows (integridade baixa).
  - Limites e encerramento garantidos pelo Job, mesmo se o agente morrer (ADR-007 Parte 2).
  - Base pronta para o RF-029 no sistema operacional.
  - Custo de partida desprezível.
- **Negativas e custos assumidos:**
  - O instalador gerencia contas locais e senhas de vaga (criação, direitos, rotação e remoção na desinstalação).
  - O instalador define e verifica ACLs em vários diretórios.
  - O agente precisa de dois direitos de usuário além do padrão.
  - As vagas compartilham a estação de janela do agente.
  - Integridade baixa não impede a leitura de arquivos legíveis por qualquer usuário. A proteção de leitura vem das ACLs explícitas, e a suíte da Trilha A precisa confirmá-la.
- **O que precisa ser feito ou revisado:**
  - Módulo de plataforma Windows do agente (AP-08) com este mecanismo atrás de uma interface de isolamento.
  - Instalador com contas, direitos e ACLs verificadas.
  - Guia de segurança com o que o mecanismo cobre e o que não cobre (T-03 até o RF-029, T-07).
  - Atualizar o T-04 do modelo de ameaças quando a suíte confirmar a contenção.
  - Repetir a rampa no servidor de referência com M2 (R-18).

## Validação

O que reabre esta ADR:

- Falha de contenção numa das dez violações da suíte da Trilha A.
- Custo de partida acima do orçamento de 2 s no servidor de referência.
- Uma versão nova do Windows ou do Playwright que mude F-1, F-5, F-7 ou F-8.

### Resultado do protótipo (PoC-04, 30/10/2026)

Código, dados brutos e achados F-1 a F-11 em `FINDINGS.md`, na branch `poc/poc-04-isolation`.

**Medido nas três versões:**

- identidade da etapa por mecanismo;
- funcionamento de Python e Chromium;
- custo de partida do Python e do Chromium, isolados e com dois em paralelo;
- *sandbox* do Chromium com e sem restrições de interface do Job;
- regra de saída por conta de vaga;
- procedimento de fim de tentativa.

**Não medido:**

- a suíte das dez violações (DEC-60, DEC-66);
- teto de CPU e limites de memória e de processos sob uma etapa real;
- contêineres Windows;
- o servidor de referência e 20 tentativas simultâneas;
- o agente como serviço Windows (no protótipo ele rodou como tarefa agendada sob a conta do agente).

**Condições para aceitar:**

1. A suíte das dez violações da Trilha A roda contra M2 nas três versões e todas ficam contidas e registradas. O executável do PoC-04 aceita qualquer script de etapa.
2. Os mantenedores respondem às questões abaixo.

## Questões para os mantenedores

| ID | Questão | Recomendação |
| --- | --- | --- |
| Q-06.1 | Adotar M2 (conta por vaga, integridade baixa e Job Object) como mecanismo da v1? | Sim |
| Q-06.2 | O *sandbox* próprio do Chromium só funciona sem as restrições de interface do Job (F-8). Ligar o *sandbox* do Chromium e não aplicar as restrições de interface, ou o inverso? | Ligar o *sandbox* do Chromium (padrão do SDK) e não aplicar as restrições de interface: o risco de páginas maliciosas (T-07) pesa mais que o acesso à área de transferência e aos átomos de uma estação de janela não interativa |
| Q-06.3 | Limites padrão por tentativa? | Memória do Job 2 GB, 64 processos, sem teto de CPU, configuráveis por tipo de etapa e por instalação; o tempo continua com o tempo limite da etapa (RF-003) |
| Q-06.4 | Contêineres Windows fora da v1? | Sim; reavaliar com o executor de desktop da v2 (H-01, H-04) |
| Q-06.5 | Rotação das senhas de vaga? | Pela CLI local, sob demanda e na atualização do agente, com auditoria; sem rotação automática na v1 |
