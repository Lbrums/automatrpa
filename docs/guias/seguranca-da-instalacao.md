# Segurança da instalação e guarda da recuperação

Situação: versão em pt-BR do [`installation-security.md`](../operations/installation-security.md) (RNF-017,
DEC-157). As regras de segurança por trás do instalador (RNF-010, RNF-018, ADR-006, ADR-012, ADR-013,
DEC-115). Os comandos estão em [instalacao.md](instalacao.md); a demonstração do M3 os executa em runners de CI
limpos com Windows Server 2022 e 2025. Uma instalação feita por uma pessoa de fora da equipe num servidor de
referência ainda está pendente.

## Sequência mínima de instalação

1. Use um Windows Server suportado e limpo e uma identidade de serviço dedicada para o core. Mantenha a
   identidade do serviço do agente fora de Administrators (RF-012). Separe as identidades de serviço das contas
   de logon em lote de cada slot.
2. Restrinja a escrita nos binários do produto a administradores. Restrinja os dados do core, o armazenamento
   TLS e o cofre à identidade do core e a SYSTEM. Restrinja o estado do agente à sua identidade de serviço e a
   SYSTEM. Aplique as ACLs das tentativas e os rótulos de integridade Low pelo módulo de isolamento Windows do
   produto, não por um acesso amplo de escrita herdado.
3. Configure o core uma vez pela CLI local elevada: nome da instalação, modo, primeiro administrador,
   certificado TLS e destino do arquivo de recuperação. Senhas e a frase secreta de recuperação entram por
   digitação oculta ou pela entrada padrão, nunca por argumentos, variáveis de ambiente ou uma transcrição.
   Mantenha o core rodando com a sua identidade final, para que o DPAPI de escopo de usuário proteja a chave
   TLS dessa identidade (DEC-102 provisória).
4. Verifique se o arquivo de recuperação cifrado foi recebido e tire-o do servidor pelo procedimento de guarda
   abaixo. Não prossiga com segredos enquanto a guarda da recuperação estiver incerta. Um arquivo de
   recuperação perdido não pode ser reconstruído a partir da chave pública de recuperação no cofre.
5. Registre cada agente com um código de registro de uso único emitido localmente pelo core. Transfira-o por um
   canal protegido; a impressão digital SHA-256 da chave embutida nele fixa o core (DEC-94). Nunca o publique
   em logs.
6. Provisione os direitos de logon em lote dos slots, os diretórios de tentativas e a regra de saída como
   administrador elevado. Use o canal local de troca de senhas do agente para o armazenamento DPAPI (DEC-97). O
   serviço continua sem privilégios. Verifique que remover ou desligar a regra de saída dos slots faz o agente
   recusar os despachos (DEC-96, DEC-98).
7. Selecione o interpretador Python gerenciado com `--python`; o agente o roda com `-I` (DEC-110 provisória).
   Não instale pacotes a partir de passos em execução.
8. Antes de declarar a instalação utilizável, rode as demonstrações de navegador, API e dados, verifique as
   permissões por ambiente, os registros de auditoria e os eventos em até cinco segundos, e depois reinicie os
   dois serviços. Verifique que o modo de manutenção responde HTTP 503 e não despacha nada.

## Endurecimento do servidor

Use TLS 1.2 ou mais recente, nomes DNS aprovados pela organização e um certificado em que os clientes confiem.
O certificado opcional autoassinado do setup é ECDSA P-256 com validade de 397 dias; organize a renovação
antes de ele vencer. Restrinja o acesso de entrada aos clientes da API e aos hosts de agentes necessários; o
canal dos agentes usa a porta 7443 por padrão. Não exponha remotamente o pipe de administração local. Mantenha
as versões do Windows, do .NET, do Python e dos navegadores do catálogo sob o processo de atualizações da
organização. Desligue o logon interativo e remoto desnecessário das identidades de serviço e de slot. Mantenha
a sincronização do relógio ativa. Mantenha segredos fora de despejos de memória e de pacotes de suporte, e
restrinja o acesso aos arquivos de diagnóstico. Logs e saídas dos passos são dados não confiáveis.

A proteção da chave TLS pelo DPAPI de escopo de usuário é uma escolha provisória, diferente do protetor CNG não
exportável do cofre (DEC-102, ADR-012). Um administrador do servidor pode assumir uma identidade de serviço
(T-14). Trocar essa identidade ou mover só a pasta de dados não é uma migração suportada da chave TLS. O host e
o setup usam `ICoreCertificateStore`, de modo que um futuro provedor CNG de máquina possa substituir o
armazenamento sem mudar quem o usa. O provedor CNG em si e uma migração testada continuam sendo trabalho
futuro; não afirme que essa migração existe.

## Guarda do arquivo de recuperação

O setup exporta a chave privada de recuperação uma única vez, como PKCS#8 cifrado: RSA-3072,
PBKDF2-HMAC-SHA256 com 600 000 iterações e uma frase secreta de pelo menos 16 caracteres, diferente da senha
do administrador (ADR-012). Guarde o arquivo cifrado fora do servidor, sob controle de acesso, com a frase
secreta guardada por outra pessoa ou em outro lugar. Registre o responsável, a identidade da instalação e a data
do backup sem registrar a frase secreta. Mantenha uma segunda cópia controlada fora do servidor, conforme a
política de recuperação da organização. Não deixe a única cópia no servidor do core, na sua pasta de dados, num
repositório, num artefato de CI ou num log.

Teste a recuperação num servidor limpo separado antes de depender dela na operação. Um teste unitário de ida e
volta do cofre não é evidência de uma instalação restaurada num Windows Server limpo. Os procedimentos de
backup, restauração e atualização estão em [backup-restauracao.md](backup-restauracao.md) e
[instalacao.md](instalacao.md). Se um arquivo de recuperação ou a sua frase secreta se perder, preserve a
instalação em funcionamento e escale para o responsável; não reinicialize o cofre nem refaça o setup como atalho
de recuperação.

## Limites de requisição e cotas de disco

DEC-147 (RF-010, RF-017, P-05, T-10). Os padrões protegem o core e os agentes. O valor 0 desliga um limite.

| Limite | Padrão | Onde é definido |
| --- | --- | --- |
| Logins por minuto e endereço (`POST /session`, `POST /tokens`) | 5 | core: `--login-requests-per-minute` |
| Requisições autenticadas por minuto e identidade | 120 | core: `--api-requests-per-minute` |
| Arquivos de uma execução na pasta de dados | 10 GiB | core: `--run-disk-quota-gib` |
| Diretório de uma tentativa | 4 GiB | agente: `--attempt-disk-quota-mib` |
| Pastas de trabalho de todas as tentativas do agente | 50 GiB | agente: `--disk-quota-gib` |
| Espaço livre que o agente mantém no seu volume | 2 GiB | agente: `--min-free-gib` |

- Uma requisição recusada recebe 429 `rate.limited` com `Retry-After`. A primeira recusa de cada endereço ou
  identidade em cada minuto é auditada como `rate.denied`. Uma reinicialização do core começa janelas novas.
- Uma tentativa acima da sua cota falha como `permanent`.
- Um agente acima da sua cota recusa cada despacho, e o core não lhe dá nenhum passo por 30 segundos. O passo
  espera na fila sem gastar uma tentativa.
