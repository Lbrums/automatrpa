namespace AutomatRpa.Setup
{
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Globalization;

    /// <summary>The setup's texts in English and Brazilian Portuguese (RNF-017, ADR-014). The interface binds to the
    /// indexer, so switching the language changes every text at once. English is the default outside Portuguese.</summary>
    public sealed class Texts : INotifyPropertyChanged
    {
        private static readonly Dictionary<string, string> English = new Dictionary<string, string>
        {
            ["AppTitle"] = "AutomatRPA Setup",
            ["OtherLanguage"] = "Português",
            ["Back"] = "Back",
            ["Next"] = "Next",
            ["Cancel"] = "Cancel",
            ["Close"] = "Close",
            ["Browse"] = "Browse…",
            ["Install"] = "Install",
            ["Upgrade"] = "Upgrade",
            ["StepWelcome"] = "Welcome",
            ["StepLicense"] = "License",
            ["StepMode"] = "Installation type",
            ["StepComponents"] = "Components",
            ["StepLocation"] = "Location",
            ["StepConfiguration"] = "Settings",
            ["StepChecks"] = "System check",
            ["StepSummary"] = "Summary",
            ["StepProgress"] = "Installation",
            ["StepFinish"] = "Finish",
            ["Version"] = "Version {0}",

            ["WelcomeTitle"] = "Welcome to AutomatRPA",
            ["WelcomeBody"] = "AutomatRPA is an open-source platform for enterprise process automation. Automations are written as code and run isolated, scheduled and monitored from a web console.\n\nThis program installs AutomatRPA on this computer: the Windows services, the web console, the runtime that runs the automations and everything they need. Nothing has to be compiled or configured by hand.",
            ["WelcomeUpgrade"] = "AutomatRPA {0} is installed on this computer. This program upgrades it to {1} and keeps the flows, credentials, settings, users and history.",
            ["WelcomeManual"] = "An AutomatRPA installation made by hand was found ({0}). This program takes it over and keeps its data.",
            ["WelcomeNewer"] = "A newer AutomatRPA ({0}) is installed on this computer. The databases only migrate forward, so this version cannot replace it.",

            ["LicenseTitle"] = "License agreement",
            ["LicenseIntro"] = "AutomatRPA is free software under the Apache License 2.0. It also contains third-party components under their own licenses.",
            ["LicenseAccept"] = "I accept the terms of the license",
            ["ThirdParty"] = "Third-party notices",

            ["ModeTitle"] = "How will this computer be used?",
            ["ModeStandalone"] = "Standalone",
            ["ModeStandaloneText"] = "Everything on this computer: the server, the web console and a runtime that runs the automations. For a first installation, an evaluation or a small team.",
            ["ModeServer"] = "Server",
            ["ModeServerText"] = "Management only: the web console, the API, the schedules and the queues. Runtimes on other servers connect to it.",
            ["ModeRuntime"] = "Runtime",
            ["ModeRuntimeText"] = "Only the runtime that runs automations, connected securely to an AutomatRPA server installed elsewhere.",
            ["Recommended"] = "Recommended",

            ["ComponentsTitle"] = "Components",
            ["ComponentsIntro"] = "The installation type decides the main components. Each one is installed with what it needs.",
            ["CompServer"] = "AutomatRPA Server",
            ["CompServerText"] = "Core service, web console, public API and the automatrpa command line.",
            ["CompRuntime"] = "AutomatRPA Runtime",
            ["CompRuntimeText"] = "Agent service that runs each automation in an isolated slot.",
            ["CompPython"] = "Python for the automations",
            ["CompPythonText"] = "A private Python interpreter for the steps. Clear it to use an interpreter already on this computer.",
            ["CompPythonPath"] = "Interpreter to use (python.exe)",
            ["CompDotnet"] = ".NET 10 runtime (Microsoft)",
            ["CompDotnetMissing"] = "Will be installed.",
            ["CompDotnetPresent"] = "Already installed ({0}).",
            ["ComingSoon"] = "Coming in a later version",

            ["LocationTitle"] = "Where to install",
            ["InstallFolder"] = "Program folder",
            ["InstallFolderHint"] = "Each version goes into a subfolder that only administrators can change.",
            ["DataFolder"] = "Data folder of the server",
            ["DataFolderHint"] = "Flows, credentials (encrypted), history and settings. Kept by upgrades and when AutomatRPA is removed. Empty: {0}",
            ["StateFolder"] = "State folder of the runtime",
            ["StateFolderHint"] = "The runtime's identity and its attempts. Empty: {0}",
            ["KeptSettings"] = "An installed version's folders and ports are kept by an upgrade.",

            ["ConfigTitle"] = "Settings",
            ["ConfigServer"] = "Server",
            ["InstallationName"] = "Installation name",
            ["InstallationMode"] = "Environments",
            ["ModeProduction"] = "Production",
            ["ModeDevelopment"] = "Development",
            ["ModeMixed"] = "Production and development",
            ["AdminUser"] = "Administrator user name",
            ["AdminPassword"] = "Administrator password (12 characters or more)",
            ["Confirm"] = "Confirm",
            ["Recovery"] = "Vault recovery",
            ["RecoveryText"] = "Credentials are kept in an encrypted vault. Its recovery key is written to a file protected by a passphrase: keep both apart and off this computer. With them, a backup can be restored on another server.",
            ["RecoveryPassphrase"] = "Recovery passphrase (16 characters or more)",
            ["RecoveryFile"] = "Recovery file (new)",
            ["Tls"] = "HTTPS certificate",
            ["TlsSelfSigned"] = "Create a self-signed certificate (evaluation)",
            ["TlsNames"] = "Names in the certificate (comma separated)",
            ["TlsPfx"] = "Use a certificate file (.pfx) from your certificate authority",
            ["PfxFile"] = "Certificate file",
            ["PfxPassword"] = "Password of the certificate file",
            ["Ports"] = "Ports",
            ["ApiPort"] = "Web console and API (HTTPS)",
            ["AgentPort"] = "Runtimes (mutual TLS)",
            ["ConfigRuntime"] = "Runtime",
            ["CoreUrl"] = "Address of the server",
            ["CoreUrlHint"] = "https://<server>:7443, the runtimes' port of the AutomatRPA server.",
            ["EnrollmentCode"] = "One-time enrollment code",
            ["EnrollmentCodeHint"] = "On the server: automatrpa agent enrollment-code --environment production",
            ["AgentName"] = "Name of this runtime",
            ["Slots"] = "Automations at the same time (slots)",
            ["Environment"] = "Environment of the local runtime",
            ["ConfigureLater"] = "Only install now; I will configure with the automatrpa command line",
            ["AlreadyConfigured"] = "This installation is already configured: its settings and data are kept.",

            ["ErrName"] = "Give the installation a name of up to 100 characters.",
            ["ErrAdmin"] = "Give the administrator a user name.",
            ["ErrPassword"] = "The administrator password needs 12 characters or more.",
            ["ErrPasswordMatch"] = "The two administrator passwords differ.",
            ["ErrPassphrase"] = "The recovery passphrase needs 16 characters or more.",
            ["ErrPassphraseMatch"] = "The two recovery passphrases differ.",
            ["ErrRecoveryFile"] = "Choose a new file, in an existing folder, for the recovery key.",
            ["ErrTlsNames"] = "Give at least one name for the certificate.",
            ["ErrPfx"] = "Choose the certificate file.",
            ["ErrPort"] = "A port is a number from 1 to 65535.",
            ["ErrPortsSame"] = "The two ports must differ.",
            ["ErrCoreUrl"] = "The address is https://<server>:<port>.",
            ["ErrCode"] = "Paste the one-time enrollment code.",
            ["ErrAgentName"] = "Give this runtime a name.",
            ["ErrSlots"] = "Slots: a number from 1 to 64.",
            ["ErrPython"] = "Choose the python.exe the automations will use.",
            ["ErrFolder"] = "Choose a full folder path, without a trailing backslash.",

            ["ChecksTitle"] = "Checking this computer",
            ["ChecksRunning"] = "Checking…",
            ["ChecksOk"] = "Everything is ready.",
            ["ChecksWarnings"] = "Ready, with the warnings below.",
            ["ChecksErrors"] = "Fix the items marked in red, then check again.",
            ["Recheck"] = "Check again",
            ["ChkOs"] = "{0} (build {1})",
            ["ChkOsOld"] = "Windows build {0}: AutomatRPA needs Windows Server 2019 (build 17763) or later.",
            ["ChkOsClient"] = "{0}: fine for an evaluation; production runs on Windows Server 2019, 2022 or 2025.",
            ["Chk64"] = "AutomatRPA needs 64-bit Windows.",
            ["ChkAdmin"] = "Running as administrator",
            ["ChkNoAdmin"] = "Administrator rights are needed: run the setup as an administrator.",
            ["ChkDisk"] = "{0} free on {1}",
            ["ChkDiskLow"] = "Only {0} free on {1}; at least {2} is needed.",
            ["ChkPortFree"] = "Port {0} is free",
            ["ChkPortBusy"] = "Port {0} is used by another program ({1}). Choose another port or stop that program.",
            ["ChkPortOurs"] = "Port {0} belongs to the installed AutomatRPA",
            ["ChkDotnet"] = ".NET 10 runtime {0} is installed",
            ["ChkDotnetMissing"] = "The .NET 10 runtime will be installed (included in this setup, no download).",
            ["ChkReboot"] = "Windows has a restart pending: restart first, or the setup may need one at the end.",
            ["ChkNoReboot"] = "No restart pending",
            ["ChkDc"] = "This server is a domain controller: the runtime's slot accounts would become domain accounts. Install the runtime on a member server.",
            ["ChkCoreReachable"] = "The server {0} answers",
            ["ChkCoreUnreachable"] = "The server {0} does not answer: check the address, the firewall and that AutomatRPA Server is running there.",
            ["ChkUpgrade"] = "Upgrade from {0}: the server's data is copied first, and a failure puts everything back as it was.",
            ["ChkManual"] = "Takes over the installation made by hand ({0}) and keeps its data.",
            ["ChkPython"] = "Interpreter {0} found",
            ["ChkPythonMissing"] = "Interpreter {0} not found.",
            ["ChkServerCore"] = "Server Core has no graphical interface for this setup: use AutomatRPA-Setup-x64.exe /quiet or the .msi packages.",

            ["SummaryTitle"] = "Ready to install",
            ["SummaryMode"] = "Installation type",
            ["SummaryComponents"] = "Components",
            ["SummaryFolder"] = "Program folder",
            ["SummaryData"] = "Data",
            ["SummaryPorts"] = "Ports",
            ["SummarySetup"] = "After the installation",
            ["SummarySetupServer"] = "Initial setup of \"{0}\" with the administrator {1}",
            ["SummaryEnrollLocal"] = "Enroll the local runtime in the {0} environment",
            ["SummaryEnroll"] = "Enroll this runtime with {0}",
            ["SummaryLater"] = "Nothing: configuration with the command line",
            ["SummaryLog"] = "Installation log",
            ["SummaryUpgradeNote"] = "AutomatRPA {0} will be upgraded. Its services stop for a moment; the runtime finishes the automations in progress first.",

            ["ProgressTitle"] = "Installing AutomatRPA",
            ["UpgradingTitle"] = "Upgrading AutomatRPA",
            ["RemovingTitle"] = "Removing AutomatRPA",
            ["RepairingTitle"] = "Repairing AutomatRPA",
            ["Preparing"] = "Preparing…",
            ["Configuring"] = "Configuring AutomatRPA",
            ["PostWaitCore"] = "Waiting for the server",
            ["PostWaitRuntime"] = "Waiting for the runtime",
            ["PostSetup"] = "Initial setup of the server",
            ["PostCode"] = "Enrollment code of the local runtime",
            ["PostEnroll"] = "Enrollment of the runtime",
            ["PostHealth"] = "Checking the web console",

            ["SuccessTitle"] = "AutomatRPA is ready",
            ["SuccessServer"] = "The web console is at {0}. Sign in as {1}.",
            ["SuccessUpgrade"] = "AutomatRPA was upgraded to {0}. The data and settings were kept.",
            ["SuccessRuntime"] = "The runtime is enrolled as {0} and takes work from the server.",
            ["SuccessLaterServer"] = "Next, on this server, in an elevated terminal: automatrpa setup … (see the installation guide).",
            ["SuccessLaterRuntime"] = "Next: automatrpa agent enroll --core https://<server>:7443 --name <name>, with the one-time code on the standard input.",
            ["RecoveryReminder"] = "Move the recovery file {0} off this computer now, and keep the passphrase apart from it.",
            ["SelfSignedNote"] = "The certificate is self-signed: the browser asks you to accept it the first time.",
            ["OpenConsole"] = "Open AutomatRPA",
            ["OpenGuide"] = "Installation guide",
            ["OpenLog"] = "Open the log",
            ["FailureTitle"] = "The installation did not complete",
            ["FailureBody"] = "The changes were rolled back: AutomatRPA is as it was before.",
            ["PostFailure"] = "The programs are installed, but the configuration stopped at \"{0}\": {1}\nRun that step again with the automatrpa command line, as the installation guide shows.",
            ["CancelledTitle"] = "Installation cancelled",
            ["RestartNeeded"] = "Windows needs a restart to finish.",
            ["Restart"] = "Restart now",
            ["RemovedTitle"] = "AutomatRPA was removed",
            ["RemovedBody"] = "The data folders and the vault key were kept on this computer. Install AutomatRPA again to use them, or delete them as the uninstall guide shows.",
            ["RepairedTitle"] = "AutomatRPA was repaired",

            ["MaintTitle"] = "AutomatRPA {0} is installed",
            ["MaintBody"] = "Choose what to do.",
            ["Repair"] = "Repair",
            ["RepairText"] = "Puts back missing or damaged files and the services' settings. The data is not touched.",
            ["Uninstall"] = "Uninstall",
            ["UninstallText"] = "Removes the programs and the services. The data and the vault key stay on this computer unless you delete them.",

            ["Err1602"] = "The installation was cancelled.",
            ["Err1603"] = "A step of the installation failed. The log names it; common causes: a port in use, an antivirus blocking the services, or a data folder another program locked.",
            ["Err1618"] = "Another installation is running. Wait for it to finish, then try again.",
            ["Err1638"] = "Another version of this AutomatRPA package is installed. Remove it, or use the matching setup.",
            ["Err1925"] = "Administrator rights are needed. Run the setup as an administrator.",
            ["Err112"] = "The disk is full. Free some space and try again.",
            ["ErrGeneric"] = "Error {0}. The log has the details.",
            ["LogLocation"] = "Log: {0}",
        };

        private static readonly Dictionary<string, string> Portuguese = new Dictionary<string, string>
        {
            ["AppTitle"] = "Instalação do AutomatRPA",
            ["OtherLanguage"] = "English",
            ["Back"] = "Voltar",
            ["Next"] = "Avançar",
            ["Cancel"] = "Cancelar",
            ["Close"] = "Fechar",
            ["Browse"] = "Procurar…",
            ["Install"] = "Instalar",
            ["Upgrade"] = "Atualizar",
            ["StepWelcome"] = "Boas-vindas",
            ["StepLicense"] = "Licença",
            ["StepMode"] = "Tipo de instalação",
            ["StepComponents"] = "Componentes",
            ["StepLocation"] = "Local",
            ["StepConfiguration"] = "Configurações",
            ["StepChecks"] = "Verificação",
            ["StepSummary"] = "Resumo",
            ["StepProgress"] = "Instalação",
            ["StepFinish"] = "Conclusão",
            ["Version"] = "Versão {0}",

            ["WelcomeTitle"] = "Boas-vindas ao AutomatRPA",
            ["WelcomeBody"] = "O AutomatRPA é uma plataforma open-source de automação corporativa de processos. As automações são escritas como código e executadas isoladas, agendadas e monitoradas por um console web.\n\nEste programa instala o AutomatRPA neste computador: os serviços do Windows, o console web, o runtime que executa as automações e tudo de que eles precisam. Nada precisa ser compilado nem configurado à mão.",
            ["WelcomeUpgrade"] = "O AutomatRPA {0} está instalado neste computador. Este programa o atualiza para a {1} e mantém os fluxos, as credenciais, as configurações, os usuários e o histórico.",
            ["WelcomeManual"] = "Foi encontrada uma instalação do AutomatRPA feita à mão ({0}). Este programa assume essa instalação e mantém os dados dela.",
            ["WelcomeNewer"] = "Uma versão mais nova do AutomatRPA ({0}) está instalada neste computador. Os bancos de dados só migram para a frente, então esta versão não pode substituí-la.",

            ["LicenseTitle"] = "Contrato de licença",
            ["LicenseIntro"] = "O AutomatRPA é software livre sob a Licença Apache 2.0. Ele também contém componentes de terceiros, com as licenças deles.",
            ["LicenseAccept"] = "Aceito os termos da licença",
            ["ThirdParty"] = "Avisos de terceiros",

            ["ModeTitle"] = "Como este computador será usado?",
            ["ModeStandalone"] = "Completa (Standalone)",
            ["ModeStandaloneText"] = "Tudo neste computador: o servidor, o console web e um runtime que executa as automações. Para uma primeira instalação, uma avaliação ou uma equipe pequena.",
            ["ModeServer"] = "Servidor",
            ["ModeServerText"] = "Só o gerenciamento: o console web, a API, os agendamentos e as filas. Runtimes em outros servidores se conectam a ele.",
            ["ModeRuntime"] = "Runtime",
            ["ModeRuntimeText"] = "Só o runtime que executa as automações, conectado com segurança a um servidor AutomatRPA instalado em outro lugar.",
            ["Recommended"] = "Recomendado",

            ["ComponentsTitle"] = "Componentes",
            ["ComponentsIntro"] = "O tipo de instalação define os componentes principais. Cada um é instalado com o que precisa.",
            ["CompServer"] = "AutomatRPA Server",
            ["CompServerText"] = "Serviço do core, console web, API pública e a linha de comando automatrpa.",
            ["CompRuntime"] = "AutomatRPA Runtime",
            ["CompRuntimeText"] = "Serviço do agente, que executa cada automação numa vaga isolada.",
            ["CompPython"] = "Python para as automações",
            ["CompPythonText"] = "Um interpretador Python próprio para as etapas. Desmarque para usar um interpretador que já está neste computador.",
            ["CompPythonPath"] = "Interpretador a usar (python.exe)",
            ["CompDotnet"] = "Runtime do .NET 10 (Microsoft)",
            ["CompDotnetMissing"] = "Será instalado.",
            ["CompDotnetPresent"] = "Já instalado ({0}).",
            ["ComingSoon"] = "Em uma versão futura",

            ["LocationTitle"] = "Onde instalar",
            ["InstallFolder"] = "Pasta dos programas",
            ["InstallFolderHint"] = "Cada versão fica numa subpasta que só administradores podem alterar.",
            ["DataFolder"] = "Pasta de dados do servidor",
            ["DataFolderHint"] = "Fluxos, credenciais (criptografadas), histórico e configurações. Mantida nas atualizações e quando o AutomatRPA é removido. Vazia: {0}",
            ["StateFolder"] = "Pasta de estado do runtime",
            ["StateFolderHint"] = "A identidade do runtime e as tentativas. Vazia: {0}",
            ["KeptSettings"] = "As pastas e as portas de uma versão instalada são mantidas na atualização.",

            ["ConfigTitle"] = "Configurações",
            ["ConfigServer"] = "Servidor",
            ["InstallationName"] = "Nome da instalação",
            ["InstallationMode"] = "Ambientes",
            ["ModeProduction"] = "Produção",
            ["ModeDevelopment"] = "Desenvolvimento",
            ["ModeMixed"] = "Produção e desenvolvimento",
            ["AdminUser"] = "Nome de usuário do administrador",
            ["AdminPassword"] = "Senha do administrador (12 caracteres ou mais)",
            ["Confirm"] = "Confirmar",
            ["Recovery"] = "Recuperação do cofre",
            ["RecoveryText"] = "As credenciais ficam num cofre criptografado. A chave de recuperação dele é gravada num arquivo protegido por uma frase-senha: guarde os dois separados e fora deste computador. Com eles, um backup pode ser restaurado em outro servidor.",
            ["RecoveryPassphrase"] = "Frase-senha de recuperação (16 caracteres ou mais)",
            ["RecoveryFile"] = "Arquivo de recuperação (novo)",
            ["Tls"] = "Certificado HTTPS",
            ["TlsSelfSigned"] = "Criar um certificado autoassinado (avaliação)",
            ["TlsNames"] = "Nomes no certificado (separados por vírgula)",
            ["TlsPfx"] = "Usar um arquivo de certificado (.pfx) da sua autoridade certificadora",
            ["PfxFile"] = "Arquivo do certificado",
            ["PfxPassword"] = "Senha do arquivo do certificado",
            ["Ports"] = "Portas",
            ["ApiPort"] = "Console web e API (HTTPS)",
            ["AgentPort"] = "Runtimes (TLS mútuo)",
            ["ConfigRuntime"] = "Runtime",
            ["CoreUrl"] = "Endereço do servidor",
            ["CoreUrlHint"] = "https://<servidor>:7443, a porta dos runtimes do servidor AutomatRPA.",
            ["EnrollmentCode"] = "Código de cadastro de uso único",
            ["EnrollmentCodeHint"] = "No servidor: automatrpa agent enrollment-code --environment production",
            ["AgentName"] = "Nome deste runtime",
            ["Slots"] = "Automações ao mesmo tempo (vagas)",
            ["Environment"] = "Ambiente do runtime local",
            ["ConfigureLater"] = "Só instalar agora; vou configurar com a linha de comando automatrpa",
            ["AlreadyConfigured"] = "Esta instalação já está configurada: as configurações e os dados dela são mantidos.",

            ["ErrName"] = "Dê à instalação um nome de até 100 caracteres.",
            ["ErrAdmin"] = "Dê um nome de usuário ao administrador.",
            ["ErrPassword"] = "A senha do administrador precisa de 12 caracteres ou mais.",
            ["ErrPasswordMatch"] = "As duas senhas do administrador são diferentes.",
            ["ErrPassphrase"] = "A frase-senha de recuperação precisa de 16 caracteres ou mais.",
            ["ErrPassphraseMatch"] = "As duas frases-senha de recuperação são diferentes.",
            ["ErrRecoveryFile"] = "Escolha um arquivo novo, numa pasta existente, para a chave de recuperação.",
            ["ErrTlsNames"] = "Informe ao menos um nome para o certificado.",
            ["ErrPfx"] = "Escolha o arquivo do certificado.",
            ["ErrPort"] = "Uma porta é um número de 1 a 65535.",
            ["ErrPortsSame"] = "As duas portas precisam ser diferentes.",
            ["ErrCoreUrl"] = "O endereço é https://<servidor>:<porta>.",
            ["ErrCode"] = "Cole o código de cadastro de uso único.",
            ["ErrAgentName"] = "Dê um nome a este runtime.",
            ["ErrSlots"] = "Vagas: um número de 1 a 64.",
            ["ErrPython"] = "Escolha o python.exe que as automações vão usar.",
            ["ErrFolder"] = "Escolha o caminho completo de uma pasta, sem barra invertida no fim.",

            ["ChecksTitle"] = "Verificando este computador",
            ["ChecksRunning"] = "Verificando…",
            ["ChecksOk"] = "Tudo pronto.",
            ["ChecksWarnings"] = "Pronto, com os avisos abaixo.",
            ["ChecksErrors"] = "Corrija os itens em vermelho e verifique de novo.",
            ["Recheck"] = "Verificar de novo",
            ["ChkOs"] = "{0} (build {1})",
            ["ChkOsOld"] = "Windows build {0}: o AutomatRPA precisa do Windows Server 2019 (build 17763) ou mais novo.",
            ["ChkOsClient"] = "{0}: serve para avaliação; a produção roda no Windows Server 2019, 2022 ou 2025.",
            ["Chk64"] = "O AutomatRPA precisa do Windows de 64 bits.",
            ["ChkAdmin"] = "Executando como administrador",
            ["ChkNoAdmin"] = "São necessários direitos de administrador: execute a instalação como administrador.",
            ["ChkDisk"] = "{0} livres em {1}",
            ["ChkDiskLow"] = "Só {0} livres em {1}; são necessários ao menos {2}.",
            ["ChkPortFree"] = "A porta {0} está livre",
            ["ChkPortBusy"] = "A porta {0} está em uso por outro programa ({1}). Escolha outra porta ou pare esse programa.",
            ["ChkPortOurs"] = "A porta {0} é do AutomatRPA instalado",
            ["ChkDotnet"] = "Runtime do .NET 10 {0} instalado",
            ["ChkDotnetMissing"] = "O runtime do .NET 10 será instalado (incluído nesta instalação, sem download).",
            ["ChkReboot"] = "O Windows tem uma reinicialização pendente: reinicie antes, ou a instalação pode pedir uma no fim.",
            ["ChkNoReboot"] = "Nenhuma reinicialização pendente",
            ["ChkDc"] = "Este servidor é um controlador de domínio: as contas de vaga do runtime virariam contas do domínio. Instale o runtime num servidor membro.",
            ["ChkCoreReachable"] = "O servidor {0} responde",
            ["ChkCoreUnreachable"] = "O servidor {0} não responde: confira o endereço, o firewall e se o AutomatRPA Server está rodando lá.",
            ["ChkUpgrade"] = "Atualização da {0}: os dados do servidor são copiados antes, e uma falha deixa tudo como estava.",
            ["ChkManual"] = "Assume a instalação feita à mão ({0}) e mantém os dados dela.",
            ["ChkPython"] = "Interpretador {0} encontrado",
            ["ChkPythonMissing"] = "Interpretador {0} não encontrado.",
            ["ChkServerCore"] = "O Server Core não tem interface gráfica para esta instalação: use AutomatRPA-Setup-x64.exe /quiet ou os pacotes .msi.",

            ["SummaryTitle"] = "Pronto para instalar",
            ["SummaryMode"] = "Tipo de instalação",
            ["SummaryComponents"] = "Componentes",
            ["SummaryFolder"] = "Pasta dos programas",
            ["SummaryData"] = "Dados",
            ["SummaryPorts"] = "Portas",
            ["SummarySetup"] = "Depois da instalação",
            ["SummarySetupServer"] = "Configuração inicial de \"{0}\" com o administrador {1}",
            ["SummaryEnrollLocal"] = "Cadastrar o runtime local no ambiente {0}",
            ["SummaryEnroll"] = "Cadastrar este runtime em {0}",
            ["SummaryLater"] = "Nada: configuração pela linha de comando",
            ["SummaryLog"] = "Log da instalação",
            ["SummaryUpgradeNote"] = "O AutomatRPA {0} será atualizado. Os serviços param por um instante; o runtime termina antes as automações em andamento.",

            ["ProgressTitle"] = "Instalando o AutomatRPA",
            ["UpgradingTitle"] = "Atualizando o AutomatRPA",
            ["RemovingTitle"] = "Removendo o AutomatRPA",
            ["RepairingTitle"] = "Reparando o AutomatRPA",
            ["Preparing"] = "Preparando…",
            ["Configuring"] = "Configurando o AutomatRPA",
            ["PostWaitCore"] = "Aguardando o servidor",
            ["PostWaitRuntime"] = "Aguardando o runtime",
            ["PostSetup"] = "Configuração inicial do servidor",
            ["PostCode"] = "Código de cadastro do runtime local",
            ["PostEnroll"] = "Cadastro do runtime",
            ["PostHealth"] = "Verificando o console web",

            ["SuccessTitle"] = "O AutomatRPA está pronto",
            ["SuccessServer"] = "O console web está em {0}. Entre como {1}.",
            ["SuccessUpgrade"] = "O AutomatRPA foi atualizado para a {0}. Os dados e as configurações foram mantidos.",
            ["SuccessRuntime"] = "O runtime está cadastrado como {0} e recebe trabalho do servidor.",
            ["SuccessLaterServer"] = "A seguir, neste servidor, num terminal elevado: automatrpa setup … (veja o guia de instalação).",
            ["SuccessLaterRuntime"] = "A seguir: automatrpa agent enroll --core https://<servidor>:7443 --name <nome>, com o código de uso único na entrada padrão.",
            ["RecoveryReminder"] = "Tire agora o arquivo de recuperação {0} deste computador e guarde a frase-senha separada dele.",
            ["SelfSignedNote"] = "O certificado é autoassinado: o navegador pede para aceitá-lo na primeira vez.",
            ["OpenConsole"] = "Abrir o AutomatRPA",
            ["OpenGuide"] = "Guia de instalação",
            ["OpenLog"] = "Abrir o log",
            ["FailureTitle"] = "A instalação não foi concluída",
            ["FailureBody"] = "As mudanças foram desfeitas: o AutomatRPA está como estava antes.",
            ["PostFailure"] = "Os programas estão instalados, mas a configuração parou em \"{0}\": {1}\nExecute essa etapa de novo pela linha de comando automatrpa, como mostra o guia de instalação.",
            ["CancelledTitle"] = "Instalação cancelada",
            ["RestartNeeded"] = "O Windows precisa reiniciar para concluir.",
            ["Restart"] = "Reiniciar agora",
            ["RemovedTitle"] = "O AutomatRPA foi removido",
            ["RemovedBody"] = "As pastas de dados e a chave do cofre continuam neste computador. Instale o AutomatRPA de novo para usá-las, ou apague-as como mostra o guia de desinstalação.",
            ["RepairedTitle"] = "O AutomatRPA foi reparado",

            ["MaintTitle"] = "O AutomatRPA {0} está instalado",
            ["MaintBody"] = "Escolha o que fazer.",
            ["Repair"] = "Reparar",
            ["RepairText"] = "Repõe arquivos ausentes ou danificados e as configurações dos serviços. Os dados não são tocados.",
            ["Uninstall"] = "Desinstalar",
            ["UninstallText"] = "Remove os programas e os serviços. Os dados e a chave do cofre ficam neste computador, a menos que você os apague.",

            ["Err1602"] = "A instalação foi cancelada.",
            ["Err1603"] = "Uma etapa da instalação falhou. O log diz qual; causas comuns: uma porta em uso, um antivírus bloqueando os serviços ou uma pasta de dados travada por outro programa.",
            ["Err1618"] = "Outra instalação está em andamento. Aguarde o fim dela e tente de novo.",
            ["Err1638"] = "Outra versão deste pacote do AutomatRPA está instalada. Remova-a ou use a instalação correspondente.",
            ["Err1925"] = "São necessários direitos de administrador. Execute a instalação como administrador.",
            ["Err112"] = "O disco está cheio. Libere espaço e tente de novo.",
            ["ErrGeneric"] = "Erro {0}. O log tem os detalhes.",
            ["LogLocation"] = "Log: {0}",
        };

        private Dictionary<string, string> current;

        private Texts(bool portuguese)
        {
            this.current = portuguese ? Portuguese : English;
        }

        /// <summary>Raised when the language changes.</summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The texts of this process, in the language of the user's interface.</summary>
        public static Texts Current { get; } = new Texts(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pt");

        /// <summary>Whether the texts are in Portuguese.</summary>
        public bool IsPortuguese => ReferenceEquals(this.current, Portuguese);

        /// <summary>The text of <paramref name="key"/>; the key itself when it has none, which the tests catch.</summary>
        public string this[string key] => this.current.TryGetValue(key, out var text) ? text : key;

        /// <summary>The keys of the two languages that are missing from the other.</summary>
        public static IEnumerable<string> Unpaired()
        {
            foreach (var key in English.Keys)
            {
                if (!Portuguese.ContainsKey(key))
                {
                    yield return "pt-BR: " + key;
                }
            }

            foreach (var key in Portuguese.Keys)
            {
                if (!English.ContainsKey(key))
                {
                    yield return "en: " + key;
                }
            }
        }

        /// <summary>The text of <paramref name="key"/> with its arguments.</summary>
        public string Format(string key, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, this[key], arguments);

        /// <summary>Switches between English and Portuguese.</summary>
        public void Toggle()
        {
            this.current = this.IsPortuguese ? English : Portuguese;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.IsPortuguese)));
        }

        /// <summary>A size in bytes as text.</summary>
        public static string Size(long bytes) =>
            bytes >= 1L << 30 ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / (double)(1L << 30))
                : string.Format(CultureInfo.CurrentCulture, "{0:0} MB", bytes / (double)(1L << 20));
    }
}
