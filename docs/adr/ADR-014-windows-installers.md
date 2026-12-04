# ADR-014 — Instaladores oficiais para Windows

**Estado:** Proposta em 04/12/2026 (DEC-163), aguardando a confirmação do mantenedor sobre a licença do WiX Toolset (item 2). Pedida pelo mantenedor no projeto em 04/12/2026: instalador oficial de qualidade de produção, com interface própria, três modos, atualização, reparo, remoção segura, testes automatizados e publicação no GitHub Releases e no site.
**Decisões relacionadas:** DEC-163, DEC-164, DEC-165, DEC-45, DEC-87, DEC-115, DEC-145, DEC-149, DEC-150, DEC-153, DEC-157, DEC-159, DEC-161
**Requisitos afetados:** RNF-010, RNF-012, RNF-017, RNF-003, RF-011, RF-018, RF-029

## Contexto

Até a versão 1.0.0, instalar o AutomatRPA exigia descompactar três ZIPs dependentes do .NET em uma pasta protegida e rodar à mão, num PowerShell elevado, os comandos `install core`, `setup`, `agent enrollment-code`, `install agent` e `agent enroll` da CLI (DEC-115, guia de instalação). Atualizar era `update core` e `update agent` (DEC-149). O .NET Runtime 10 e o Python ficavam por conta do administrador.

O mantenedor pediu (04/12/2026) um instalador oficial para Windows Server 2019, 2022 e 2025 com:

- três modos: **Standalone** (tudo na máquina), **Server** (core, console web e orquestração) e **Runtime** (só o agente, ligado a um servidor existente), e espaço para componentes futuros (o editor visual da V2);
- interface moderna com a marca do site, em pt-BR e inglês, com as páginas de boas-vindas, licença, modo, componentes, pasta, parâmetros, verificação do ambiente, resumo, progresso, erros com sugestão e conclusão;
- pré-requisitos, serviços, firewall só com as portas necessárias, ACLs, atualização que preserva tudo, reparo, *rollback*, remoção que nunca apaga dados sem autorização, *logs*, instalação silenciosa, corporativa e *offline*;
- integridade (SHA-256, SBOM), assinatura de código pronta para certificado real, nenhum segredo no pacote e nenhum mecanismo de segurança do Windows desligado;
- *pipeline* que só publica uma versão estável com todos os testes de instalação aprovados, e os arquivos `AutomatRPA-Setup-x64.exe`, `AutomatRPA-Server-x64.msi`, `AutomatRPA-Runtime-x64.msi`, `AutomatRPA-Portable-x64.zip`, `SHA256SUMS.txt` e `SBOM.json`.

Restrições já decididas: secrets nunca em argumento, variável de ambiente ou log (RF-011, RNF-003); o canal de administração local só aceita administrador elevado (ADR-013); o agente drena antes de trocar de binário (DEC-149); os bancos só migram para frente (DEC-149); nenhuma dependência com custo recorrente ou licença incompatível (RNF-012; ADR-005 recusou o JsonSchema.Net pelo EULA de *Open Source Maintenance Fee*).

## Alternativas

| Opção | A favor | Contra |
| --- | --- | --- |
| A. WiX Toolset 5.0.2 (MSI + Burn) | Formato nativo do Windows Installer: transação com *rollback*, reparo, `MajorUpgrade`, GPO, Intune, SCCM e `msiexec /qn`; Burn encadeia pré-requisitos e embute tudo para uso *offline*; interface própria por *bootstrapper application* gerenciada; binários só sob MS-RL | MS-RL é recíproca por arquivo; a 5.0.2 não recebe mais correções (a linha atual é a 6/7); a interface fica em .NET Framework 4.7.2 (o Burn não hospeda .NET 10) |
| B. WiX Toolset 6 ou 7 | Linha mantida | Os binários exigem o EULA de *Open Source Maintenance Fee* (taxa a partir de US$ 10 mil de receita anual), o mesmo motivo da recusa da ADR-005 |
| C. Inno Setup ou NSIS | Licenças permissivas, interface simples | Não geram MSI: sem transação do Windows Installer, sem reparo nem implantação corporativa por GPO e Intune; *rollback* e atualização teriam de ser escritos à mão |
| D. MSIX | Moderno, isolado | Não registra serviços do Windows com conta virtual nem regras de firewall da forma que a ADR-006 e a DEC-115 pedem; pouco usado em servidores |
| E. Só a CLI (como na 1.0) | Já existe | Não atende ao pedido: exige conhecimento técnico, não tem interface, nem reparo, nem pacote corporativo |

## Decisão

1. **Formato.** Dois pacotes MSI por máquina (`AutomatRPA-Server-x64.msi` e `AutomatRPA-Runtime-x64.msi`) e um *bundle* Burn (`AutomatRPA-Setup-x64.exe`) que os encadeia com os instaladores oficiais do .NET Runtime 10 e do ASP.NET Core Runtime 10, todos embutidos, sem *download* na instalação. Os modos são condições do *bundle*: Standalone instala os dois MSI, Server o primeiro, Runtime o segundo. Um componente novo (como o editor visual da V2) é um pacote novo na cadeia, uma entrada em `installer/components.json` e os seus textos.
2. **Ferramenta.** WiX Toolset 5.0.2, a última versão cujos binários são só MS-RL, fixada por versão e por *hash* nos *lockfiles* (RNF-012). Os arquivos do WiX que vão dentro dos instaladores (motor do Burn, `WixToolset.BootstrapperApplicationApi.dll`, `mbanative.dll`, a biblioteca de ações do `WixToolset.Util`) vão sem modificação, com o aviso e o endereço do código-fonte em `installer/THIRD-PARTY-NOTICES.txt`; nenhum código do produto se liga a eles. A verificação de licenças aceita MS-RL só nos pacotes usados apenas em `installer/`. Migrar para uma linha mantida do WiX volta a ser avaliado se ela deixar o EULA ou se a 5.0.2 tiver uma falha de segurança sem correção.
3. **Lógica no produto, não no pacote.** As ações customizadas dos MSI (diferidas, sem impersonação, com *rollback* e *commit*) chamam a CLI nova do próprio pacote: `automatrpa installer configure|rollback|commit|remove core|agent`. Ela usa as mesmas rotinas da DEC-115 (serviço com conta virtual, ACLs, chave do cofre, regra de entrada só com as duas portas, vagas, regra de saída das vagas) e tem testes no Linux com dublês do Windows.
4. **Pasta por versão e atualização.** Os programas ficam em `%ProgramFiles%\AutomatRPA\<versão>\{core,agent,cli,python}`; os dados continuam em `%ProgramData%\AutomatRpa`. O `MajorUpgrade` remove a versão anterior depois da nova configurada (`afterInstallFinalize`). Numa atualização, a CLI: lê as configurações da linha de comando do serviço instalado (pasta de dados, portas, limite de execuções, vagas, Python), que valem sobre as do pacote; grava um diário; para o core; copia a pasta de dados para `%ProgramData%\AutomatRpa\installer\core\data-before-upgrade` depois de conferir o espaço livre; reaponta o serviço para o binário novo; e espera o canal de administração responder. O agente é drenado antes (DEC-149). Qualquer falha devolve os dados copiados, a linha de comando anterior e a regra de firewall, e reinicia o serviço; o *commit* apaga a cópia. A mesma rotina assume uma instalação manual da 1.0 (ZIPs e CLI), mantendo os dados.
5. **Remoção.** Remove serviços, regras de firewall, contas de vaga e os arquivos de programa. Mantém a pasta de dados, a chave do cofre e o estado do agente; apagá-los é um passo manual e explícito descrito no guia. O .NET fica instalado (é permanente na cadeia).
6. **Segredos e elevação.** Nenhum segredo vira propriedade do MSI ou variável do Burn. Na instalação interativa a interface pede elevação uma vez, no início, e depois dos pacotes executa `setup`, `agent enrollment-code` e `agent enroll` da CLI com as senhas, a frase de recuperação e o código na entrada padrão, a partir de `SecureString`, sem nunca registrá-los. Na instalação silenciosa, a configuração inicial e o cadastro são feitos depois com a CLI, como no guia.
7. **Interface.** *Bootstrapper application* WPF em .NET Framework 4.7.2 (presente em toda versão suportada do Windows Server), fora do processo do motor, com as cores do automatrpa.org, textos em inglês e pt-BR (o idioma do Windows escolhe e um botão troca) e verificação do ambiente (versão do Windows, 64 bits, administrador, espaço, portas livres com o processo que as ocupa, .NET, reinício pendente, controlador de domínio, alcance do servidor). Uma execução silenciosa não carrega WPF, então funciona no Server Core.
8. **Python.** O pacote Runtime instala a distribuição *embeddable* oficial do Python (3.14.x, PSF-2.0), fixada por SHA-256, como intérprete privado do agente; pode ser trocado por um intérprete do servidor (`PYTHONEXE`).
9. **Integridade e assinatura.** `installer/build.ps1` assina com `signtool` os binários do produto, os MSI, o motor do Burn (*detach* e *reattach*) e o *bundle*, com carimbo de tempo RFC 3161, quando há um certificado de assinatura de código; sem certificado, avisa e não assina. Um certificado autoassinado descartável é usado só nos testes de CI. O `SHA256SUMS.txt` cobre todos os arquivos da versão e é assinado pela chave do Azure Key Vault (DEC-153); o `SBOM.json` (CycloneDX) inclui os componentes do instalador.
10. **Testes e publicação.** `.github/workflows/installer.yml` gera os instaladores no Windows e roda, no Windows Server 2022 e 2025 limpos do GitHub, os cenários de `installer/tests`: Standalone sem .NET prévio, reparo, remoção mantendo dados e reinstalação sobre eles; Server e Runtime separados; atualização de uma versão anterior com dados, histórico, certificado e vagas preservados; assunção de uma instalação manual da 1.0.0; porta ocupada com *rollback* completo; usuário sem privilégio; *downgrade* recusado; assinaturas. Os cenários de instalação, atualização e assunção executam uma automação real (`std.data.csv_sum`) num slot isolado. O workflow `release` só assina e publica depois de todos passarem.

## Justificativa

O Windows Installer é o único formato que dá, sem código próprio, transação com *rollback*, reparo, atualização e implantação corporativa, que o pedido exige. O WiX é a ferramenta aberta de referência para ele, e só a 5.0.2 tem binários sob uma licença aberta sem taxa. A MS-RL obriga a oferecer o código-fonte dos arquivos do WiX que distribuímos, sem modificação, o que o aviso e o *link* para a etiqueta v5.0.2 cumprem; não alcança os arquivos do AutomatRPA. Pôr a lógica de serviço, ACL, firewall, cópia e *rollback* na CLI reaproveita o código já validado no Windows (DEC-115, DEC-149, DEC-154) e o torna testável no Linux, em vez de espalhá-lo em ações customizadas.

## Consequências

- Positivas: instalação sem conhecimento técnico; atualização e volta automáticas; pacotes MSI para GPO, Intune e SCCM; uso *offline*; um único conjunto de rotinas para o instalador e a CLI.
- Negativas: o WiX 5.0.2 não recebe correções; a interface fica em .NET Framework 4.7.2; o *bundle* cresce cerca de 70 MB pelos instaladores do .NET; dois cenários pedidos não rodam nos executores do GitHub (duas máquinas em rede e reinício no meio da instalação) e ficam para as VMs do Azure (DEC-154), com a limitação registrada no guia.
- A fazer: o mantenedor obtém um certificado de assinatura de código (OV ou EV, com chave em *token*, HSM ou Azure Key Vault) e o configura como descrito em `docs/operations/code-signing.md`; o repositório precisa ser público para os *links* do site funcionarem para todos.

## Validação

Os cenários de `installer/tests` em cada PR que mexe no instalador e em cada versão. Reabre a decisão: uma falha de segurança sem correção no WiX 5.0.2; uma mudança de licença do WiX; a necessidade de um modo que o Windows Installer não cubra.
