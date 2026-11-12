# Relatório do marco M2 — Isolamento e cofre no Windows

**Estado:** critério de saída cumprido em 12/11/2026. O CI do marco (DEC-90) passou na branch de fechamento em `a0b13e6`, com base no fechamento do M1 (`91f4b0a`): `build` ([execução 105](https://github.com/Lbrums/automatrpa/actions/runs/43326126852)), com Linux, Windows Server 2022 e 2025, SDK Python, testes das vagas como SYSTEM, cadeia de suprimentos e cobertura combinada, e `docs` ([execução 99](https://github.com/Lbrums/automatrpa/actions/runs/43326131719)). O marco fica entregue com o merge do PR de fechamento (seção 9).

**PRs do marco:**

- cofre e entrega de segredos: #61, #62 e #63;
- canal de administração local do core: #64 e #75; comandos de agente: #68; argumentos secretos recusados: #77;
- credenciais e cadastro de agentes (DEC-94): #65, #66, #72, #73, #74 e #76;
- isolamento (ADR-006): Job Object #79, contas de vaga #80, diretório da tentativa #78 e #81, firewall por vaga #84, varredura da vaga #85 e #87, suíte de contenção #88;
- decisões: #86 (DEC-95 e DEC-96), #91 (DEC-97), #96 (DEC-98);
- senhas de vaga: #89, #92 e #93; canal do agente e sua auditoria: #94;
- CI e testes: #69, #71, #82, #90 e #95; documentação do M1: #58, #59, #60, #67 e #70;
- fechamento (este relatório): configuração inicial pela CLI, host do core e modo de manutenção, tentativas sob contas de vaga no `automatrpa-agent run`, arquivos de tipos de etapa pelo canal do agente, auditoria de ponta a ponta e os testes permanentes do cofre (PR de fechamento).

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Os onze casos da suíte de contenção passam no Windows Server 2022 e 2025 | **Cumprido** no #88 e de novo nas execuções 103 e 104 do `build` na branch (passo "Test the slot accounts as SYSTEM"). Cada caso só passa quando a ação proibida é impedida ou contida |
| CA-011.1 a CA-011.6, CA-004.7, CA-012.1, CA-012.4 a CA-012.6, CA-018.1 e CA-018.3 | **Cumprido.** Cada critério tem teste com o seu nome (verificador de rastreabilidade); as execuções 103 e 104 passaram no Linux e no Windows Server 2022 e 2025 |
| Os testes do cofre do PoC-08 passam como testes permanentes | **Cumprido**, com o mapeamento da seção 4: todo caso funcional do PoC-08 tem teste permanente; V5a e V10 são medições (N6) |

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Job Object, contas de vaga com integridade baixa, diretório por tentativa e regra de firewall por vaga (ADR-006, RNF-004, RF-029 no mecanismo) | `src/AutomatRpa.Platform.Windows` (#79 a #88); composição no agente: `SlotStepHosts`, `automatrpa-agent run --slot-account` |
| Cofre com entrega pela entrada padrão e mascaramento nos logs (RF-011) | `src/AutomatRpa.Core.Vault` (#61 a #63); protetor CNG da chave mestra no produto: `CngRsaKeys` (fechamento) |
| Canal de administração local no core e no agente (ADR-013) | `src/AutomatRpa.Core.Host/Admin`, `src/AutomatRpa.Agent/Admin` (#64, #75, #92 a #94) |
| Emissão e revogação de credenciais de agente | `src/AutomatRpa.Core.Scheduling/Agents/AgentCredentials.cs`, CLI `agent enrollment-code` e `agent revoke` (#66, #68, #72) |
| Rotação das senhas de vaga | CLI `slot rotate-password` (DEC-97; #89, #92) |
| Configuração inicial pela CLI local (RF-018, parte) | `automatrpa setup`: modo e ambientes (RF-026), primeiro administrador (RF-019), certificado TLS (RNF-002), cofre com protetor e chave de recuperação (ADR-012); `automatrpa tls set-certificate` (fechamento) |

Também no fechamento, porque o critério de saída e as pendências do marco dependiam deles:

- **Host do core real** (`automatrpa-core run`): até aqui, o host era o esqueleto do M0 e o core só existia montado pelos testes. Agora ele migra o banco, serve o canal local em qualquer estado e, depois da configuração inicial e fora do modo de manutenção, serve o canal dos agentes com TLS mútuo e roda o laço de agendamento.
- **Modo de manutenção** (ADR-013, regra 7): `automatrpa-core run --maintenance` serve só o canal local e não abre o canal dos agentes, então nada é despachado. A API devolver 503 entra com a API, no M3; a restauração e as migrações o usam no M8.
- **Tentativas no `automatrpa-agent run`**: o agente busca os arquivos do tipo de etapa no core pelo próprio canal (Q-AG.3), confere o *hash* do conteúdo do despacho antes de usar (CA-024.4), roda cada tentativa sob uma conta de vaga e recusa todo despacho enquanto a regra de firewall da DEC-98 não estiver no lugar. Os logs das tentativas vão ao core (`LogBatch`).
- **Auditoria do canal do agente de ponta a ponta**: core e agente reais conectados, inclusive com o core fora do ar durante a chamada.

## 3. Desvios

- **O host do core foi montado no M2, não no M3.** O M1 o deixou para o M3, junto da API. A configuração inicial e o modo de manutenção precisam de um core rodando, então a composição veio antes. A API, a interface e o instalador continuam no M3.
- **Modo de manutenção em parte.** A regra 7 diz "a API devolve 503": não há API ainda. Fica para o M3, com a API. A restauração e as migrações que o usam são do M8.
- **Distribuição do catálogo Python ainda não existe** (RF-024, M6). Até lá, o interpretador das etapas `python` é o que o administrador indica em `--python`, rodado com `-I`. Proposta P-12 em `docs/plan/autonomous-execution-state.md`.
- **Sem instalador, as contas de vaga e a regra de firewall são criadas por quem instala** (DEC-96 e DEC-97 dizem que é o instalador; o instalador mínimo é do M3).
- **Valores sem documento que os fixe, tomados como propostas** e listados em `docs/plan/autonomous-execution-state.md`, seção 3 (P-1 a P-12): algoritmo e tamanho da senha local, nomes dos ambientes, guarda da chave TLS por DPAPI da conta do serviço, certificado autoassinado pelo core, porta 7443 do canal dos agentes, protetor de desenvolvimento no Linux, nome do pipe antes da configuração, formato do *hash* do conteúdo do tipo de etapa e regra dos caminhos dos arquivos.

## 4. Testes do cofre do PoC-08 como testes permanentes

| Caso do PoC-08 | Teste permanente | Situação |
| --- | --- | --- |
| V1 ida e volta dos tipos de segredo | `ADR_012_every_kind_of_secret_comes_back_as_written` | Coberto |
| V2 nenhum valor nos arquivos | `CA_011_2_the_vault_files_read_without_the_master_key_reveal_no_value` | Coberto |
| V3 / V3c substituição sem cópia antiga, e o controle | `ADR_012_replacing_a_secret_keeps_one_version_...` e o controle sem `secure_delete` | Coberto |
| V4 / V4b / V4c adulterações recusadas, volta ao normal, chave de outro cofre | `ADR_012_a_tampered_value_is_refused` (com a volta), `ADR_012_a_master_key_wrapped_for_another_vault_is_refused` | Coberto |
| V5b / V5c / V5d rotação com leitores concorrentes, chave antiga aposentada, reabertura | `CA_011_5_after_rotation_...` (todos os valores depois de reabrir) | Coberto |
| V6 / V6b falha no meio da rotação | `ADR_012_a_failure_inside_the_rotation_leaves_the_old_master_key_active` | Coberto por exceção antes do *commit*; o encerramento do processo fica com o N5 |
| V7a / V7b restauração com a chave de recuperação | `CA_018_4_a_backup_restored_on_a_clean_server_...` | Coberto |
| V8 protetor pendente ativado | `ADR_012_a_pending_protector_is_activated_...` | Coberto na lógica; TPM sem teste automatizado |
| V9 arquivo de recuperação | `ADR_012_the_recovery_file_is_encrypted_...` e os parâmetros PBKDF2-SHA256, 600 000 iterações, AES-256 | Coberto |
| CNG no Windows (V1, V5 e V10 com o protetor CNG) | `WindowsVaultProtectorTests` | Coberto no Windows Server 2022 e 2025 |
| V5a, V10 latências | — | Medições (N6), não critério de aprovação |

## 5. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 890 no CI do marco. Linux: 843 passam, 47 pulados (só do Windows). Windows Server 2025: 810 passam, 80 pulados (transporte de desenvolvimento do Linux); Windows Server 2022 igual. M1: 602 |
| Testes das vagas e da suíte de contenção como SYSTEM | 21 no Windows Server 2022 e 2025, 0 falhas (1 pulado por desenho: a conta tem os direitos) |
| Cobertura das linhas alteradas no M2 | 88,2% (2 683 de 3 042), desde o fechamento do M1 (`91f4b0a`), com os relatórios do Linux e do Windows somados |
| Cobertura por módulo (CI do marco) | Plataforma Windows: 83,4% de linhas (piso 60%). Agente: 92,5%. Host do core: 89,8%. CLI: 88,9%. Identidade: 91,8%. Cofre: 97,5%. Agendamento: 97,6%. Todos acima dos pisos da DEC-82 |
| Cadeia de suprimentos | Licenças NuGet e Python aceitas; auditoria NuGet sem vulnerabilidade; gitleaks 8.30.1 sem achados na mudança e na árvore; OpenAPI sem erro de *lint* |
| Duração do `build` | Cerca de 6 min (execução 105) |
| Revisão independente | 2 bloqueios e 5 correções achados por um revisor separado e corrigidos com testes antes do CI do marco (`6816a93`) |

## 6. Compatibilidade

- Windows Server 2022 e 2025: CI do `build` (Job Objects, contas de vaga como SYSTEM, firewall, CNG, DPAPI, pipes).
- Windows Server 2019: suportado, sem teste automatizado (DEC-87).
- Linux: plataforma de desenvolvimento (DEC-45); o isolamento e o protetor CNG não existem nele, e o agente avisa no log.
- Protocolo `automatrpa.admin.v1`: só acréscimos compatíveis (`InitialSetup`, `SetTlsCertificate`, quatro campos em `Status`), registrados em `admin-v1.fields.txt`. Protocolo `automatrpa.agent.v1`: sem mudança de superfície; `StepTypeRef.content_hash` passa a ser preenchido no despacho.

## 7. Riscos

- **R-15**: o core agora é composto pelo host real. A suíte N5 (`CoreRestartTests`) ainda usa o processo de teste `AutomatRpa.Integration.CoreProcess`; passá-la para o host real é recomendado no M3.
- **Lacuna herdada do M1** (agente que nunca reconecta depois de um reinício do core): continua para o M4.
- **Chave TLS sob DPAPI da conta do serviço**: um administrador do servidor pode assumir a conta; é o mesmo limite das senhas de vaga (#89) e está no modelo de ameaças como T-14.

## 8. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O `CLAUDE.md` e o mapa da documentação diziam que o host do core é o esqueleto do M0 e que o M2 é o próximo | Corrigidos no PR de fechamento |
| O modelo de dados diz que o *hash* do conteúdo do tipo de etapa é "sobre a lista de arquivos", sem formato de bytes; core e agente precisam do mesmo | Proposta P-10; depois de aprovada, entra em `agent-protocol.md` e `data-model.md` |
| A ADR-013, regra 1, nomeia o pipe pelo id da instalação, que não existe antes da configuração inicial | Proposta P-9 (`automatrpa-admin-setup` até a configuração); a CLI acha o pipe servido, então o nome não precisa ser conhecido |
| A DEC-96 e a DEC-97 atribuem ao instalador a criação das vagas e da regra; o instalador é do M3 | Sem conflito: o M3 entrega o instalador; até lá, procedimento manual |
| A Estratégia de testes ainda cita a execução noturna, que a DEC-90 não prevê | Em aberto desde o M1, com os mantenedores |

## 9. Conclusão

O critério de saída do M2 está cumprido e comprovado pelo CI do marco (seção 1 e 5), e o M2 está em `eng/milestones.json`. O marco fica entregue com o merge do PR de fechamento. Continuam com os mantenedores: a proteção da chave TLS do core (proposta P-4, apontada pela revisão) e as demais propostas P-1 a P-12 de `docs/plan/autonomous-execution-state.md`.
