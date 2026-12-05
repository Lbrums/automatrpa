# Installing AutomatRPA with the setup program

Status: ADR-014 (proposed, DEC-163). The installers are built and every scenario of `installer/tests` runs on clean
Windows Server 2022 and 2025 GitHub-hosted runners by `.github/workflows/installer.yml`. Windows Server 2019 is
supported but has no automated run (DEC-87). Two machines in a network and a restart during the installation are
not covered by the runners (section 10). The manual installation with the CLI stays in
[installation.md](installation.md); security background in [installation-security.md](installation-security.md).

## 1. System requirements

| | |
| --- | --- |
| Windows | Windows Server 2019 (build 17763), 2022 or 2025, 64-bit, Desktop Experience or Server Core (Server Core: unattended installation only). Windows 10/11 x64 works for an evaluation. |
| Rights | A local administrator. The setup program asks for elevation once. |
| Disk | 1 GB for the programs; 2 GB free for the server's data, plus the size of the data for an upgrade (a copy is made first). |
| Memory and CPU | Reference server 16 vCPU and 32 GB for 200 flows and 20 concurrent runs (RNF-014); 2 vCPU and 4 GB for an evaluation. |
| Network | TCP 8443 (web console and API) and 7443 (runtimes) inbound on the server, both configurable; a runtime needs outbound access to the server's 7443 only. |
| Software | Nothing: the setup program carries the .NET Runtime 10 and the ASP.NET Core Runtime 10, and the runtime package carries a private Python 3.14. |
| Not supported | A domain controller for the runtime (its slot accounts would become domain accounts). |

## 2. Which file

All files are on the [releases page](https://github.com/Lbrums/automatrpa/releases/latest), with stable names:

| File | For |
| --- | --- |
| `AutomatRPA-Setup-x64.exe` | Most installations: the wizard, or unattended with `/quiet`. Everything is inside it; no download during the installation. |
| `AutomatRPA-Server-x64.msi` | Corporate deployment (GPO, Intune, Configuration Manager) of the server. Needs the .NET and ASP.NET Core Runtime 10 already installed. |
| `AutomatRPA-Runtime-x64.msi` | Corporate deployment of a runtime. Same prerequisite. |
| `AutomatRPA-Portable-x64.zip` | The same files without an installer, for the CLI's install commands ([installation.md](installation.md)). |
| `SHA256SUMS.txt`, `SHA256SUMS.txt.sig`, `SBOM.json` | Integrity and inventory (section 9). |

Check a download before running it: `Get-FileHash .\AutomatRPA-Setup-x64.exe -Algorithm SHA256` must print the
value of `SHA256SUMS.txt`, and, once the project has a code-signing certificate, `Get-AuthenticodeSignature` must say
`Valid`.

## 3. Installation types

- **Standalone**: the server (core service, web console, API, schedules, queues and the `automatrpa` command line)
  and a runtime (agent service with isolated slots and a private Python) on one computer. For a first installation,
  an evaluation or a small team.
- **Server**: only the server. Runtimes on other servers connect to it.
- **Runtime**: only the runtime, enrolled with an existing server through a one-time code.

Each type can be installed later on another server: a Standalone server takes more runtimes like a Server one.

## 4. Interactive installation

Run `AutomatRPA-Setup-x64.exe` and allow it to run as an administrator. The wizard, in English or Portuguese (the
language of Windows; the button at the top switches it), goes through:

1. **Welcome** and **License** (Apache-2.0; the third-party notices are one click away).
2. **Installation type** (section 3) and **Components**: the private Python can be replaced by an interpreter of
   the server; the .NET runtime line says whether it will be installed.
3. **Location**: the program folder (default `C:\Program Files\AutomatRPA`; each version goes to a subfolder only
   administrators can change), the server's data folder (default `C:\ProgramData\AutomatRpa\core`) and the
   runtime's state folder (default `C:\ProgramData\AutomatRpa\agent`).
4. **Settings**: the ports and the slots, then the initial setup of a new server (installation name, environments,
   first administrator and password, vault recovery passphrase and the new file for the recovery key, HTTPS
   certificate: self-signed for an evaluation or a `.pfx` of your authority) or the enrollment of a runtime (the
   server's address `https://<server>:7443` and the one-time code made on the server with
   `automatrpa agent enrollment-code --environment production`). "Only install now" leaves this for the CLI.
5. **System check**: Windows version, 64-bit, administrator, free space, free ports (with the program that holds a
   busy one), .NET, pending restart, domain controller, the server answering. Items in red must be fixed first.
6. **Summary**, then **Installation** with the progress of each package and of each configuration step.
7. **Finish**: the web console's address and **Open AutomatRPA**, the installation guide and the log.

Move the recovery key file off the server at once and keep its passphrase apart from it
([installation-security.md](installation-security.md)). With the self-signed certificate the browser asks to accept
it the first time.

## 5. Unattended and corporate installation

The setup program takes `/quiet` (no window) or `/passive` (progress only), `/norestart`, `/log <file>` and these
settings as `Name=value`:

| Setting | Default | |
| --- | --- | --- |
| `Mode` | `Standalone` | `Standalone`, `Server` or `Runtime` |
| `InstallFolder` | `C:\Program Files\AutomatRPA` | program folder |
| `DataDir` | `C:\ProgramData\AutomatRpa\core` | server data |
| `ApiPort`, `AgentPort` | `8443`, `7443` | server ports |
| `StateDir` | `C:\ProgramData\AutomatRpa\agent` | runtime state |
| `Slots` | `2` | automations at the same time (1 to 64) |
| `PythonExe` | private Python | an interpreter of the server instead |
| `DrainWait` | `30` | minutes an upgrade waits for the runtime's automations to finish |

```powershell
.\AutomatRPA-Setup-x64.exe /quiet /norestart /log C:\Windows\Temp\automatrpa-setup.log Mode=Server ApiPort=443
```

Exit codes: `0` done, `3010` done and Windows must restart, `1602` cancelled, `1618` another installation is
running, `1638` a newer version is installed, anything else failed and was rolled back (the log says why).

Secrets are never settings. After an unattended installation, run the initial setup and the enrollment with the CLI,
which reads the secrets without echo or from its standard input, in an elevated PowerShell (the CLI is on the PATH):

```powershell
automatrpa setup --name "<name>" --mode production --admin <user> --tls-pfx <certificate.pfx> --recovery-key-out <new file>
automatrpa agent enrollment-code --environment production          # on the server
automatrpa agent enroll --core https://<server>:7443 --name <name>  # on the runtime, the code on the standard input
```

The `.msi` packages take the same settings as properties (`INSTALLROOT`, `DATADIR`, `APIPORT`, `AGENTPORT`,
`STATEDIR`, `SLOTS`, `PYTHONEXE`, `DRAINWAIT`) with `msiexec /i AutomatRPA-Server-x64.msi /qn /l*v <log> APIPORT=443`.
Deploy the .NET Runtime 10 and the ASP.NET Core Runtime 10 (x64) first; the packages refuse to install without them.

## 6. Upgrade

Run the setup program of the new version (wizard or `/quiet`), or deploy the new `.msi`. Nothing needs to be
uninstalled first. The upgrade:

- keeps the folders, ports, run limit, slots and interpreter the services run with, and every flow, credential,
  setting, user, permission, run and the HTTPS certificate (enrolled runtimes keep their pin);
- drains the runtime first: it stops taking work and waits up to `DrainWait` minutes for the automations in
  progress (DEC-149);
- stops the core, copies its data folder to `C:\ProgramData\AutomatRpa\installer\core\data-before-upgrade`, points
  the service to the new version and waits for it to answer; the new core migrates the databases;
- on any failure, puts the copied data, the previous service and the firewall rule back and starts the previous
  version, then removes the new files (Windows Installer rollback); on success, deletes the copy and the previous
  version's folder.

The upgrade also takes over an installation made by hand with the 1.0 ZIP files and the CLI, keeping its data and
settings; the folder of those ZIP files is no longer used, and you delete it once the new version runs (the setup
program removes only what it installed). A version older than the installed one is refused (exit code `1638`): the databases only migrate forward.
For a planned upgrade, a backup first is still good practice (`automatrpa backup create`, [backup-restore.md](backup-restore.md)).

## 7. Repair and removal

From **Settings > Apps** (or Programs and Features), choose AutomatRPA and **Modify** to get **Repair** or
**Uninstall**, or run `AutomatRPA-Setup-x64.exe /repair /quiet` or `/uninstall /quiet`.

- **Repair** puts back missing or damaged program files and the services' registration; data is not touched.
- **Uninstall** removes the services, the firewall rules, the slot accounts and the program files. It **keeps** the
  data folder, the vault's key and the runtime's state, so installing again continues where it was. The .NET runtime
  stays (other programs may use it).

To delete everything after an uninstall, which cannot be undone and loses every credential without a backup and the
recovery key, in an elevated PowerShell:

```powershell
Remove-Item -Recurse -Force C:\ProgramData\AutomatRpa
# The vault's protector and the promotion key: CNG machine keys named after the data folder (installation-security.md).
```

## 8. Configuration after the installation

- Ports: the server's ports are the service's settings; change them with a reinstallation in the wizard or the
  unattended `ApiPort=`/`AgentPort=`. The firewall rule opens only these two ports, for the core's program only.
- More runtimes: install the Runtime type on other servers and enroll each one with its own code.
- A certificate from your authority: `automatrpa tls set-certificate --tls-pfx <file>` ([installation.md](installation.md)).
- Directory (LDAPS), mail, schedules and environments: the operation guide ([../guides/operation.md](../guides/operation.md)).

## 9. Integrity, signature and inventory

Each version publishes `SHA256SUMS.txt` with the SHA-256 of every file, signed by the project's release key
(`SHA256SUMS.txt.sig`, [release.md](release.md)), and `SBOM.json`, a CycloneDX SBOM of every component, the
installers' own included (WiX Toolset, .NET runtime installers, Python). The installers and the product's binaries are
Authenticode-signed once the project has a code-signing certificate ([code-signing.md](code-signing.md)); until then,
verify with the signed `SHA256SUMS.txt`.

## 10. Troubleshooting and recovery

| Symptom | Cause and fix |
| --- | --- |
| "Port 8443 is used by another program" | Another program listens on the port (the check names it). Stop it or choose another port. |
| Exit code `1618` | Another installation runs (often Windows Update). Wait and run again. |
| Exit code `1638` | A newer AutomatRPA is installed. Use its setup program. |
| Exit code `1603`, "the changes were rolled back" | A configuration step failed. The setup log (`%TEMP%\AutomatRPA_*.log`, or the `/log` file) and the package logs next to it name the step; common causes: a port taken while installing, an antivirus blocking the services, a data folder locked by another program. Nothing was left half-installed. |
| The programs are installed, but the initial setup failed | The wizard says which step. Run it again with the CLI as in section 5; the installation is otherwise complete. |
| The runtime does not take work | `automatrpa slot status` and `automatrpa admin status` on the server; the runtime reaches the server's 7443; the enrollment code was made for the right environment. |
| An upgrade was interrupted by a power loss | Run the setup program again: the journal in `C:\ProgramData\AutomatRpa\installer` makes the next run restore the copied data first. If the core does not start, restore the last backup ([backup-restore.md](backup-restore.md)). |
| The setup program does not start on Server Core | Server Core has no WPF: use `/quiet` or the `.msi` packages. |

Not covered by the automated tests (ADR-014): two servers in a network (the tests enroll the runtime through the
computer's own name over TCP) and a restart in the middle of an installation. They are on the plan of the Azure
validation (DEC-154).

## 11. Building the installers

On Windows with the .NET SDK of `installer/global.json`, from the release ZIPs of the same version:

```powershell
python eng/release.py build --out out\release --version 1.1.0
pwsh installer\build.ps1 -Version 1.1.0 -ReleaseDir out\release -OutDir out\installers
```

The installers are built with the WiX Toolset 7, whose binary release comes with its Open Source Maintenance Fee
EULA ([wixtoolset.org/osmf](https://wixtoolset.org/osmf/)). The project accepted it (ADR-014, DEC-163), and the build
declares that (`AcceptEula` in `installer/Directory.Build.props`). Whoever builds the installers from a fork accepts
the same EULA, and owes the WiX project its fee when they use it in revenue-generating work above US$10,000 a year.
It never binds the people who only run the installers, and the WiX files inside them stay under the MS-RL.

`build.ps1` downloads the prerequisites of `installer/prerequisites.json` once and refuses a file whose hash differs,
builds the setup interface, the two packages, the setup program and the portable ZIP, and signs them when a
certificate is configured ([code-signing.md](code-signing.md)). To update a prerequisite, change its version, URL and
hash in `installer/prerequisites.json` from the publisher's page (Microsoft's `releases.json`, python.org) in a pull
request. The tests: `pwsh installer\tests\Invoke-InstallerTest.ps1 -Scenario standalone -InstallersDir out\installers -Version 1.1.0`
on a disposable server, never on one in use. The release workflow ([release.md](release.md)) does all of this and
publishes only when every scenario passes.
