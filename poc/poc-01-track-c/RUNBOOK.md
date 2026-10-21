# Roteiro de execução — PoC-01, Trilha C (capacidade e dimensionamento)

> Código descartável (DEC-50). Este roteiro executa a Trilha C do [plano da PoC-01](../../docs/poc/poc-01-plan.md) em máquinas Windows Server no Azure (DEC-55). As ferramentas foram testadas só em Linux, em escala pequena; o comportamento no Windows está **pendente — executar no Windows**. Qualquer erro encontrado é um resultado da PoC: registre-o em vez de contorná-lo em silêncio.

## 1. Antes de começar

**Dependência da Trilha A (DEC-60).** O plano diz que a Trilha C mede a capacidade **com o mecanismo de isolamento escolhido na Trilha A**. Enquanto a Trilha A estiver pendente, qualquer rodada deste roteiro é **preliminar**: mede o protótipo sem o custo do isolamento definitivo e terá de ser repetida depois.

**O que este roteiro mede** (metas do RNF-014):

| Meta | Como é medida aqui |
| --- | --- |
| 20 execuções simultâneas sem degradação | Rampa de concorrência até a saturação |
| Despacho com vaga livre: p95 até 2 s | Tempo entre a entrada na fila e o primeiro despacho de cada execução |
| Leituras da API: p95 até 500 ms | Chamada de estado do core (gRPC, mTLS, uma leitura do banco) a cada segundo. O protótipo não tem API HTTP pública; esta chamada é a substituta |
| 200 disparos no mesmo minuto, nenhum perdido ou duplicado | Teste de pico com os 200 fluxos "publicados", seguido da verificação das invariantes da Trilha B |
| Memória do core estável em 24 h | Teste de 24 h com amostras de memória do core a cada 5 s |

**O que este roteiro não mede:** latência de eventos em tempo real (o canal de eventos depende da ADR-009) e atraso de disparo de agenda (o protótipo não tem agendador). Registre esses dois itens como "não medidos na PoC".

## 2. Máquinas e quota

| Papel | Tamanho sugerido | Observação |
| --- | --- | --- |
| Servidor medido, perfil Mínimo | `Standard_D4s_v4` (4 vCPU, 16 GB) | Ponto inferior da curva |
| Servidor medido, perfil Base | `Standard_D8s_v4` (8 vCPU, 32 GB) | Candidato a servidor de referência (cenários obrigatórios) |
| Servidor medido, alto desempenho | `Standard_D32s_v4` (32 vCPU, 128 GB) | Só no teste de limite (R-20) |
| Apoio | `Standard_B2as_v2` (2 vCPU, 8 GB) | Aplicação web de teste e API simulada; nunca no servidor medido |

- Versões: medições em **2022 e 2025** no perfil Base; verificação pontual em 2019 (plano da PoC-01).
- **Quota.** Cada servidor medido fica num grupo de recursos próprio, com a sua máquina de Apoio, na mesma VNet. Confira antes de provisionar:

  ```sh
  POC_PROFILE=base POC_LOCATION=belgiumcentral POC_VERSIONS=2022 ./check-quota.sh
  ```

  A assinatura usada na Trilha B (Azure for Students) só permite 6 vCPUs por região e 4 por família: **o perfil Base não cabe**. Só o perfil Mínimo com Apoio (4 + 2 vCPU) cabe numa região. Para os cenários obrigatórios é preciso aumento de quota ou outra assinatura.
- Os tamanhos são sugestões; registre o que for usado (seção 8). vCPU de nuvem não é núcleo físico: o guia de dimensionamento informa o tipo de instância.

## 3. Modo automatizado (Azure CLI)

Pré-requisitos e credenciais iguais aos da Trilha B (ver `RUNBOOK.md` da branch `poc/poc-01-track-b`). Um grupo de recursos por versão do Windows:

```sh
cd scripts/azure
export POC_PROFILE=base POC_LOCATION=belgiumcentral POC_VERSIONS=2022 \
       POC_RG=rg-automatos-poc01c-ws2022 POC_STATE_DIR=$HOME/.automatos-poc-azure-c/ws2022
./login.sh
./check-quota.sh
./provision.sh                 # Apoio + servidor medido; grava a URL privada do Apoio
./upload-code.sh               # commit atual, SAS de curta duração fora do repositório
./remote.sh sup bootstrap.ps1
./remote.sh sup launch.ps1 JOB=support "ARGS=-PythonVersion {{PYTHON_VERSION}}"
./wait-job.sh sup support 60
./remote.sh 2022 bootstrap.ps1
./remote.sh 2022 launch.ps1 JOB=prepare "ARGS=-PythonVersion {{PYTHON_VERSION}} -PostgresInstallerUrl '{{PG_INSTALLER_URL}}'"
./wait-job.sh 2022 prepare
# uma rodada (repita com outros parâmetros, uma de cada vez):
./remote.sh 2022 launch.ps1 JOB=load "ARGS=-Kind ramp -Db sqlite -Mix mixed -SupportUrl {{SUPPORT_URL}}"
./wait-job.sh 2022 load
./remote.sh 2022 upload.ps1 LABEL=final
./fetch-results.sh ../../results/azure-<data>/ws2022
./teardown.sh --yes
```

- O job `prepare` instala .NET 10, Python, PostgreSQL, os pacotes das etapas (com hash), o Chromium do Playwright e o conjunto de dados da W3. Depois compila e roda os testes automatizados como verificação de sanidade.
- Rode **uma carga por vez** no mesmo servidor; o job seguinte só começa depois que `wait-job.sh` retornar.
- Acompanhe com `./remote.sh 2022 status.ps1 TAIL=5`. Cada patamar imprime uma linha `[level N] ...`.
- O fim de um job é lido do arquivo de saída do próprio job, nunca do estado da tarefa agendada (lição da Trilha B).

## 4. Rodadas

Parâmetros de `load.ps1` (repassados a `scripts/windows/Invoke-Load.ps1`): `-Kind ramp|burst`, `-Db sqlite|postgres`, `-Mix w1|w2|w3|mixed`, `-Levels`, `-WarmupMinutes`, `-LevelMinutes`, `-Label`.

| Rodada | Parâmetros | Duração aproximada |
| --- | --- | --- |
| Rampa de uma carga | `-Kind ramp -Mix w1` (ou `w2`, `w3`, `mixed`); padrão `-Levels 1,2,5,10,20,30,40 -WarmupMinutes 1 -LevelMinutes 15` | 16 min por patamar, até cerca de 2 h |
| Pico de 200 disparos | `-Kind burst` (200 fluxos publicados em 60 s, 20 simultâneas) | 10 a 30 min |
| 24 horas | `-Kind ramp -Mix mixed -Levels 20 -WarmupMinutes 5 -LevelMinutes 1440 -Label soak` | 24 h |
| Defender com exclusões | Antes: `Set-DefenderExclusions.ps1 -Mode on`; repetir a rampa mista com `-Label excl`; depois `-Mode off` | Igual à rampa |

**Matriz proposta para o perfil Base** (proposta; a decisão é dos mantenedores):

1. Rampa de cada carga (W1, W2, W3 e mista) com SQLite e Defender ativo.
2. Rampa mista com PostgreSQL, para a ADR-004.
3. Pico de 200 disparos com SQLite e com PostgreSQL.
4. Rampa mista com exclusões do Defender.
5. 24 horas com a carga mista, no banco que a ADR-004 indicar (ou nos dois, se houver tempo).

**Critério de parada da rampa** (plano da PoC-01), avaliado ao fim de cada patamar: CPU média acima de 85%, memória acima de 90%, despacho p95 acima de 2 s, leitura da API p95 acima de 500 ms ou qualquer execução falha. A linha do patamar registra o motivo em `stop_reasons`.

Cada rampa termina com a drenagem da fila e a verificação completa das invariantes da Trilha B (`verification.txt`): carga não pode causar perda nem duplicação.

## 5. Modo manual (na própria VM)

1. Servidor medido: `Install-Prerequisites.ps1` (seção 3 do roteiro da Trilha B), depois `Install-LoadPrerequisites.ps1` e `Build.ps1`.
2. Máquina de Apoio: `Install-Prerequisites.ps1` sem PostgreSQL e `Start-SupportServer.ps1 -Port 8080`.
3. No servidor medido, uma rodada:

   ```powershell
   .\scripts\windows\Invoke-Load.ps1 -Kind ramp -Db sqlite -Mix mixed -WorkDir C:\poc\runs\ws2022-ramp-mixed-sqlite -SupportUrl http://<ip-do-apoio>:8080
   ```

## 6. Saídas de cada rodada

No diretório da rodada (`C:\poc\runs\<nome>`):

| Arquivo | Conteúdo |
| --- | --- |
| `results\ramp.csv` | Uma linha por patamar: execuções, falhas, vazão, despacho p50/p95/máx, duração, leitura da API, CPU, memória, fila de disco, processos, handles, memória do core e do agente, motivo de parada |
| `results\runs.csv` | Uma linha por execução: patamar, fluxo, carga, estado, tempos |
| `results\process-samples.csv` | Memória, handles, threads e CPU do core e do agente a cada 5 s |
| `results\api-latency.csv` | Cada leitura de estado e sua latência |
| `results\burst-summary.json`, `results\burst-runs.csv` | Pico de 200 disparos |
| `results\verification.txt` | Verificação final das invariantes |
| `counters.csv` | Contadores do servidor a cada 5 s |
| `logs\agent-1.log` | Inclui, em cada `attempt_finished`, a CPU, o pico de memória e a duração que a etapa mediu (Python e navegador) |
| `environment.json`, `parameters.txt`, `stdout.txt` | Versões, tamanho da VM, Defender e exclusões, parâmetros |

## 7. O que observar

- **Navegador.** A W1 sobe um Chromium por execução; espere a memória crescer com a concorrência. Anote o pico de memória por execução W1 (`peak_rss_mb`).
- **Defender.** Compare a rampa mista com e sem exclusões: a diferença é o custo do antivírus na criação de processos e no disco.
- **Banco.** Na rampa com PostgreSQL, compare despacho e vazão com a rampa SQLite (insumo da ADR-004).
- **Erros.** Execuções falhas param a rampa; veja `failure_categories` no `ramp.csv` e o `agent-1.log`.

## 8. Ficha da rodada (uma por servidor medido)

| Campo | Valor |
| --- | --- |
| Perfil, tamanho da VM e região | |
| Versão e build do Windows Server | |
| Mecanismo de isolamento (Trilha A) | Nenhum definitivo (rodada preliminar), ou o escolhido |
| .NET, Python, Playwright, Chromium, PostgreSQL | |
| Defender ativo? Exclusões? | |
| Rodadas executadas (tipo, carga, banco, patamares) | |
| Maior patamar sem saturação, por carga | |
| Critério que parou cada rampa | |
| Despacho p95 e leitura da API p95 a 20 simultâneas | |
| Pico de 200: perdidos, duplicados, tempo até todos finais | |
| 24 h: tendência da memória do core (MB por hora) | |
| Observações e erros | |
