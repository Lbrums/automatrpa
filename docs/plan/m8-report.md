# Relatório do marco M8 — Operação e candidata à v1

**Estado:** **Não entregue.** O código do marco está na `main` (PRs #155 a #160), mas três dos quatro critérios de saída dependem de ações dos mantenedores: o servidor de referência, a avaliação dos critérios de publicação e o R-11. Este relatório registra o que foi feito e verificado, e o que falta. O M8 não entra em `eng/milestones.json` enquanto a saída não for cumprida.

**Issues do marco (marco 6 do GitHub):** #147 (backup e restauração), #148 (atualização com drenagem), #149 (rotas descontinuadas), #150 (carga e duração), #151 (versão assinada, SBOM e *build* reproduzível), #152 (acessibilidade e guias), #153 (quotas de disco e limite de taxa, DEC-146) e #154 (aceite e fechamento).

**PRs do marco:**

- #155: backup e restauração pela CLI local (CA-018.4; DEC-145).
- #156: limite de taxa da API e quotas de disco (RF-017, RF-010; DEC-146, DEC-147).
- #157: rotas descontinuadas com `Deprecation`, `Sunset` e 410 depois da data (CA-017.5; DEC-148).
- #158: atualização do core e do agente com backup antes e drenagem (RNF-010; DEC-149).
- #159: *build* reproduzível, SBOM CycloneDX e assinatura ECDSA dos artefatos (RNF-012; DEC-150).
- #160: revisão de acessibilidade, guias de uso e teste de carga em escala de CI (RNF-013, RNF-016, RNF-018, RNF-014; DEC-151).

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-018.4, CA-017.5 (com uma rota de teste descontinuada) e o teste de atualização com execuções em andamento | **Cumprido no CI** (Linux, Windows Server 2022 e 2025). `BackupRestoreTests` (CA-018.4), `PublicApiTests.Deprecation` com duas rotas só de teste (CA-017.5) e `CoreRestartTests.RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication`. A troca do binário do serviço é testada no Windows do CI (`ServiceInstallerTests`). **Ainda não verificado:** uma restauração entre dois Windows Servers e uma atualização numa instalação real |
| O RNF-014 passa no servidor de referência | **Pendente de ação humana.** O teste em escala de CI passa: 200 fluxos e 200 disparos em menos de um minuto, 20 tentativas ao mesmo tempo, despacho p95 de 242 ms e `GET /runs` p95 de 66 ms num Linux de 4 vCPU (`docs/quality/load-test.md`). No runner Linux do GitHub (2 vCPU) também passa. No runner Windows Server 2022 do GitHub (2 vCPU) falha: 24 de 220 execuções foram interrompidas porque o agente ficou sem confirmação do sinal de vida por 7 s (regra 3 da ADR-007), e `GET /runs` teve p95 de 1,3 s. O teste pede 20 execuções em 2 vCPU, 8 vezes o limite padrão do instalador para essa máquina (DEC-70), e o PoC-01 já tinha visto o mesmo comportamento com 20 execuções em 4 vCPU. Faltam o servidor de 16 vCPU e 32 GB, a carga mista do PoC-01 e a duração de 24 horas |
| Os seis critérios do Relatório de Descoberta para publicar a v1 estão cumpridos | **Pendente da avaliação dos mantenedores.** Ver a seção 2 |
| O R-11 está resolvido antes de tornar o repositório público | **Pendente de ação humana:** a verificação do nome e o registro da marca |

## 2. Critérios de publicação da v1 (Relatório de Descoberta, seção 3)

| Critério (proposto na descoberta) | Situação verificada |
| --- | --- |
| Cenários de demonstração web, API e dados executam automaticamente no CI | Executam no CI do Windows desde o M3, com os serviços instalados (CA-013.1) |
| Nenhum endpoint responde sem autenticação; o tráfego exige TLS | Rota sem credencial responde 401. A única exceção é `GET /health/live`, que o RNF-002 admite (Q-AP.8), além das rotas de login, que recebem a própria credencial (`POST /tokens`, `POST /session`). TLS 1.2 ou superior em todo o tráfego (RNF-002). Cabe aos mantenedores confirmar que isso atende ao critério |
| Varredura de dependências e de segredos sem achados críticos abertos | O *job* `supply-chain` do CI passou no PR #160: auditoria do NuGet e do npm, licenças e gitleaks |
| Contrato de etapa documentado e versionado como 0.x (instável) | O contrato está documentado (`docs/architecture/step-contract.md`), mas foi aceito como `v1` (DEC-89). Os mantenedores precisam decidir se o critério muda ou se o contrato é publicado como instável |
| Uma pessoa sem contato com os mantenedores instala a plataforma seguindo só a documentação | **Não feito.** Os guias estão em `docs/guides/`, mas o teste com uma pessoa de fora é uma ação humana |
| Arquivos de governança publicados | Existem (LICENSE, CONTRIBUTING, CODE_OF_CONDUCT, SECURITY, GOVERNANCE). A publicação depende do R-11 |

## 3. Desvios e achados

- **Reprodutibilidade:** o primeiro CI do *job* `reproducible` mostrou que `AutomatRpa.Core.Orchestration.dll` mudava entre duas compilações limpas. O gerador de `[LoggerMessage]` grava as classes de um assembly em ordem variável. As mensagens foram reunidas numa única classe, e um teste de arquitetura impede a volta do problema (PR #159).
- **Limite de taxa:** o padrão de 120 requisições por minuto por identidade (DEC-147) fica abaixo de um único cliente que dispara 200 execuções num minuto. O teste de carga desliga o limite, e o guia de operação indica `--api-requests-per-minute` ou várias contas de serviço.
- **Carga no Windows:** o core responde ao sinal de vida na ordem do fluxo do agente, sob a mesma trava dos resultados e dos logs. Sob carga, a confirmação espera atrás deles e o *lease* expira. Responder ao sinal de vida antes das outras mensagens deixaria o *lease* menos sensível à carga, mas muda o comportamento do protocolo (ADR-007). Fica como proposta para os mantenedores.
- **LGPD:** nenhuma rota ou comando altera ou exclui uma conta de usuário; só os papéis podem ser revogados. Fica como proposta de requisito para os mantenedores (`docs/guides/security-privacy.md`).
- **RNF-017:** os guias foram escritos em inglês, pela DEC-15, mas o RNF-017 pede a documentação de uso em pt-BR. A decisão é dos mantenedores.
- **Acessibilidade:** falta a passagem com o leitor de tela NVDA, o alto contraste do Windows, o contraste do tema escuro e o julgamento do 2.2.1 (`docs/quality/accessibility-review.md`).

## 4. Ações que dependem dos mantenedores

1. Fornecer o servidor de referência e rodar nele o teste do RNF-014 e a duração de 24 horas.
2. Criar a chave de assinatura da versão, o segredo `RELEASE_SIGNING_KEY` e o arquivo `eng/release-signing-key.pub.pem` (`docs/operations/release.md`).
3. Validar uma restauração entre dois Windows Servers e uma atualização numa instalação real.
4. Avaliar os critérios de publicação da seção 2, inclusive a versão do contrato de etapa e os endpoints sem autenticação.
5. Resolver o R-11.
6. Confirmar as decisões provisórias DEC-145 a DEC-151 e decidir sobre os achados da seção 3.
