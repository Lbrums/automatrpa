# Backup e restauração

Situação: versão em pt-BR do [`backup-restore.md`](../operations/backup-restore.md) (RNF-017, DEC-157). M8,
DEC-145 e DEC-159. Estes comandos rodam nos testes em Linux (`tests/AutomatRpa.Hosts.Tests/BackupRestoreTests.cs`,
CA-018.4), que os runners Windows pulam; a execução no Windows Server está descrita em
[`windows-validation.md`](../quality/windows-validation.md). Requisitos: RF-018, RNF-015 e CA-018.4, sob a
ADR-012 (decisão 6) e a ADR-013 (regra 7).

Todo comando roda num PowerShell **elevado** no servidor do core. A frase secreta de recuperação nunca é um
argumento: a CLI a pede sem eco, ou a lê da entrada padrão.

## 1. O que um backup contém

`automatrpa backup create` pede ao core em funcionamento um único arquivo ZIP. O core pode estar operando ou em
modo de manutenção. O ZIP contém estes itens, nesta ordem:

- `platform.db`, copiado primeiro com o backup online do SQLite. Tudo o que ele referencia já existe nos
  armazenamentos copiados depois dele (Modelo de dados, seção 8.3).
- `vault.db`. Os seus valores continuam cifrados (ADR-012).
- `runs/`: o armazenamento de cada execução, o seu `run.db` também pelo backup online, e os seus arquivos.
- `blobs/`: os arquivos dos tipos de passo e os pacotes do catálogo.
- `manifest.json`: cada arquivo com o seu tamanho e SHA-256, a versão do schema, a instalação e a cópia de
  recuperação da chave mestra ativa do cofre.
- `manifest.seal`: um HMAC-SHA256 do manifesto. A sua chave é derivada da chave mestra, de modo que um arquivo
  ou manifesto alterado é recusado antes de qualquer coisa ser restaurada.

Um backup **não** contém estes itens, porque eles pertencem ao servidor:

- o certificado TLS (`tls/`);
- a chave protetora do cofre e a chave de assinatura de promoção, que são chaves de máquina não exportáveis;
- os logs e as pastas de trabalho `uploads/` e `restore/`.

O backup é um comando exclusivo, então nenhuma troca de chave mestra acontece enquanto ele roda. Ele ocupa duas
vezes o espaço em disco dos itens da pasta de dados enquanto roda: uma cópia de trabalho na pasta de dados e o
arquivo que a CLI escreve.

```powershell
automatrpa backup create --out D:\backups\automatrpa-2026-11-29.zip
```

O arquivo precisa ser novo. A CLI confere os bytes recebidos com o tamanho e o SHA-256 que o core informa, e
apaga o arquivo se eles divergirem.

**Proteja o arquivo.** Ele contém os dados das execuções e os registros da instalação como estão. Somente os
valores do cofre são cifrados. Guarde-o num armazenamento protegido, longe do arquivo da chave de recuperação e
da sua frase secreta ([guarda](seguranca-da-instalacao.md), seção "Guarda do arquivo de recuperação"). Sem os
dois, o backup não serve para nada.

## 2. Restauração

Uma restauração só roda com o core em modo de manutenção (ADR-013, regra 7), e ela leva duas inicializações.

1. Ponha o core em modo de manutenção: `automatrpa maintenance on` reinicia o serviço do core com
   `--maintenance` (DEC-159). A CLI só fala com o processo do próprio serviço (ADR-013, regra 5), então um core
   iniciado à mão não recebe a restauração no Windows.
2. Restaure o arquivo. Num servidor que já tem uma instalação configurada, acrescente `--replace`; sem ele, nada
   substitui uma instalação.

   ```powershell
   automatrpa backup restore --from D:\backups\automatrpa-2026-11-29.zip --recovery-key E:\recovery.key
   ```

   - A CLI abre a chave de recuperação com a frase secreta e recupera a chave mestra a partir da cópia no
     manifesto.
   - A CLI envia a chave mestra ao core num campo secreto. A frase secreta nunca sai da CLI.
   - O core confere o selo, cada arquivo, os caminhos e a versão do schema. Um backup feito por um core mais
     novo é recusado.
   - O core prepara os arquivos em `restore\`, embrulha a chave mestra com a chave protetora deste servidor e
     aposenta os protetores do servidor antigo.
3. `automatrpa maintenance off` reinicia o serviço do core em operação normal. Antes de abrir qualquer coisa, ele
   move os arquivos preparados para a pasta de dados, um item por vez. Se uma inicialização parar no meio, a próxima termina a movimentação. Uma
   restauração que não foi preparada por inteiro é descartada. A trilha de auditoria restaurada registra a
   restauração (`admin.restore_backup`, etapa `applied`).

Em **outro servidor**, restam três passos depois da restauração:

- **Certificado TLS.** Defina-o depois de a restauração ser aplicada: `automatrpa tls set-certificate --tls-pfx
  <arquivo>`, e reinicie o core (`automatrpa maintenance off` de novo). Até lá, o core não começa a operar.
- **Chave de promoção.** Crie uma nova (`automatrpa promotion key create`). Depois fixe-a de novo em cada
  produção que importa desta instalação (ADR-010).
- **Agentes.** Registre-os de novo (DEC-94). Eles fixam a chave TLS do servidor antigo.

As execuções que estavam vivas quando o backup foi feito ficam
`interrupted` quando o core se reconcilia com os agentes (RF-009).

## 3. RPO e RTO

Cada empresa escolhe o seu RPO e o seu RTO (RNF-015). Assim se cumprem:

- **RPO** é o tempo entre dois backups. Agende `automatrpa backup create` com o Agendador de Tarefas do Windows,
  sob uma conta de administrador, no intervalo escolhido. Copie cada arquivo para fora do servidor.
  - As execuções iniciadas depois do último backup se perdem.
  - Um segredo criado ou substituído depois dele precisa ser informado de novo.
- **RTO** é o tempo para:
  - instalar os binários (`automatrpa install core`, que cria a chave protetora);
  - iniciar o core em modo de manutenção;
  - restaurar o arquivo e definir o certificado;
  - registrar os agentes.

  As verificações e a preparação leem o arquivo duas vezes. Meça a restauração de um backup do seu tamanho num
  servidor de teste e mantenha esse tempo no manual de operação.
- Teste uma restauração num servidor separado periodicamente. A chave de recuperação e a sua frase secreta são
  necessárias todas as vezes.

## 4. Limites do que foi validado

- **Testes em Linux.** O backup, a restauração numa pasta de dados limpa e a restauração sobre a mesma
  instalação com `--replace` rodam nos testes (CA-018.4). Os mesmos testes também cobrem:
  - uma frase secreta errada ou a chave de recuperação de outra instalação;
  - um arquivo alterado, um manifesto alterado ou um arquivo a mais;
  - uma restauração fora do modo de manutenção;
  - uma restauração que parou no meio.
- **Windows.** A restauração entre dois Windows Servers, com o serviço, o pipe nomeado e a chave protetora CNG,
  está descrita em [`windows-validation.md`](../quality/windows-validation.md), com o que foi e o que não foi
  executado.
