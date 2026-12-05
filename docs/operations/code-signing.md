# Code signing of the installers

Status: ADR-014 and DEC-165 (proposed). The signing step of `installer/build.ps1` runs in CI with a throwaway
self-signed certificate (the `signature` scenario of `.github/workflows/installer.yml`); no publicly trusted
certificate is configured yet, so the published installers are not Authenticode-signed until the maintainer adds one.
The release stays verifiable through the signed `SHA256SUMS.txt` ([release.md](release.md)).

## 1. What is signed

With a certificate, `installer/build.ps1` signs with `signtool` (SHA-256 digest, RFC 3161 timestamp):

- the product's own binaries inside the packages (`AutomatRpa*.dll`, `AutomatRpa*.exe`, `automatrpa.exe`); the .NET
  runtime installers and Python come signed by their publishers and are not signed again;
- the setup interface `AutomatRpa.Setup.exe`;
- `AutomatRPA-Server-x64.msi` and `AutomatRPA-Runtime-x64.msi`, before they go into the bundle;
- the Burn engine of `AutomatRPA-Setup-x64.exe` (`wix burn detach`, sign, `wix burn reattach`), then the bundle.

Without a certificate the script prints a warning and signs nothing. A self-signed certificate is never used for a
release: `-TestCertificate` exists only for the installation tests, which trust it on their own runner.

## 2. Getting a certificate

Windows SmartScreen and enterprise policies trust a code-signing certificate from a public certificate authority
(OV or EV). Since 2023 the private key of such a certificate must stay on a hardware token, an HSM or a cloud HSM;
a key in a plain `.pfx` file is no longer issued. Choices that fit this project's release workflow:

- a certificate whose key is in Azure Key Vault Premium (HSM-backed, the same vault family as the release key,
  DEC-153), used through a signing tool that talks to Key Vault;
- a managed signing service (for example Azure Artifact Signing, formerly Trusted Signing), which issues short-lived
  certificates to a verified organization;
- a hardware token on a maintainer's machine, signing the files of the release by hand before publishing.

Each has a yearly cost; choosing and buying it is the maintainer's act (DEC-165). The current script supports a
certificate in the Windows certificate store of the build machine (`ARP_SIGN_THUMBPRINT`) and, in the release workflow,
a PFX in repository secrets for a certificate authority that still allows it. A Key Vault or managed-service signer is
a change of `Invoke-Sign` in `build.ps1` and of the release workflow, in its own pull request.

## 3. Configuration

- Locally: import the certificate into `Cert:\CurrentUser\My`, then
  `pwsh installer\build.ps1 ... -CertificateThumbprint <thumbprint>` (or `$env:ARP_SIGN_THUMBPRINT`). The timestamp
  server is `http://timestamp.digicert.com` unless `-TimestampUrl` or `ARP_SIGN_TIMESTAMP_URL` names another RFC 3161
  server of your certificate authority.
- In the release workflow: the repository secrets `ARP_SIGN_PFX_BASE64` (the PFX in base64) and
  `ARP_SIGN_PFX_PASSWORD`. The job imports the PFX into the runner's user store, deletes the file and signs; the
  `signature` scenario then checks every signature on Windows Server 2022 and 2025. Secrets never appear in the log.

## 4. Verifying

```powershell
Get-AuthenticodeSignature .\AutomatRPA-Setup-x64.exe, .\AutomatRPA-Server-x64.msi, .\AutomatRPA-Runtime-x64.msi |
  Format-Table Status, SignerCertificate, Path
```

`Status` must be `Valid` and the signer the project's certificate. The timestamp keeps the signature valid after the
certificate expires.
