# Instalação do AutomatRPA pelo programa de instalação

Estado: ADR-014 (proposta, DEC-163). O `.github/workflows/installer.yml` gera os instaladores e roda todos os cenários
de `installer/tests` no Windows Server 2022 e 2025 limpos do GitHub. O Windows Server 2019 é suportado, mas não tem
execução automatizada (DEC-87). Duas máquinas em rede e um reinício no meio da instalação não são cobertos pelos
executores do GitHub (seção 10). A instalação manual pela CLI continua em [instalacao.md](instalacao.md); o contexto
de segurança está em [seguranca-da-instalacao.md](seguranca-da-instalacao.md).

## 1. Requisitos do sistema

| | |
| --- | --- |
| Windows | Windows Server 2019 (build 17763), 2022 ou 2025, 64 bits, com Experiência Desktop ou Server Core (no Server Core, só a instalação silenciosa). Windows 10/11 x64 serve para avaliação. |
| Permissão | Administrador local. O programa de instalação pede a elevação uma vez. |
| Disco | 1 GB para os programas; 2 GB livres para os dados do servidor e, numa atualização, mais o tamanho dos dados (uma cópia é feita antes). |
| Memória e CPU | Servidor de referência de 16 vCPU e 32 GB para 200 fluxos e 20 execuções simultâneas (RNF-014); 2 vCPU e 4 GB para avaliação. |
| Rede | TCP 8443 (console web e API) e 7443 (runtimes) de entrada no servidor, ambas configuráveis; o runtime só precisa sair para a 7443 do servidor. |
| Software | Nada: o programa de instalação traz o .NET Runtime 10 e o ASP.NET Core Runtime 10, e o pacote do runtime traz um Python 3.14 privado. |
| Não suportado | Controlador de domínio para o runtime (as contas de vaga virariam contas do domínio). |

## 2. Qual arquivo

Todos os arquivos ficam na [página de versões](https://github.com/Lbrums/automatrpa/releases/latest), com nomes fixos:

| Arquivo | Para |
| --- | --- |
| `AutomatRPA-Setup-x64.exe` | A maioria das instalações: o assistente, ou silenciosa com `/quiet`. Tudo vai dentro dele; nada é baixado durante a instalação. |
| `AutomatRPA-Server-x64.msi` | Implantação corporativa (GPO, Intune, Configuration Manager) do servidor. Pede o .NET e o ASP.NET Core Runtime 10 já instalados. |
| `AutomatRPA-Runtime-x64.msi` | Implantação corporativa de um runtime. Mesmo pré-requisito. |
| `AutomatRPA-Portable-x64.zip` | Os mesmos arquivos sem instalador, para os comandos de instalação da CLI ([instalacao.md](instalacao.md)). |
| `SHA256SUMS.txt`, `SHA256SUMS.txt.sig`, `SBOM.json` | Integridade e inventário (seção 9). |

Confira o arquivo baixado antes de executá-lo: `Get-FileHash .\AutomatRPA-Setup-x64.exe -Algorithm SHA256` deve
mostrar o valor do `SHA256SUMS.txt` e, quando o projeto tiver certificado de assinatura de código,
`Get-AuthenticodeSignature` deve dizer `Valid`.

## 3. Tipos de instalação

- **Standalone**: o servidor (serviço do core, console web, API, agendamentos, filas e a linha de comando
  `automatrpa`) e um runtime (serviço do agente com vagas isoladas e um Python privado) no mesmo computador. Para
  a primeira instalação, uma avaliação ou uma equipe pequena.
- **Server**: só o servidor. Runtimes em outros servidores se ligam a ele.
- **Runtime**: só o runtime, cadastrado num servidor existente com um código de uso único.

Cada tipo pode ser instalado depois em outro servidor: um servidor Standalone recebe mais runtimes como um Server.

## 4. Instalação interativa

Execute o `AutomatRPA-Setup-x64.exe` e permita que ele rode como administrador. O assistente, em português ou inglês
(o idioma do Windows; o botão no alto troca), passa por:

1. **Boas-vindas** e **Licença** (Apache-2.0; os avisos de terceiros estão a um clique).
2. **Tipo de instalação** (seção 3) e **Componentes**: o Python privado pode ser trocado por um intérprete do
   servidor; a linha do .NET diz se ele será instalado.
3. **Local**: a pasta dos programas (padrão `C:\Program Files\AutomatRPA`; cada versão vai para uma subpasta que só
   administradores alteram), a pasta de dados do servidor (padrão `C:\ProgramData\AutomatRpa\core`) e a pasta de
   estado do runtime (padrão `C:\ProgramData\AutomatRpa\agent`).
4. **Configurações**: as portas e as vagas, depois a configuração inicial de um servidor novo (nome da instalação,
   ambientes, primeiro administrador e senha, frase de recuperação do cofre e o arquivo novo da chave de
   recuperação, certificado HTTPS: autoassinado para avaliação ou um `.pfx` da sua autoridade) ou o cadastro de um
   runtime (o endereço `https://<servidor>:7443` e o código de uso único gerado no servidor com
   `automatrpa agent enrollment-code --environment production`). "Só instalar agora" deixa isso para a CLI.
5. **Verificação do sistema**: versão do Windows, 64 bits, administrador, espaço livre, portas livres (com o programa
   que ocupa uma porta), .NET, reinício pendente, controlador de domínio, servidor respondendo. Os itens em vermelho
   precisam ser corrigidos antes.
6. **Resumo**, depois **Instalação**, com o progresso de cada pacote e de cada passo da configuração.
7. **Conclusão**: o endereço do console web e **Abrir o AutomatRPA**, o guia de instalação e o log.

Leve o arquivo da chave de recuperação para fora do servidor na hora e guarde a frase longe dele
([seguranca-da-instalacao.md](seguranca-da-instalacao.md)). Com o certificado autoassinado, o navegador pede para
aceitá-lo na primeira vez.

## 5. Instalação silenciosa e corporativa

O programa de instalação aceita `/quiet` (sem janela) ou `/passive` (só o progresso), `/norestart`, `/log <arquivo>` e
estas configurações no formato `Nome=valor`:

| Configuração | Padrão | |
| --- | --- | --- |
| `Mode` | `Standalone` | `Standalone`, `Server` ou `Runtime` |
| `InstallFolder` | `C:\Program Files\AutomatRPA` | pasta dos programas |
| `DataDir` | `C:\ProgramData\AutomatRpa\core` | dados do servidor |
| `ApiPort`, `AgentPort` | `8443`, `7443` | portas do servidor |
| `StateDir` | `C:\ProgramData\AutomatRpa\agent` | estado do runtime |
| `Slots` | `2` | automações ao mesmo tempo (1 a 64) |
| `PythonExe` | Python privado | um intérprete do servidor no lugar dele |
| `DrainWait` | `30` | minutos que uma atualização espera as automações do runtime terminarem |

```powershell
.\AutomatRPA-Setup-x64.exe /quiet /norestart /log C:\Windows\Temp\automatrpa-setup.log Mode=Server ApiPort=443
```

Códigos de saída: `0` concluído, `3010` concluído e o Windows precisa reiniciar, `1602` cancelado, `1618` outra
instalação em andamento, `1638` há uma versão mais nova instalada; qualquer outro é falha, desfeita (o log diz o
motivo).

Segredos nunca são configurações. Depois de uma instalação silenciosa, faça a configuração inicial e o cadastro pela
CLI, que lê os segredos sem eco ou da entrada padrão, num PowerShell elevado (a CLI fica no PATH):

```powershell
automatrpa setup --name "<nome>" --mode production --admin <usuário> --tls-pfx <certificado.pfx> --recovery-key-out <arquivo novo>
automatrpa agent enrollment-code --environment production          # no servidor
automatrpa agent enroll --core https://<servidor>:7443 --name <nome>  # no runtime, o código na entrada padrão
```

Os pacotes `.msi` recebem as mesmas configurações como propriedades (`INSTALLROOT`, `DATADIR`, `APIPORT`,
`AGENTPORT`, `STATEDIR`, `SLOTS`, `PYTHONEXE`, `DRAINWAIT`) com
`msiexec /i AutomatRPA-Server-x64.msi /qn /l*v <log> APIPORT=443`. Implante antes o .NET Runtime 10 e o ASP.NET Core
Runtime 10 (x64); sem eles, os pacotes recusam a instalação.

## 6. Atualização

Execute o programa de instalação da versão nova (assistente ou `/quiet`) ou implante o `.msi` novo. Não é preciso
desinstalar antes. A atualização:

- mantém as pastas, portas, limite de execuções, vagas e intérprete com que os serviços rodam, e todos os fluxos,
  credenciais, configurações, usuários, permissões, execuções e o certificado HTTPS (os runtimes cadastrados mantêm a
  fixação);
- drena o runtime antes: ele para de receber trabalho e espera até `DrainWait` minutos pelas automações em andamento
  (DEC-149);
- para o core, copia a pasta de dados para `C:\ProgramData\AutomatRpa\installer\core\data-before-upgrade`, aponta o
  serviço para a versão nova e espera ela responder; o core novo migra os bancos;
- em qualquer falha, devolve os dados copiados, o serviço anterior e a regra de firewall e inicia a versão anterior,
  e então remove os arquivos novos (*rollback* do Windows Installer); no sucesso, apaga a cópia e a pasta da versão
  anterior.

A atualização também assume uma instalação feita à mão com os ZIPs da 1.0 e a CLI, mantendo os dados e as
configurações; a pasta desses ZIPs deixa de ser usada, e você a apaga depois que a nova versão estiver rodando (o
programa de instalação remove só o que instalou). Uma versão mais antiga que a instalada é recusada (código `1638`): os bancos só migram para frente.
Numa atualização planejada, um backup antes continua sendo boa prática (`automatrpa backup create`,
[backup-restauracao.md](backup-restauracao.md)).

## 7. Reparo e remoção

Em **Configurações > Aplicativos** (ou Programas e Recursos), escolha AutomatRPA e **Modificar** para chegar a
**Reparar** ou **Desinstalar**, ou rode `AutomatRPA-Setup-x64.exe /repair /quiet` ou `/uninstall /quiet`.

- **Reparar** repõe arquivos de programa ausentes ou danificados e o registro dos serviços; os dados não são tocados.
- **Desinstalar** remove os serviços, as regras de firewall, as contas de vaga e os arquivos de programa. **Mantém** a
  pasta de dados, a chave do cofre e o estado do runtime, então instalar de novo continua de onde parou. O .NET fica
  (outros programas podem usá-lo).

Para apagar tudo depois de desinstalar, o que não tem volta e perde todas as credenciais sem um backup e a chave de
recuperação, num PowerShell elevado:

```powershell
Remove-Item -Recurse -Force C:\ProgramData\AutomatRpa
# O protetor do cofre e a chave de promoção: chaves de máquina CNG com o nome da pasta de dados (seguranca-da-instalacao.md).
```

## 8. Configuração depois da instalação

- Portas: as portas do servidor são configurações do serviço; mude-as reinstalando pelo assistente ou com `ApiPort=`
  e `AgentPort=` na silenciosa. A regra de firewall abre só essas duas portas, só para o programa do core.
- Mais runtimes: instale o tipo Runtime em outros servidores e cadastre cada um com o seu código.
- Um certificado da sua autoridade: `automatrpa tls set-certificate --tls-pfx <arquivo>` ([instalacao.md](instalacao.md)).
- Diretório (LDAPS), e-mail, agendamentos e ambientes: o guia de operação ([operacao.md](operacao.md)).

## 9. Integridade, assinatura e inventário

Cada versão publica o `SHA256SUMS.txt` com o SHA-256 de todos os arquivos, assinado pela chave de versão do projeto
(`SHA256SUMS.txt.sig`, [release.md](release.md)), e o `SBOM.json`, um SBOM CycloneDX de todos os componentes, inclusive
os dos instaladores (WiX Toolset, instaladores do .NET, Python). Os instaladores e os binários do produto recebem
assinatura Authenticode quando o projeto tiver certificado de assinatura de código
([assinatura-de-codigo.md](assinatura-de-codigo.md)); até lá, confira pelo `SHA256SUMS.txt` assinado.

## 10. Solução de problemas e recuperação

| Sintoma | Causa e correção |
| --- | --- |
| "A porta 8443 é usada por outro programa" | Outro programa escuta na porta (a verificação diz qual). Pare-o ou escolha outra porta. |
| Código `1618` | Outra instalação em andamento (muitas vezes o Windows Update). Espere e rode de novo. |
| Código `1638` | Há um AutomatRPA mais novo instalado. Use o programa de instalação dele. |
| Código `1603`, "as alterações foram desfeitas" | Um passo da configuração falhou. O log do programa de instalação (`%TEMP%\AutomatRPA_*.log`, ou o arquivo de `/log`) e os logs dos pacotes ao lado dizem qual; causas comuns: porta tomada durante a instalação, antivírus bloqueando os serviços, pasta de dados presa por outro programa. Nada fica pela metade. |
| Os programas foram instalados, mas a configuração inicial falhou | O assistente diz qual passo. Rode-o de novo pela CLI, como na seção 5; o resto da instalação está completo. |
| O runtime não recebe trabalho | `automatrpa slot status` e, no servidor, `automatrpa admin status`; o runtime alcança a 7443 do servidor; o código de cadastro foi gerado para o ambiente certo. |
| Uma atualização foi interrompida por falta de energia | Rode o programa de instalação de novo: o diário em `C:\ProgramData\AutomatRpa\installer` faz a execução seguinte devolver primeiro os dados copiados. Se o core não iniciar, restaure o último backup ([backup-restauracao.md](backup-restauracao.md)). |
| O programa de instalação não abre no Server Core | O Server Core não tem WPF: use `/quiet` ou os pacotes `.msi`. |

Fora dos testes automatizados (ADR-014): dois servidores em rede (os testes cadastram o runtime pelo nome do próprio
computador, por TCP) e um reinício no meio da instalação. Eles estão no plano da validação no Azure (DEC-154).

## 11. Geração dos instaladores

No Windows, com o SDK do .NET de `installer/global.json`, a partir dos ZIPs da mesma versão:

```powershell
python eng/release.py build --out out\release --version 1.1.0
pwsh installer\build.ps1 -Version 1.1.0 -ReleaseDir out\release -OutDir out\installers
```

Os instaladores são gerados com o WiX Toolset 7, cujos binários vêm com o EULA de *Open Source Maintenance Fee*
([wixtoolset.org/osmf](https://wixtoolset.org/osmf/)). O projeto o aceitou (ADR-014, DEC-163), e o *build* declara
isso (`AcceptEula` em `installer/Directory.Build.props`). Quem gera os instaladores a partir de um *fork* aceita o
mesmo EULA e deve a taxa ao projeto WiX quando o usa em atividade com receita acima de US$ 10 mil por ano. O EULA
nunca alcança quem só executa os instaladores, e os arquivos do WiX dentro deles continuam sob a MS-RL.

O `build.ps1` baixa uma vez os pré-requisitos de `installer/prerequisites.json` e recusa um arquivo cujo *hash* não
confere, gera a interface, os dois pacotes, o programa de instalação e o ZIP portátil, e os assina quando há
certificado configurado ([assinatura-de-codigo.md](assinatura-de-codigo.md)). Para atualizar um pré-requisito, mude a
versão, o endereço e o *hash* em `installer/prerequisites.json` a partir da página do fornecedor (o `releases.json` da
Microsoft, python.org), num *pull request*. Os testes:
`pwsh installer\tests\Invoke-InstallerTest.ps1 -Scenario standalone -InstallersDir out\installers -Version 1.1.0`
num servidor descartável, nunca num em uso. O workflow de versão ([release.md](release.md)) faz tudo isso e só publica
quando todos os cenários passam.
