# Instalação do AutomatRPA

Situação: versão em pt-BR do [`installation.md`](../operations/installation.md) (RNF-017, DEC-157). Os comandos
são os que o teste de demonstração do M3 executa em runners de CI limpos com Windows Server 2022 e 2025
(`tests/AutomatRpa.Hosts.Tests/ServiceInstallerTests.cs`). A aceitação por uma pessoa de fora da equipe num
servidor de referência está pendente (veja o relatório do M3). O Windows Server 2019 é suportado, mas não tem
execução automatizada (DEC-87). Contexto de segurança e guarda da recuperação:
[seguranca-da-instalacao.md](seguranca-da-instalacao.md).

Desde a 1.1, a instalação normal é pelo programa de instalação `AutomatRPA-Setup-x64.exe`, que faz todos os passos
abaixo, verifica o servidor e atualiza, repara e remove o AutomatRPA ([instalador.md](instalador.md)). Este guia fica
para a instalação à mão a partir do `AutomatRPA-Portable-x64.zip` e para os comandos que o programa de instalação roda.

Todo comando roda num PowerShell **elevado** no servidor. Nenhuma senha, frase secreta ou código é passado como
argumento: a CLI pede o valor sem eco ou o lê da entrada padrão.

## 1. Binários

Copie o core, o agente e a CLI (com as pastas `catalog` e `web` ao lado do executável do core) para
`C:\Program Files\AutomatRPA`. O instalador recusa um binário numa pasta que uma conta diferente de SYSTEM,
Administrators ou TrustedInstaller possa alterar (DEC-115).

## 2. O core

```powershell
automatrpa install core --binary "C:\Program Files\AutomatRPA\core\AutomatRpa.Core.Host.exe"
automatrpa setup --name "<nome da instalação>" --mode production --admin <primeiro administrador> `
  --tls-pfx <certificado.pfx> --recovery-key-out <novo arquivo>
```

- `install core` registra o serviço `AutomatRpaCore` sob a conta virtual `NT SERVICE\AutomatRpaCore`, entrega a
  sua pasta de dados (por padrão `C:\ProgramData\AutomatRpa\core`) somente a SYSTEM, Administrators e essa
  conta, abre TCP 8443 (API e interface web) e 7443 (agentes) para o executável do core, cria a chave
  protetora do cofre (uma chave de máquina CNG não exportável com o nome da pasta de dados, controle total
  somente para SYSTEM e a conta do core, DEC-118) e o inicia. Outras portas: `--api-port`, `--agent-port`.
- `setup` pede a senha do administrador e a frase secreta de recuperação. Tire o arquivo de recuperação do
  servidor imediatamente ([guarda](seguranca-da-instalacao.md), seção "Guarda do arquivo de recuperação").
- `--tls-self-signed <nomes>` no lugar de `--tls-pfx` serve somente para avaliação; a CLI então precisa de
  `--pin`.
- Ao iniciar, o core cria a pasta `default` em cada ambiente que não tem uma (DEC-117) e publica o catálogo
  inicial de tipos de passo padrão (DEC-116).
- `automatrpa admin status` mostra o estado e a impressão digital da chave TLS. O core registra o log em
  `logs\core.log` na sua pasta de dados.

## 3. Um agente

No servidor do core: `automatrpa agent enrollment-code --environment production`. No servidor do agente:

```powershell
automatrpa install agent --binary "C:\Program Files\AutomatRPA\agent\AutomatRpa.Agent.exe" --slots 4 `
  --python "C:\Program Files\Python312\python.exe" --allow <endereço que os passos podem alcançar> ...
automatrpa agent enroll --core https://<core>:7443 --name <nome do agente>
```

- `install agent` registra `AutomatRpaAgent` sob `NT SERVICE\AutomatRpaAgent` (não é administrador; somente os
  dois direitos da regra 2 da ADR-006), protege a sua pasta de estado, cria as contas de slot (`arp-slot-1`…
  por padrão), deixa que elas atravessem as pastas de estado e de tentativas, aplica a regra de saída dos slots
  com os endereços de `--allow` (nenhum: nenhum destino, DEC-96), inicia o serviço e entrega a ele a senha de
  cada slot (DEC-97).
- `agent enroll` lê o código de uso único da entrada padrão e o entrega ao serviço do agente, que se registra
  sozinho para que a sua chave pertença à sua conta (DEC-115).
- O interpretador de `--python` e os seus pacotes precisam ser legíveis pelas contas de slot. As bibliotecas
  dos passos vêm do catálogo homologado (RF-024; veja o [guia de operação](operacao.md), seção 6).
- `automatrpa slot status` mostra os slots; o agente registra o log em `logs\agent.log` na sua pasta de estado e
  não roda nenhuma tentativa até estar registrado e cada slot ter a sua senha.
- Os destinos que os passos podem alcançar são a lista permitida do ambiente (RF-029, DEC-141), definida pelo
  Administrador com `PUT /api/v1/network-allowlist?environment=<nome>` (`{"items": [{"host": "erp.example",
  "port": 443}]}`). O agente a recebe do core; no servidor do agente, um administrador então roda
  `automatrpa slot firewall show` para vê-la e `automatrpa slot firewall apply` para escrevê-la na regra dos
  slots (os nomes de host são resolvidos nesse momento: aplique de novo quando os seus endereços mudarem). O
  agente só inicia uma tentativa quando a regra aplicada indica a mesma lista do despacho; a regra de
  `install agent --allow` não indica lista nenhuma, então com `--allow` nenhuma tentativa começa até o primeiro
  `apply` (falha fechada, DEC-96). Sem `--allow` e com a lista vazia, as tentativas começam na hora e não
  alcançam nada.
- Toda conexão que a regra dos slots bloqueia é auditada (CA-029.1, DEC-143): `install agent` e
  `slot firewall apply` ligam a auditoria de falhas de "Filtering Platform Connection", de modo que o Windows
  escreve o evento 5157 no log de Segurança, e a conta do agente entra em Event Log Readers para lê-lo. O core
  registra `network.connection_blocked` uma vez por destino de uma tentativa (no máximo 20). `slot firewall
  show` diz se a auditoria está ligada; se o agente não conseguir ler o log, as conexões continuam bloqueadas e
  o seu log diz o porquê.

## 4. Uso

```powershell
automatrpa login --server https://<core>:8443 --user <nome>
automatrpa flow publish <arquivo.flow.yaml> --folder <id da pasta>
automatrpa run trigger --flow <chave> --param <nome>=<valor>
automatrpa run show <id da execução>
```

Os ids das pastas vêm de `GET /api/v1/folders`; a interface web fica em `https://<core>:8443/`.

## 5. Atualização

DEC-149 (RNF-010). Copie os binários novos ao lado dos antigos, numa pasta que só administradores podem
alterar, e então:

```powershell
automatrpa update core --binary "C:\Program Files\AutomatRPA\core-0.6\AutomatRpa.Core.Host.exe" `
  --backup-out D:\backups\before-0.6.zip
automatrpa update agent --binary "C:\Program Files\AutomatRPA\agent-0.6\AutomatRpa.Agent.exe"
```

- `update core` faz um [backup](backup-restauracao.md) primeiro. Sem ele, nada muda. Depois para o serviço,
  aponta-o para o binário novo com os mesmos argumentos e a mesma conta, move a regra de entrada para o binário
  novo com as mesmas portas e o inicia. O core novo migra os seus bancos ao iniciar, somente para a frente. Um
  core mais antigo recusa um banco migrado por um mais novo. Para voltar:
  1. `automatrpa maintenance on` reinicia o core novo em modo de manutenção (DEC-159,
     [restauração](backup-restauracao.md), seção 2);
  2. restaure o backup com `--replace`;
  3. rode `automatrpa install core` de novo com o binário anterior e os mesmos `--data` e portas. Ele mantém a
     chave do cofre e inicia o serviço, que aplica a restauração antes de abrir qualquer coisa.
- As execuções em andamento continuam depois da reinicialização do core: os agentes mantêm as suas tentativas e
  os seus resultados.
- `update agent` drena o agente primeiro (`--drain-wait-min`, 60 por padrão). Os despachos novos são recusados
  e esperam na fila sem gastar uma tentativa, enquanto as tentativas em andamento terminam e chegam ao core. Se
  o tempo acabar, a drenagem termina e nada muda. Depois o serviço reinicia no binário novo e volta a aceitar
  trabalho.
- `automatrpa agent drain start | stop | status` faz a mesma drenagem à mão, para a manutenção do servidor do
  agente.
- O teste em Linux é `RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication`; a execução no
  Windows está descrita em [`windows-validation.md`](../quality/windows-validation.md).

## 6. Remoção

`automatrpa uninstall agent [--remove-slots --slots <n>]` e `automatrpa uninstall core` param e apagam os
serviços, as suas regras de firewall e os direitos das suas contas. As pastas de dados e de estado ficam, e a
chave protetora do cofre também: o cofre não pode ser aberto sem ela.
