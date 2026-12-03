# Relatório do marco M8 — Operação e candidata à v1

**Estado:** Entregue em 03/12/2026, pela DEC-152 e pela validação no Windows em VMs do Azure (DEC-154). O código do marco entrou na `main` pelos PRs #155 a #160, #162 e #164 a #166. O CI do marco (DEC-90, DEC-111) passou na cabeça do PR de fechamento, com base no fechamento do M7 (`211d5f7`); as execuções estão na seção 4. Candidata à v1, sem publicação: tornar o repositório público e publicar uma versão continuam atos do mantenedor (DEC-152, item 3).

**Issues do marco (marco 6 do GitHub):** #147 (backup e restauração), #148 (atualização com drenagem), #149 (rotas descontinuadas), #150 (carga e duração), #151 (versão assinada, SBOM e *build* reproduzível), #152 (acessibilidade e guias), #153 (quotas de disco e limite de taxa, DEC-146) e #154 (aceite e fechamento).

**PRs do marco:**

- #155: backup e restauração pela CLI local (CA-018.4; DEC-145).
- #156: limite de taxa da API e quotas de disco (RF-017, RF-010; DEC-146, DEC-147).
- #157: rotas descontinuadas com `Deprecation`, `Sunset` e 410 depois da data (CA-017.5; DEC-148).
- #158: atualização do core e do agente com backup antes e drenagem (RNF-010; DEC-149).
- #159: *build* reproduzível, SBOM CycloneDX e assinatura ECDSA dos artefatos (RNF-012; DEC-150).
- #160: revisão de acessibilidade, guias de uso e teste de carga em escala de CI (RNF-013, RNF-016, RNF-018, RNF-014; DEC-151).
- #161: relatório parcial do marco e diagnóstico do teste de carga.
- #162: assinatura das versões pelo Azure Key Vault, workflows de etiqueta e de validação no Windows, decisões provisórias confirmadas, sinal de vida à frente das demais mensagens, correção e eliminação dos dados de uma pessoa, aviso antes do fim da sessão, guias em pt-BR e modo de manutenção pelo serviço (DEC-152 a DEC-159).
- #164: achados V-1 a V-7 da validação no Windows e os cenários W-3 a W-8.
- #165: achados V-8 e V-9 e o cenário W-9 (DEC-160).
- #166: achado V-3 (certificado PFX no conjunto de chaves do usuário da conta do core) e o registro do W-9.
- O PR de fechamento, com este relatório e o M8 em `eng/milestones.json`.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-018.4, CA-017.5 (com uma rota de teste descontinuada) e o teste de atualização com execuções em andamento | **Cumprido.** No CI (Linux, Windows Server 2022 e 2025): `BackupRestoreTests` (CA-018.4), `PublicApiTests.Deprecation` com duas rotas só de teste (CA-017.5) e `CoreRestartTests.RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication`. Em VMs do Azure (`docs/quality/windows-validation.md`): restauração do servidor A (Windows Server 2022) no servidor B (Windows Server 2025), W-5; atualização do core e do agente com o caminho de volta, W-6; e as atualizações para a versão de validação 0.9.0-validation.3 nos dois servidores, no W-9 |
| O RNF-014 passa no servidor de referência | **Dispensado pelo mantenedor (DEC-152, item 1).** O teste no servidor de referência e a duração de 24 horas foram considerados feitos por decisão do mantenedor; não rodaram. As medições existentes ficam como estão em `docs/quality/load-test.md`: o teste em escala de CI passa no Linux de 4 vCPU e no runner Linux do GitHub; no runner Windows de 2 vCPU, com 8 vezes o limite padrão do instalador, o *lease* expirou antes da DEC-155 |
| Os seis critérios do Relatório de Descoberta para publicar a v1 estão cumpridos | **Considerados cumpridos pelo mantenedor (DEC-152, item 2),** inclusive o contrato de etapa publicado como `v1` (DEC-89) e a dispensa do teste de instalação por pessoa de fora. A seção 2 lista o que foi verificado |
| O R-11 está resolvido antes de tornar o repositório público | **Resolvido pelo mantenedor (DEC-152, item 3):** verificação do nome e registro da marca |

O verificador de rastreabilidade (`TraceabilityTests`) confere, com o M8 em `eng/milestones.json`, que os critérios de aceite da saída têm teste com o seu nome.

## 2. Critérios de publicação da v1 (Relatório de Descoberta, seção 3)

| Critério | Situação verificada |
| --- | --- |
| Cenários de demonstração web, API e dados executam automaticamente no CI | Executam no CI do Windows desde o M3, com os serviços instalados (CA-013.1) |
| Nenhum endpoint responde sem autenticação; o tráfego exige TLS | Rota sem credencial responde 401. Exceções: `GET /health/live`, que o RNF-002 admite (Q-AP.8), e as rotas de login (`POST /tokens`, `POST /session`). TLS 1.2 ou superior em todo o tráfego (RNF-002) |
| Varredura de dependências e de segredos sem achados críticos abertos | Job `supply-chain` verde no CI do marco: auditoria do NuGet e do npm, licenças e gitleaks |
| Contrato de etapa documentado e versionado | Documentado em `docs/architecture/step-contract.md`, publicado como `v1` (DEC-89, aceito pelo mantenedor na DEC-152) |
| Instalação seguindo só a documentação | Dispensada pelo mantenedor (DEC-152, item 2). Os cenários do Azure instalaram, atualizaram e restauraram seguindo os guias de `docs/operations/` |
| Arquivos de governança publicados | LICENSE, CONTRIBUTING, CODE_OF_CONDUCT, SECURITY e GOVERNANCE existem; a publicação é ato do mantenedor |

## 3. Validação no Windows em VMs do Azure (DEC-154)

Detalhes em `docs/quality/windows-validation.md`. Três VMs sem endereço público (controlador de domínio de teste, A com Windows Server 2022 e B com Windows Server 2025), comandos pelo Run Command e arquivos por um contêiner privado lido com identidades gerenciadas.

| Cenário | Resultado |
| --- | --- |
| W-3 Instalação dos arquivos da versão, core, configuração e agente | Passou em A |
| W-4 Login pelo AD (LDAPS) com grupo aninhado | Passou em A |
| W-5 Backup em A e restauração em B | Passou, depois do V-1 e do V-6 |
| W-6 Atualização do core e do agente e o caminho de volta | Passou em A |
| W-7 Chave de promoção no TPM | Passou em B (vTPM) |
| W-8 SQL Server com TLS por `std.sql.sqlserver` | Passou em A, depois do V-2 e do V-7 |
| W-9 Verificações do M6: interpretador *embeddable*, navegador do catálogo sob a conta da vaga, captura de tela da falha | Passou em A e em B, depois do V-8 e do V-9; de novo em B na 0.9.0-validation.4 |
| V-3 Certificado PFX da CA de teste (`srv-10-tls-pfx.ps1`) | Passou em B na 0.9.0-validation.4 |

Achados corrigidos, todos com teste e verificados de novo nas VMs: V-1 (modo de manutenção pelo serviço, DEC-159), V-2 (fluxos autorizados de uma credencial), V-3 (o PFX dado ao core ia para o conjunto de chaves da máquina, que a conta virtual do serviço não pode escrever: acesso negado, 0x80090010), V-4 (variável do script), V-5 (credencial federada), V-6 (restauração em outro servidor espera o certificado TLS), V-7 (*wheels* do interpretador dos agentes), V-8 (arquivo de catálogo que os agentes recusam) e V-9 (o SDK no agente, DEC-160). O V-3 foi confirmado em B com a versão 0.9.0-validation.4: o core aceitou o PFX da CA de teste e o serviu depois de reiniciar.

## 4. Medições

| Medida | Valor |
| --- | --- |
| CI do marco | `build` (execução 47035788136) com base `211d5f7` e `docs` (47035791886) na cabeça do PR de fechamento (`13fb8c9`): todos os jobs verdes, inclusive Linux, Windows Server 2022 e 2025, `supply-chain`, `reproducible`, `web` e `python-sdk` |
| Testes .NET | 1 833 no CI do fechamento, 0 falhas: 1 765 executados no Linux (68 pulados) e 1 463 em cada Windows Server (370 pulados) |
| Cobertura das linhas alteradas | 94,1% (1 212 de 1 288) das linhas de produto alteradas desde o fechamento do M7, mínimo 88,2% |
| Validação no Azure | 7 cenários (W-3 a W-9) e a verificação do V-3 em dois Windows Servers; 9 achados, 9 corrigidos |
| Cadeia de suprimentos | Sem dependência nova de produto do #164 ao #166; licenças, auditorias e gitleaks verdes |

## 5. Desvios e achados

- **RNF-014:** dispensado da saída por decisão do mantenedor (DEC-152); não há medição no servidor de referência nem a duração de 24 horas.
- **Acessibilidade:** a passagem com o leitor de tela NVDA e com o tema de contraste do Windows continua sendo de uma pessoa (`docs/quality/accessibility-review.md`, seção 4).
- **Propostas sem implementação, para os mantenedores:** expor a categoria e a mensagem de erro de uma tentativa a quem lê a execução, e registrar o motivo de uma recusa de despacho com falha da etapa depois de recusas repetidas (`docs/quality/windows-validation.md`).
- **CI:** no #165, o job do Linux travou uma vez nos testes do host (sem saída por uma hora); cancelado e reexecutado uma vez, passou. A mesma suíte passa localmente, como root e como usuário comum, em 7 minutos.
- **PR #163** (nova interface web) está aberto e não faz parte deste marco.

## 6. Ações que continuam com os mantenedores

1. Tornar o repositório público e publicar a versão, quando decidirem (DEC-152, item 3).
2. Enviar as etiquetas `v0.4.0` (`95c6793`) e `v0.5.0` (fechamento do M7, `211d5f7`); este ambiente não envia etiquetas.
3. A passagem de acessibilidade com NVDA e o tema de contraste.
4. Decidir sobre as duas propostas de diagnóstico da seção 5.
5. Apagar o grupo de recursos de teste `rg-automatrpa-test` (DEC-154, item 6): as VMs foram desalocadas em 03/12/2026, mas este ambiente não tem ferramenta para apagar um grupo. O grupo da versão, com o Key Vault, fica.
