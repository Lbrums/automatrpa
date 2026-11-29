# Relatório do marco M7 — Ambientes, promoção e segurança completa

**Estado:** Entregue em 29/11/2026. O código do marco entrou na `main` pelos PRs #139 a #145. O CI do marco (DEC-90, DEC-111) passou na cabeça do PR de fechamento (`59d7541`; o commit seguinte só corrige uma tabela deste relatório e preenche as medições), com base no fechamento do M6 (`95c6793`): `build` ([execução 46223451806](https://github.com/Lbrums/automatrpa/actions/runs/46223451806)), com Linux, Windows Server 2022 e 2025, SDK Python no Linux e no Windows Server 2025, interface web, cadeia de suprimentos e cobertura combinada; e `docs` na cabeça seguinte ([execução 46223508234](https://github.com/Lbrums/automatrpa/actions/runs/46223508234)). Versão pré-lançamento **0.5** (Q-E6.5, DEC-46), sem garantia de compatibilidade e sem publicação.

**Issues do marco:** #133 (modos de instalação), #134 (identidade completa), #135 (promoção e pacotes assinados), #136 (auditoria completa), #137 (lista de destinos de rede) e #138 (aceite e fechamento).

**PRs do marco:**

- #139: mudança de modo, trilha do auditor, contas de serviço, login pelo AD e a matriz inteira.
- #140: promoção interna, pacotes assinados entre instalações e reversão.
- #141: lista de destinos de rede e regra das vagas.
- #142: catálogo da trilha de auditoria e varredura de segredos.
- #143: registro das conexões bloqueadas.
- #144: segundo fator opcional.
- #145: tela de promoções.
- O PR de fechamento, com este relatório e o M7 em `eng/milestones.json`.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-026.1 a 4 | **Cumprido.** Execução de desenvolvimento sem credencial de produção (CA-026.1), agentes por ambiente (CA-026.2), IDE recusada pela API numa instalação de produção (CA-026.3), modo só pela CLI local, com 405 `mode.local_only` na API e auditoria (CA-026.4; DEC-134) |
| Passam CA-027.1 a 5 | **Cumprido.** Aprovação só com `promotion.approve` (CA-027.1). Suíte de adulteração do pacote assinado (CA-027.2, ADR-010, DEC-140). Bibliotecas e credenciais ausentes listadas na API e na tela (CA-027.3). Mesmo *hash* em produção (CA-027.4). Reversão em uma operação, auditada (CA-027.5; DEC-139) |
| Passam CA-019.1 a 9, com a matriz inteira | **Cumprido.** O teste da matriz percorre cada operação do OpenAPI com cada papel nos dois ambientes do modo Misto e falha quando falta rota (CA-019.1; DEC-138). Os outros critérios: papéis por ambiente (CA-019.2); bloqueio por tentativas, agora contando também o código do segundo fator (CA-019.3; DEC-112, DEC-144); contas de serviço e tokens com escopo (CA-019.4, CA-019.5; DEC-136); primeiro administrador só pela configuração local (CA-019.6); pastas (CA-019.7); AD por LDAPS com papéis por grupo (CA-019.8, CA-019.9; DEC-137) |
| Passam CA-020.1 a 5 | **Cumprido.** Catálogo `AuditEvents` com teste de cada ação (CA-020.1; DEC-142). Nenhuma operação altera ou exclui registros (CA-020.2). Varredura de segredos na trilha de toda instalação de teste (CA-020.3). Recusa por permissão registrada (CA-020.4). Usuário do sistema operacional nas ações pela CLI local (CA-020.5; DEC-135) |
| Passam CA-029.1 a 3 e CA-017.4 | **Cumprido.** Bloqueio e auditoria das conexões fora da lista (CA-029.1; DEC-141, DEC-143), verificados no Windows pela suíte de contenção como SYSTEM no CI. Conexão permitida (CA-029.2), também só no Windows. Lista mudada só com `network.manage` e auditada (CA-029.3). Token restrito a um fluxo (CA-017.4) |
| Versão 0.5 (Q-E6.5) | **Pendente de ação humana:** este ambiente não consegue enviar etiquetas (HTTP 403). A `v0.5.0` vai no *merge* do fechamento, com a `v0.2.0` (`5f1b285`), a `v0.3.0` (`d9b5b9f`) e a `v0.4.0` (`95c6793`), sem release |

O verificador de rastreabilidade (`TraceabilityTests`) confere, com o M7 em `eng/milestones.json`, que os 27 critérios da saída têm teste com o seu nome. Rodou localmente com o M7 incluído e passou.

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| Modos de instalação e o modo Misto (RF-026) | `automatrpa mode set mixed` pelo canal de administração; `/installation` só de leitura na API; DEC-134 |
| Promoção com aprovação, alerta de autoaprovação e pacotes assinados (RF-027, ADR-010, P-04) | API e rotas de promoção (`src/AutomatRpa.Core.Host/Api/PromotionRoutes.cs`), assinatura e importação (`src/AutomatRpa.Core.Promotion/`). CLI: `promotion key`, `promotion origin` e `promotion self-approval`. Tela de promoções com o alerta de autoaprovação (`web/src/pages/PromotionsPage.tsx`). DEC-139, DEC-140 |
| Identidade completa: AD via LDAPS com grupos, contas de serviço, pastas e segundo fator (RF-019) | `src/AutomatRpa.Core.Identity/`: contas de serviço e tokens, diretório e segundo fator. A matriz inteira em `UserRoutesTests.Matrix`. O segredo do segundo fator fica no cofre (`SecondFactorVault`, migração 5) e a pessoa o gerencia na tela "Minha conta". DEC-136 a DEC-138, DEC-144 |
| Auditoria completa com exportação (RF-020) | `GET /audit/events` e `/audit/events/export` (NDJSON com os *hashes*); retenção pela CLI local; catálogo `AuditEvents`; DEC-135, DEC-142 |
| Lista de destinos de rede por ambiente (RF-029) | `GET`/`PUT /network-allowlist`, a lista e o seu resumo no `Welcome` e em cada `Dispatch`, e `automatrpa slot firewall show` e `apply` no agente. Conexões bloqueadas lidas do log Security e auditadas como `network.connection_blocked`. DEC-141, DEC-143 |

## 3. Desvios

- **Decisões do marco.**
  - Provisórias, a confirmar pelos mantenedores: **DEC-134** (mudança de modo), **DEC-135** (leitura e retenção da auditoria), **DEC-136** (contas de serviço), **DEC-137** (AD), **DEC-138** (autorização antes do corpo e rotas da matriz), **DEC-139** (promoção interna), **DEC-140** (pacote assinado), **DEC-141** (lista de destinos), **DEC-142** (catálogo da auditoria) e **DEC-144** (segundo fator).
  - Aprovada: a **DEC-143** (registro das conexões bloqueadas), pelo mantenedor em 28/11/2026, e com ela a emenda da regra 2 da ADR-006, que põe a conta do agente em Event Log Readers.
- **Nova dependência:** `System.DirectoryServices.Protocols` 10.0.15 (MIT), para o LDAPS.
- **Fora desta entrega na API.**
  - Rotas sem marca na Especificação da API: `PATCH`/`DELETE /secrets/{id}`, `PUT /secrets/{id}/flows`, `PATCH /users/{id}`, `PATCH /flows/{id}`, a escrita de pastas e as conexões. Não estão no documento OpenAPI, e a matriz só cobre o que está nele.
  - A lista de fluxos autorizados de uma credencial não é conferida na promoção.
  - Não há tela de importação de pacotes; a importação é feita pela API.
- **Não verificado contra servidores reais:** o adaptador LDAPS (testado com um diretório falso) e a chave CNG de promoção em TPM. A chave CNG em software roda no CI do Windows.
- **Só no Windows, pelo CI:** o bloqueio e o registro do CA-029.1 e o CA-029.2. Não há teste automatizado no Windows Server 2019 (DEC-87).
- **Segundo fator:** só contas locais. Pessoas do diretório usam o segundo fator do AD, e contas de serviço usam tokens. Os códigos seguem os padrões dos autenticadores comuns (HMAC-SHA-1, RFC 6238).

## 4. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 1 749 no CI do marco, 0 falhas. Linux: 1 691 passam, 58 pulados (só do Windows). Windows Server 2022 e 2025: 1 398 passam cada, 351 pulados (transporte de desenvolvimento do Linux), mais os testes de vagas e da suíte de contenção como SYSTEM. M6: 1 613 |
| Interface web | 150 testes Vitest e Playwright com axe-core; carga inicial 215 KB comprimida (limite 300 KB), editor 144 KB carregado depois (limite 200 KB); 12 testes Playwright no CI; job `web` verde |
| Cobertura das linhas alteradas no M7 | 93,8% (3 818 de 4 072), desde o fechamento do M6 (`95c6793`), com Linux e Windows somados (mínimo 88,2%) |
| Cobertura por módulo (CI do marco) | Identidade: 97,7%. Auditoria: 100%. Promoção: 94,4%. Cofre: 96,7%. Agente: 92,4%. CLI: 91,9%. Host do core: 92,1%. Orquestração: 93,3%. Plataforma Windows: 80,6%. Todos acima dos pisos da DEC-82 |
| Cadeia de suprimentos | Uma dependência nova (`System.DirectoryServices.Protocols`, MIT); licenças NuGet, npm e Python e as auditorias de vulnerabilidade sem achados; gitleaks sem achados; OpenAPI sem erro (job `supply-chain` verde) |
| Achados do CI | Corrigidos sem pular nem enfraquecer testes, com a causa em cada PR. A recusa por permissão era gravada depois de a resposta sair (#143). Um teste cortava o token em todo `_` do segredo (#143). O leitor do log Security só rodava no passo sem cobertura (#143). A CLI lia duas vezes o corpo de uma recusa de login (#144, achado na suíte local) |

## 5. Compatibilidade

- Windows Server 2022 e 2025: CI do `build`. Windows Server 2019: suportado, sem teste automatizado (DEC-87). Linux: plataforma de desenvolvimento (DEC-45).
- Protocolo `automatrpa.agent.v1`: só mudanças compatíveis (a lista de destinos no `Welcome` e no `Dispatch`, e `ConnectionBlocked`/`ConnectionBlockedAck`). A superfície está fixada em `agent-v1.fields.txt`.
- Banco da plataforma: a migração 5 só acrescenta colunas a `users` e preserva os dados.
- API pública `v1`: rotas novas de promoção, auditoria, contas de serviço, lista de destinos e segundo fator. A 0.5 é pré-lançamento, sem garantia (DEC-46).

## 6. Riscos

- **T-02 (autoaprovação):** registrada na auditoria e mostrada na tela, com o alerta que recomenda desligá-la; desligada, o core a recusa.
- **T-03 (saída de rede):** regra por vaga com falha fechada; os bloqueios ficam auditados no Windows.
- **T-05 (adulteração do pacote):** assinatura ECDSA P-256 com chave fixada e a suíte de adulteração.
- **CA-019.3 e roubo de senha:** o segundo fator opcional e o bloqueio por tentativas, que conta também os códigos errados ou reutilizados.
- **R-11:** o repositório continua privado; nada foi publicado.

## 7. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O RF-027 pede que a interface mostre o alerta de autoaprovação; a API tinha o dado e não havia tela | Tela de promoções (#145) |
| `users.second_factor_secret` tinha formato pendente no modelo de dados | O segredo fica no cofre e a coluna fica nula (DEC-144, migração 5) |
| Um administrador de usuários só do desenvolvimento poderia desligar o segundo fator de uma pessoa da produção | O reset exige `users.manage` em cada ambiente onde a pessoa tem papel |
| O `CLAUDE.md`, o mapa da documentação e o registro de continuidade diziam que o M7 é o próximo | Corrigidos no PR de fechamento |

## 8. Conclusão

O critério de saída do M7 está cumprido e comprovado pelo CI do marco (seções 1 e 4), e o M7 está em `eng/milestones.json`. Continuam com os mantenedores:

- as decisões provisórias DEC-120 a DEC-142 e DEC-144, e as revisões de licença só de teste do pg8000 e do scramp;
- as etiquetas `v0.2.0`, `v0.3.0`, `v0.4.0` e `v0.5.0`;
- o AD e o SQL Server contra servidores reais, a chave de promoção em TPM e as verificações no Windows do M6;
- as ações humanas da missão: limite de gasto no Azure, servidor de referência, Windows Server 2019 e instalação por pessoa externa.
