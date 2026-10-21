# Roteiro de execução — PoC-01, Trilha B (Windows Server)

> Código descartável (DEC-50). Este roteiro é para a equipe executar a Trilha B em máquinas Windows Server sob demanda no Azure (DEC-55, que substituiu a DEC-51) e devolver os resultados brutos. **Nenhum passo deste roteiro foi executado em Windows pelos autores**: os scripts foram escritos e tiveram a sintaxe validada no PowerShell 7 em Linux, mas o comportamento no Windows está **pendente — executar no Windows**. Qualquer erro encontrado é um resultado da PoC: registre-o em vez de contorná-lo em silêncio.

## 1. O que será executado

Para **cada** versão do Windows Server (2019, 2022 e 2025), uma rodada com quatro partes:

| Parte | Script | Duração estimada | Saída principal |
| --- | --- | --- | --- |
| A. Testes automatizados (SQLite e PostgreSQL) | `Invoke-Tests.ps1` | 10 a 15 min | `test-results.txt` |
| B. Campanha de 1.000 falhas — SQLite | `Invoke-Campaign.ps1 -Db sqlite` | cerca de 3 h | `campaign.csv` |
| C. Campanha de 1.000 falhas — PostgreSQL | `Invoke-Campaign.ps1 -Db postgres` | cerca de 3 h | `campaign.csv` |
| D. Série de 20 reinícios do servidor, por banco | `Register-RebootCycle.ps1` | 1 a 2 h por banco | `reboot.csv` |

As durações vêm das execuções em Linux e são só uma referência.

Tipos de falha da campanha:

| Tipo de falha | Como é injetada | SQLite | PostgreSQL |
| --- | --- | --- | --- |
| Queda do core | Encerramento forçado do processo (`TerminateProcess`) | sim | sim |
| Queda do agente | Encerramento forçado do processo | sim | sim |
| Perda de rede agente–core | Regra de firewall ou proxy TCP do harness (ver seção 6) | sim | sim |
| Reinício do banco | `Stop-Service` / `Start-Service` do PostgreSQL | não se aplica (o SQLite não é um serviço) | sim |
| Reinício do servidor | Série separada de 20 reinícios (parte D) | sim | sim |

Rode as partes uma de cada vez na mesma máquina. Não rode B e C em paralelo, para que o tempo de retomada medido não sofra interferência.

## 2. Provisionamento no Azure (DEC-55)

A DEC-55 substituiu a AWS (DEC-51) pelo Azure. Há dois modos: **automatizado**, preferido, em que o Azure CLI cria as máquinas e executa tudo sem RDP; e **manual**, com as seções 3 a 9 executadas na própria VM.

Os valores abaixo são **sugestões**: o plano da PoC não fixa o perfil da Trilha B. Qualquer escolha serve, desde que seja registrada (seção 9).

- **Imagens:** `MicrosoftWindowsServer:WindowsServer:2019-datacenter-gensecond`, `2022-datacenter-g2` e `2025-datacenter-g2`.
- **Tamanho:** `Standard_D4s_v5`, o perfil Mínimo do plano (4 vCPU, 16 GB). Use o mesmo nas três versões.
- **Disco:** SSD Premium de 128 GB.
- **Rede:** NSG **sem nenhuma regra de entrada** (nem RDP). O IP público serve só para downloads de saída.
- **Custo (R-20):** apague o grupo de recursos ao fim (`teardown.sh`).
- **Antivírus:** mantenha o Microsoft Defender **ativo**, como em produção. O script `Get-Environment.ps1` registra o estado dele em cada rodada.

### Modo automatizado (Azure CLI)

#### Pré-requisitos do modo automatizado

- Uma máquina de controle com `az`, `git` e `python3`.
- Um *service principal* com a função Contributor no grupo de recursos da PoC.
- As credenciais em variáveis de ambiente. Os **nomes** são configuráveis em `scripts/azure/common.sh`; os padrões são `AZ_APP_CLIENT`, `AZ_APP_TENTANT` e `AZ_SECRET_VALUE`.

#### Execução

```sh
cd scripts/azure
./login.sh                      # segredo entregue ao az por descritor de arquivo, nunca na linha de comando
./provision.sh                  # grupo de recursos, storage, rede sem entrada, 3 VMs
./upload-code.sh                # git archive do commit atual + SAS de curta duração (guardados fora do repositório)
for v in 2019 2022 2025; do
  ./remote.sh $v bootstrap.ps1
  ./remote.sh $v launch.ps1 JOB=round "ARGS=-PythonVersion {{PYTHON_VERSION}} -PostgresInstallerUrl '{{PG_INSTALLER_URL}}'"
done
./remote.sh 2022 status.ps1 TAIL=5                   # acompanhar (repetir)
./remote.sh 2022 launch.ps1 JOB=reboot "ARGS=-Db sqlite"     # depois que o round terminar
./remote.sh 2022 launch.ps1 JOB=reboot "ARGS=-Db postgres"   # depois que a série do SQLite terminar
./remote.sh 2022 upload.ps1 LABEL=final              # zip dos resultados para o storage
./fetch-results.sh ../../results/azure-<data>
./teardown.sh --yes
```

**O que faz o job `round`**, nas partes A a C:

1. instala os pré-requisitos;
2. compila;
3. roda os testes;
4. testa o firewall e escolhe o modo de perda de rede;
5. roda a campanha SQLite e depois a campanha PostgreSQL.

As sementes são derivadas da versão do Windows: 2019001 (SQLite), 2019002 (PostgreSQL), 2019003 e 2019004 (reinícios).

#### Segurança

- O código e os resultados trafegam por um Storage Account privado, com URLs SAS válidas por 3 dias. As de código só permitem leitura; as de resultado só permitem criar e gravar.
- As URLs ficam só no diretório de estado local (`~/.automatos-poc-azure`) e no script entregue à VM pelo run-command.
- A senha de administrador da VM é aleatória, usada uma vez e descartada; ninguém faz logon.

## 3. Pré-requisitos

1. Abra o PowerShell **como administrador**.
2. Copie o código da PoC para `C:\poc\src`. Use um destes caminhos:
   - `git clone --branch poc/poc-01-track-b <url-do-repositório> C:\poc\src` (repositório privado: use credencial própria da equipe, nunca grave o token em script);
   - ou um zip da branch.
3. Escolha o instalador do PostgreSQL para Windows x64 na página oficial da EDB (<https://www.enterprisedb.com/downloads/postgres-postgresql-downloads>) e copie o link direto.
   - Use a **mesma versão** nas três máquinas.
   - Sugestão: a mesma série principal usada em Linux (16.x).
4. Rode a instalação:

```powershell
Set-ExecutionPolicy -Scope Process Bypass -Force
cd C:\poc\src\poc\poc-01-track-b\scripts\windows
.\Install-Prerequisites.ps1 -PythonVersion 3.13.7 -PostgresInstallerUrl '<link-do-instalador-EDB>'
```

O script:

- instala o .NET 10 SDK, o Python e o PostgreSQL;
- usa como senha do superusuário um valor aleatório, gravado só num arquivo de opções temporário que é apagado em seguida;
- troca o acesso local (`127.0.0.1`) do PostgreSQL para `trust`. **Faça isso apenas nesta VM de teste descartável.**

Depois, **feche e abra** uma nova janela do PowerShell como administrador, para o PATH novo valer. Confira:

```powershell
dotnet --list-sdks
python --version
Get-Service postgresql*
```

## 4. Compilação

```powershell
cd C:\poc\src\poc\poc-01-track-b
.\scripts\windows\Build.ps1
```

- A restauração usa `--locked-mode`: os pacotes precisam bater com os `packages.lock.json` versionados, que incluem hashes.
- Se a restauração falhar por divergência, **pare e registre**. Não atualize os arquivos de lock.

## 5. Parte A — testes automatizados

```powershell
New-Item -ItemType Directory -Force C:\poc\runs | Out-Null
.\scripts\windows\Invoke-Tests.ps1 -PgConnection 'Host=127.0.0.1;Port=5432;Username=postgres' -OutFile C:\poc\runs\test-results.txt
```

São 26 testes (13 cenários × 2 bancos). Os nomes seguem os critérios de aceitação: `CA_008_1…`, `CA_009_1…` a `CA_009_5…`, `CA_012_2…`, `INV_…`.

## 6. Escolha do modo de perda de rede

O Windows Firewall normalmente **não filtra tráfego de loopback**. Como o core e os agentes rodam na mesma máquina, uma regra de firewall pode não ter efeito nenhum. Verifique antes da campanha:

```powershell
.\scripts\windows\Test-FirewallBlock.ps1 -Port 7443
```

- `RESULT: firewall blocks this path`: use `-NetMode firewall`. Cada agente roda a partir de um executável próprio (`agent-1.exe`, `agent-2.exe`), e a regra bloqueia só aquele programa.
- `RESULT: firewall does NOT block this path`: use `-NetMode proxy`. O harness interrompe o tráfego num proxy TCP entre agente e core.
  - Registre essa escolha na ficha. O proxy simula a perda, mas não é uma regra de firewall.

## 7. Partes B e C — campanhas de 1.000 falhas

Escolha uma semente por campanha e anote-a. Exemplo para o Windows Server 2022:

```powershell
cd C:\poc\src\poc\poc-01-track-b
.\scripts\windows\Invoke-Campaign.ps1 -Db sqlite   -WorkDir C:\poc\runs\ws2022-sqlite -Seed 2022001 -NetMode proxy
.\scripts\windows\Invoke-Campaign.ps1 -Db postgres -WorkDir C:\poc\runs\ws2022-pg     -Seed 2022002 -NetMode proxy -PgService postgresql-x64-16
```

- Confira o nome do serviço com `Get-Service postgresql*`.
- Cada linha do terminal mostra uma injeção e o resultado das cinco invariantes. Ao final aparecem a linha `final (quiesced)` e `total invariant violations: N`.
- Código de saída `0` significa zero violações.
- **Não interrompa** a campanha para "corrigir" algo. Se ela travar por mais de 15 minutos sem nova linha:
  1. salve o diretório da rodada;
  2. registre a última linha;
  3. rode `Collect-Results.ps1` (seção 9).

Para reproduzir uma campanha, use a mesma semente. A ordem e os tipos de falha se repetem; os instantes exatos dependem da máquina.

## 8. Parte D — série de 20 reinícios do servidor

Para cada banco (um por vez):

```powershell
.\scripts\windows\Register-RebootCycle.ps1 -Db sqlite   -WorkDir C:\poc\runs\ws2022-sqlite-reboot -Cycles 20 -Seed 2022003
# depois que a série do SQLite terminar:
.\scripts\windows\Register-RebootCycle.ps1 -Db postgres -WorkDir C:\poc\runs\ws2022-pg-reboot     -Cycles 20 -Seed 2022004 -PgService postgresql-x64-16
```

Funcionamento:

- Uma tarefa agendada (`AutomatOS-PoC-RebootCycle`, conta SYSTEM, disparo na inicialização) roda um ciclo por boot:
  1. sobe o core e os agentes;
  2. mede o tempo até o core ficar pronto e até o primeiro resultado aceito;
  3. verifica as invariantes;
  4. gera carga por 10 a 30 s;
  5. reinicia a máquina com `Restart-Computer -Force`.
- No último ciclo, drena a carga, faz a verificação final e **remove a tarefa sozinha**.
- Acompanhe pelo arquivo `stdout.txt` e pelo `reboot.csv` do diretório da série.
- A conexão RDP cai a cada reinício: isso é esperado.
- Se a série parar no meio (por exemplo, a tarefa não iniciou após o boot):
  1. registre o ciclo em que parou;
  2. remova a tarefa com `Unregister-ScheduledTask AutomatOS-PoC-RebootCycle`;
  3. colete os resultados.

`Restart-Computer -Force` é um reinício do sistema, não um corte de energia.

- Se a equipe quiser testar também o corte abrupto, use `az vm stop --skip-shutdown` seguido de `az vm start`, uma vez por ciclo.
- Anote na ficha que modo foi usado.

## 9. Coleta e devolução

Ao fim de cada parte:

```powershell
.\scripts\windows\Collect-Results.ps1 -WorkDir C:\poc\runs\ws2022-sqlite -OutZip C:\poc\results\ws2022-sqlite-campaign.zip
```

O zip contém:

- `campaign.csv` ou `reboot.csv`;
- `environment.json`, com versões, tipo de instância e estado do Defender;
- `parameters.txt` e `stdout.txt`;
- os logs do core e dos agentes.

Certificados de teste e bancos ficam de fora. Envie também o `test-results.txt` da parte A.

Nomeie os arquivos como `<versão>-<banco>-<parte>.zip`, por exemplo `ws2019-pg-reboot.zip`.

Para um resumo rápido na própria máquina:

```powershell
python .\analysis\summarize.py C:\poc\runs\ws2022-sqlite\campaign.csv C:\poc\runs\ws2022-pg\campaign.csv
```

### Ficha da rodada (preencher uma por versão do Windows)

| Campo | Valor |
| --- | --- |
| Versão e build do Windows Server | |
| Tamanho da VM Azure / região | |
| Versão do .NET SDK / runtime | |
| Versão do Python | |
| Versão do PostgreSQL | |
| Defender ativo? Exclusões? | |
| Modo de perda de rede (firewall ou proxy) | |
| Modo de reinício (Restart-Computer ou parada forçada no Azure) | |
| Sementes (SQLite, PostgreSQL, reinício SQLite, reinício PostgreSQL) | |
| Resultado dos testes (aprovados / total) | |
| Violações na campanha SQLite / PostgreSQL | |
| Violações na série de reinícios SQLite / PostgreSQL | |
| Observações e erros | |

## 10. O que observar (achados esperados para a ADR-007 e a ADR-004)

- **HTTP/2 com TLS no Windows Server 2019.** Se os agentes não conectarem, procure nos logs `agent-*.log` mensagens `session_ended` com erros de HTTP/2, TLS ou ALPN. Esse é exatamente o ponto que a ADR-007 quer confirmar. Registre o erro e **não** troque o protocolo.
- **Job Object.** No Windows, o agente coloca cada etapa num Job Object que encerra os processos filhos quando o agente morre. Esse código nunca foi executado (só existe caminho Windows). Se aparecer `CreateJobObject failed` ou `AssignProcessToJobObject failed` nos logs, registre.
- **Firewall e loopback.** Veja a seção 6.
- **Reinício do PostgreSQL.** O PostgreSQL leva alguns segundos para voltar; o core espera e reconecta. Erros `engine_failure` no `core.log` durante o reinício são esperados; violações de invariante não são.
- **Desempenho.** Esta trilha não mede capacidade (isso é a Trilha C). Ainda assim, anote se a máquina ficou com CPU acima de 90% por longos períodos.
