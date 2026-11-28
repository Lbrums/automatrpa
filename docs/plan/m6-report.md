# Relatório do marco M6 — Desenvolvimento: IDE, catálogo, SDK e biblioteca padrão

**Estado:** Entregue em 28/11/2026. O código do marco entrou na `main` pelo PR #131 (*merge* `d30cb22`). O CI do marco (DEC-90, DEC-111) passou na cabeça desse PR (`2217100`), com base no fechamento do M5 (`d9b5b9f`): `build` ([execução 133](https://github.com/Lbrums/automatrpa/actions/runs/46133936120)), com Linux, Windows Server 2022 e 2025, SDK Python no Linux e no Windows Server 2025, interface web, cadeia de suprimentos e cobertura combinada; e `docs` ([execução 114](https://github.com/Lbrums/automatrpa/actions/runs/46133950628)). Versão pré-lançamento **0.4** (Q-E6.5, DEC-46), sem garantia de compatibilidade e sem publicação.

**Issues do marco:** #125 (catálogo de bibliotecas, interpretador e navegadores), #126 (tipos de etapa versionados e SDK local), #127 (biblioteca padrão e codificações), #128 (automação de navegador), #129 (IDE web) e #130 (aceite e fechamento).

**PRs do marco:** #131 (todo o código e a documentação do marco) e o PR de fechamento, com este relatório e o M6 em `eng/milestones.json`.

## 1. Critério de saída

| Critério do Plano de entregas | Resultado |
| --- | --- |
| Passam CA-025.1 a 6 | **Cumprido.** Testes de tela da IDE (`web/tests/ide.test.tsx`), rotas `POST /step-executions` e origem `ide` das versões (`FlowRoutesTests`), e um teste Playwright em Chromium real que digita um fluxo no editor, confere o *nonce* da CSP e o axe-core, cria e executa o fluxo (`CA_025_1_a_flow_is_written_validated_created_and_run_in_the_ide_under_the_csp`). Os diagnósticos vêm só da API (CA-025.2) |
| Passam CA-024.1 a 7 | **Cumprido.** Catálogo só pela CLI local, com 405 `catalog.local_only` na API (CA-024.1); publicação que cita as dependências ausentes (CA-024.2); etapa sem `pip install` em execução, ambiente só de leitura e Python com `-I -S` (CA-024.3); *hashes* conferidos (CA-024.4); aviso de vulnerabilidades da base OSV importada; fecho de dependências resolvido (CA-024.7) |
| Passam CA-005.1 a 4 | **Cumprido.** `python -m automatrpa new, run, check, validate, publish` com o exemplo `examples/hello` e os comandos `step-type publish, list` e `catalog export` da CLI |
| Passam CA-014.1 a 5 | **Cumprido.** HTTP e REST, arquivos, CSV e Excel, SQL local, e-mail com TLS sempre e SQL em PostgreSQL e SQL Server (DEC-130, DEC-133), com testes `test_ca_014_*` contra servidores de teste (HTTP, HTTPS, SMTP e um PostgreSQL só com TLS) |
| Passam CA-013.1 a 5 | **Cumprido.** CA-013.1 segue na demonstração do M3 no Windows. CA-013.2 roda Chromium sem interface real no job `python-sdk` do Linux. CA-013.3 a 5: evidência da tentativa que falhou (captura e *trace*), *trace* parado antes de um segredo, sessão salva só de uma credencial `generic` do cofre |
| Passa CA-004.2 (uma etapa em outra linguagem, sem SDK) | **Cumprido.** Uma etapa mínima em Node.js passa a suíte de conformidade sem mudança (`StepConformanceTests`) |
| Versão 0.4 (Q-E6.5) | **Pendente de ação humana:** este ambiente não consegue enviar etiquetas (HTTP 403). A `v0.4.0` vai no *merge* do fechamento, junto com a `v0.2.0` (`5f1b285`) e a `v0.3.0` (`d9b5b9f`), sem release |

O verificador de rastreabilidade (`TraceabilityTests`) confere, com o M6 em `eng/milestones.json`, que os 28 critérios da saída têm teste com o seu nome. Rodou localmente com o M6 incluído e passou.

## 2. Entregas

| Entrega do Plano de entregas | Onde |
| --- | --- |
| IDE web com CodeMirror, diagnósticos pela API e execução no desenvolvimento (RF-025, ADR-008) | `web/src/ide/` (editor carregado sob demanda, completação pelo esquema `flow/v1`, pelo catálogo e pelos manifestos), `web/src/pages/IdePages.tsx`; `POST /step-executions` e `runs.isolated_node_id` (migração 4); DEC-132 |
| Catálogo de bibliotecas e navegadores pela CLI local, com aviso de vulnerabilidades (RF-024, P-03) | `src/AutomatRpa.Core.Catalog/` (PEP 440 e 508, METADATA das *wheels*, fecho, *hashes*, OSV), RPCs do canal de administração e comandos `catalog` da CLI; distribuição ao agente por `GetStepTypeLibraries` e `GetCatalogFile`; DEC-128, DEC-129 |
| Tipos de etapa versionados (DEC-79) | Rotas de tipos de etapa só de leitura na API, publicação por ZIP, `step-type publish, list` na CLI |
| SDK Python local completo (RF-005) | `sdk/python/src/automatrpa/` (`__main__`, `local`, `files`, `tabular`, `browser`, `sql`) |
| Biblioteca padrão (RF-014, DEC-40) | `catalog/std.*`: `std.http.request`, `std.files.operation`, `std.table.read`, `std.table.write`, `std.sql.local`, `std.mail.send`, `std.sql.postgresql`, `std.sql.sqlserver`; DEC-130, DEC-133 |
| Codificações (RNF-008) | `utf-8`, `utf-8-bom`, `iso-8859-1`, `windows-1252` e `ascii`, sempre estritas (DEC-130) |
| Automação de navegador completa (RF-013) | `automatrpa.browser` (contexto novo por tentativa, captura na falha, *trace*, sessão do cofre), navegadores do catálogo expandidos pelo agente, `artifact_locations` (migração 3) e a seção de arquivos da execução; DEC-131 |

## 3. Desvios

- **Decisões provisórias do marco**, tomadas pela opção mais conservadora coerente com os documentos aceitos e registradas para a confirmação dos mantenedores: **DEC-128** (catálogo homologado), **DEC-129** (distribuição do catálogo e tipos de etapa pela API), **DEC-130** (biblioteca padrão e codificações), **DEC-131** (navegador e evidências), **DEC-132** (IDE e execução isolada de etapa) e **DEC-133** (SQL em banco externo).
- **Revisões de licença só de teste:** pg8000 (BSD-3-Clause) e scramp (MIT-0) entram como ferramentas de desenvolvimento em `eng/license-reviews.json`, para os testes do `std.sql.postgresql`; nos agentes os drivers vêm do catálogo homologado. A confirmar pelos mantenedores.
- **Fora desta entrega no RF-014:** XLSX protegido por senha é recusado como erro permanente, e as tabelas persistentes do fluxo no SQL local ficam para depois (DEC-130, item 8).
- **SQL Server** foi testado com um dublê do driver, não contra um servidor real. O PostgreSQL roda contra um servidor descartável real, só com TLS, no Linux.
- **CA-013.2** roda o Chromium real só no Linux; no Windows os testes do navegador usam um dublê do Playwright.
- **Não verificado no Windows:** a ACL da pasta do catálogo para a conta de slot (herdada do cache de tipos de etapa), o interpretador *embeddable* e a *sandbox* do Chromium sob a integridade Low do slot. Ficam para o Windows Server 2022 e 2025 numa VM.
- **Orçamento da interface:** o limite de 300 KB passou a contar só o que o `index.html` carrega, como diz a ADR-008, e cada parte carregada depois tem 200 KB (o editor tem 144 KB).

## 4. Medições

| Medida | Valor |
| --- | --- |
| Testes .NET | 1 613 no CI do marco, 0 falhas. Linux: 1 561 passam, 52 pulados (só do Windows). Windows Server 2022 e 2025: 1 305 passam cada, 308 pulados (transporte de desenvolvimento do Linux), mais os testes de vagas como SYSTEM. M5: 1 450 |
| Interface web | 146 testes Vitest, 11 Playwright com axe-core; carga inicial 213 KB comprimida (limite 300 KB), editor 144 KB carregado depois (limite 200 KB); job `web` verde |
| SDK Python | Linux: 124 testes, com Chromium real e PostgreSQL real. Windows Server 2025: 120 passam, 4 pulados. Cobertura 99% |
| Cobertura das linhas alteradas no M6 | 92,4% (1 920 de 2 078), desde o fechamento do M5 (`d9b5b9f`), com Linux e Windows somados (mínimo 88,2%) |
| Cobertura por módulo (CI do marco) | Catálogo: 95,6%. Agente: 91,6%. CLI: 91,4%. Host do core: 92,4%. Orquestração: 93,4%. Agendamento: 94,2%. Cofre: 96,4%. Plataforma Windows: 79,0%. Todos acima dos pisos da DEC-82 |
| Cadeia de suprimentos | Dependências npm do editor (CodeMirror 6, ADR-008) com licenças permitidas; ferramentas Python fixadas com *hash*; licenças e auditorias sem achados; gitleaks sem achados; OpenAPI sem erro |
| Achados do CI | A execução 131 falhou no `python-sdk`: o mypy rodava antes de o Playwright existir (`9878942`), e no Windows o teste criava o executável falso do navegador sem `.exe`, que o SDK corretamente não aceita (`2217100`). Ambos corrigidos sem pular teste |

## 5. Compatibilidade

- Windows Server 2022 e 2025: CI do `build`. Windows Server 2019: suportado, sem teste automatizado (DEC-87). Linux: plataforma de desenvolvimento (DEC-45).
- Protocolo `automatrpa.agent.v1`: só mudanças compatíveis (`Dispatch.allowed_paths`, RPCs do catálogo), com a superfície fixada em `agent-v1.fields.txt`. Contrato de etapa: membros opcionais `context.allowed_paths` e `context.browsers`.
- API pública `v1`: `POST /step-executions`, rotas de catálogo e tipos de etapa só de leitura e artefatos da tentativa. A 0.4 é pré-lançamento, sem garantia (DEC-46).

## 6. Riscos

- **T-01 e CA-024.3:** etapas nunca instalam pacotes em execução; o ambiente das bibliotecas é só de leitura e o Python roda isolado (`-I -S`). Ainda sem prova no Windows sob a conta de slot.
- **T-09:** a IDE nunca insere HTML vindo de dados, e a CSP de referência passou no teste em Chromium real.
- **RNF-002 e RF-011 (SQL):** conexão sempre com TLS e certificado conferido pelo nome, conta do cofre, valores só como parâmetros vinculados.
- **R-12 (IDE):** entregue dentro do marco.
- **R-11:** o repositório continua privado; nada foi publicado.

## 7. Revisão de coerência curta (Etapa 7)

| Achado | Tratamento |
| --- | --- |
| O formato do pacote do catálogo e da distribuição aos agentes estava em aberto no Plano de entregas | DEC-128 e DEC-129, provisórias |
| A Especificação não dizia como o ambiente declara os caminhos permitidos das etapas padrão | DEC-130, provisória, com `files_allowed_paths` |
| O orçamento de tamanho somava tudo o que é construído, e não o que a página carrega | `web/scripts/check-dist.mjs` segue a ADR-008 |
| O `CLAUDE.md`, o mapa da documentação e o registro de continuidade diziam que o M6 é o próximo | Corrigidos no PR de fechamento |

## 8. Conclusão

O critério de saída do M6 está cumprido e comprovado pelo CI do marco (seções 1 e 4), e o M6 está em `eng/milestones.json`. Continuam com os mantenedores:

- as decisões provisórias DEC-120 a DEC-133 e as revisões de licença só de teste do pg8000 e do scramp;
- as etiquetas `v0.2.0`, `v0.3.0` e `v0.4.0`;
- as verificações no Windows da seção 3 e o SQL Server contra um servidor real;
- as ações humanas da missão: limite de gasto no Azure, servidor de referência, Windows Server 2019 e instalação por pessoa externa.
