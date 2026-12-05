# Assinatura de código dos instaladores

Estado: ADR-014 e DEC-165 (propostas). O passo de assinatura do `installer/build.ps1` roda na CI com um certificado
autoassinado descartável (o cenário `signature` do `.github/workflows/installer.yml`); ainda não há certificado de
confiança pública configurado, então os instaladores publicados não têm assinatura Authenticode até o mantenedor
adicionar um. A versão continua verificável pelo `SHA256SUMS.txt` assinado ([release.md](release.md)).

## 1. O que é assinado

Com um certificado, o `installer/build.ps1` assina com o `signtool` (resumo SHA-256, carimbo de tempo RFC 3161):

- os binários do próprio produto dentro dos pacotes (`AutomatRpa*.dll`, `AutomatRpa*.exe`, `automatrpa.exe`); os
  instaladores do .NET e o Python vêm assinados pelos fornecedores e não são assinados de novo;
- a interface `AutomatRpa.Setup.exe`;
- `AutomatRPA-Server-x64.msi` e `AutomatRPA-Runtime-x64.msi`, antes de entrarem no *bundle*;
- o motor do Burn do `AutomatRPA-Setup-x64.exe` (`wix burn detach`, assinatura, `wix burn reattach`) e depois o *bundle*.

Sem certificado, o script avisa e não assina nada. Um certificado autoassinado nunca é usado numa versão:
`-TestCertificate` existe só para os testes de instalação, que confiam nele apenas no próprio executor.

## 2. Como obter o certificado

O SmartScreen do Windows e as políticas corporativas confiam num certificado de assinatura de código de uma autoridade
pública (OV ou EV). Desde 2023 a chave privada desses certificados precisa ficar num *token*, num HSM ou num HSM na
nuvem; uma chave num `.pfx` comum não é mais emitida. Opções que cabem no workflow de versão do projeto:

- um certificado com a chave no Azure Key Vault Premium (com HSM, a mesma família do cofre da chave de versão,
  DEC-153), usado por uma ferramenta de assinatura que fala com o Key Vault;
- um serviço gerenciado de assinatura (por exemplo o Azure Artifact Signing, antes Trusted Signing), que emite
  certificados de vida curta a uma organização verificada;
- um *token* físico na máquina de um mantenedor, assinando à mão os arquivos da versão antes de publicar.

Todas têm custo anual; escolher e comprar é ato do mantenedor (DEC-165). O script atual aceita um certificado no
repositório de certificados do Windows da máquina de *build* (`ARP_SIGN_THUMBPRINT`) e, no workflow de versão, um PFX
nos segredos do repositório, para uma autoridade que ainda o permita. Um assinador pelo Key Vault ou por serviço
gerenciado é uma mudança do `Invoke-Sign` do `build.ps1` e do workflow de versão, num *pull request* próprio.

## 3. Configuração

- Localmente: importe o certificado em `Cert:\CurrentUser\My` e rode
  `pwsh installer\build.ps1 ... -CertificateThumbprint <impressão digital>` (ou `$env:ARP_SIGN_THUMBPRINT`). O
  servidor de carimbo é `http://timestamp.digicert.com`, a menos que `-TimestampUrl` ou `ARP_SIGN_TIMESTAMP_URL`
  indiquem outro servidor RFC 3161 da sua autoridade.
- No workflow de versão: os segredos do repositório `ARP_SIGN_PFX_BASE64` (o PFX em base64) e `ARP_SIGN_PFX_PASSWORD`.
  O job importa o PFX no repositório do usuário do executor, apaga o arquivo e assina; o cenário `signature` então
  confere cada assinatura no Windows Server 2022 e 2025. Os segredos nunca aparecem no log.

## 4. Verificação

```powershell
Get-AuthenticodeSignature .\AutomatRPA-Setup-x64.exe, .\AutomatRPA-Server-x64.msi, .\AutomatRPA-Runtime-x64.msi |
  Format-Table Status, SignerCertificate, Path
```

`Status` precisa ser `Valid` e o signatário, o certificado do projeto. O carimbo de tempo mantém a assinatura válida
depois de o certificado vencer.
