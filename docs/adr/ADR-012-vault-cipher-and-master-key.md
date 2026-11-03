# ADR-012 — Cifra do cofre e proteção da chave mestra

**Estado:** Aceita em 03/11/2026 (DEC-81). Os mantenedores aprovaram de antemão as recomendações desta ADR (Q-12.1 a Q-12.7), e o protótipo PoC-08 as confirmou no Linux e no Windows Server 2019, 2022 e 2025, com TPM. O protótipo está na branch `poc/poc-08-vault`, nunca integrada (DEC-50). A abertura desta ADR foi aprovada pela DEC-79 (Q-DM.1 do Modelo de dados).
**Decisões relacionadas:** DEC-81, DEC-31, DEC-34, DEC-35, DEC-50, DEC-77, DEC-79
**Requisitos afetados:** RF-011 (CA-011.1, CA-011.2, CA-011.5, CA-011.6), RF-018 (CA-018.4), RF-019 (segundo fator), RF-020, RNF-003, RNF-015, RNF-016, RNF-012

## Contexto

O RF-011 manda guardar os segredos cifrados em repouso, com uma chave mestra protegida por um mecanismo do sistema operacional, e diz que o mecanismo é decidido em ADR. Ele também exige:

- rotação da chave mestra pela CLI local, sem indisponibilidade das execuções em andamento (CA-011.5);
- que o arquivo do cofre, lido sem a chave mestra, não revele nenhum valor (CA-011.2);
- que o backup do cofre seja inútil sem a chave mestra, e que a guarda da chave faça parte da documentação de instalação.

O RF-018 e o RNF-015 exigem que um backup restaurado num servidor limpo, com a chave mestra, reproduza os segredos (CA-018.4). O Modelo de dados (DEC-79) já separa os metadados dos segredos (banco da plataforma) dos valores (`vault.db`, do módulo do cofre), e coloca no cofre também o segredo do segundo fator das pessoas (RF-019).

Restrições já aprovadas, que esta ADR não reabre:

- **Quem pode o quê** (RF-011, CA-011.1). O valor nunca volta por nenhuma interface, e só chega às tentativas autorizadas, pela entrada padrão (ADR-007).
- **O core é o único gravador** (AP-04) e roda como serviço do Windows, com conta própria e sem privilégio de administrador (Arquitetura v0).
- **Contas de vaga** (ADR-006). As tentativas rodam com contas locais da mesma máquina. Elas nunca podem alcançar a chave mestra, nem mesmo se lerem o arquivo do cofre.
- **Administradores do Windows controlam a instalação por desenho** (T-14).
- **Rede interna, muitas vezes sem internet** (CA-024.5). Nada pode depender de um serviço de chaves na nuvem.
- **Cofres externos ficam fora da v1**, com interface de provedor prevista (DEC-31).
- **Plataforma e dependências** (ADR-003, AP-08, RNF-012). Código específico do Windows nos módulos de plataforma; cada dependência nova precisa de justificativa.
- **Chave de promoção** (ADR-010). Já usa uma chave CNG da máquina, não exportável, com permissão só para a conta do serviço e o SYSTEM, sem cópia de segurança.

## Alternativas

### Cifra e formato

| Opção | A favor | Contra |
| --- | --- | --- |
| A. Envelope em dois níveis: uma chave de dados AES-256 por versão de segredo cifra o valor com AES-256-GCM, e a chave mestra (AES-256) cifra cada chave de dados, também com AES-256-GCM. Os dados associados prendem cada bloco ao cofre, ao segredo, à versão, ao ambiente, ao tipo e à chave mestra | Rotacionar a chave mestra só recifra as chaves de dados, sem tocar nos valores; apagar uma versão apaga a chave dela (apagamento criptográfico); trocar blocos entre linhas é detectado; só a biblioteca padrão do .NET | Mais código que a opção B, e um formato próprio a documentar e testar |
| B. A chave mestra cifra cada valor direto, com AES-256-GCM | Mais simples | A rotação recifra todos os valores; um valor e a chave dele não se separam |
| C. Cifra do arquivo inteiro (SQLCipher ou EFS) | Transparente para o código | SQLCipher é uma dependência nativa e muda o driver do ADR-004; EFS depende do perfil da conta e não protege contra quem roda como ela; nenhum dos dois prende um valor à sua linha |

### Proteção da chave mestra no Windows (o "protetor")

| Opção | A favor | Contra |
| --- | --- | --- |
| I. Chave RSA CNG persistida no repositório da máquina, não exportável, com DACL só para a conta do serviço e o SYSTEM; RSA-3072 no provedor de software, RSA-2048 no TPM. A chave pública cifra a chave mestra com RSA-OAEP e SHA-256 | O mesmo mecanismo da chave de promoção (ADR-010); a proteção vem da chave, não do arquivo; o mesmo código serve para TPM e HSM trocando o provedor; quem cria o cofre (o administrador) só precisa da chave pública | Um administrador do Windows, dono da chave, pode reescrever a DACL (T-14, aceito) |
| II. DPAPI com escopo de máquina | Uma chamada, sem chave a gerir | Qualquer conta da máquina que leia o arquivo abre a chave mestra, inclusive as contas de vaga: o PoC-08 confirmou isso nas três versões |
| III. DPAPI com escopo do usuário da conta virtual do serviço | Só o serviço abre; sem chave a gerir | A configuração inicial precisa rodar dentro do serviço; não tem opção de TPM nem HSM; depende do material DPAPI do perfil do serviço; é um segundo caminho de gestão de chaves, além do da ADR-010 |
| IV. Chave mestra derivada de uma senha digitada a cada início do core | Nada fica no disco | O serviço não sobe sozinho depois de uma reinicialização; incompatível com a operação sem pessoas (RF-007, RF-009) |

### Cópia de recuperação (backup da chave mestra)

| Opção | A favor | Contra |
| --- | --- | --- |
| R1. Par de chaves de recuperação RSA-3072 criado na configuração inicial. O cofre guarda, para cada chave mestra, uma cópia cifrada com a chave pública de recuperação. A chave privada sai do servidor uma vez, num arquivo PKCS#8 cifrado com uma frase secreta (PBKDF2-HMAC-SHA256, 600 000 iterações, AES-256-CBC), e fica guardada fora dele | A rotação acontece sem nenhuma pessoa, porque o core escreve a cópia nova sozinho; os backups antigos continuam restauráveis com a mesma chave de recuperação; nenhuma frase secreta chega ao core; o backup sem o arquivo e a frase é inútil | Mais um segredo para a empresa guardar, e um procedimento a documentar |
| R2. A CLI exporta a chave mestra cifrada com uma frase secreta, a cada rotação | Simples de explicar | Toda rotação exige uma pessoa, e a frase precisa chegar ao core pelo canal local; uma rotação esquecida deixa os backups seguintes sem recuperação |
| R3. Sem cópia (como a chave de promoção) | Nada a guardar | Perder o servidor perde todos os segredos; contraria o CA-018.4 |

## Decisão

1. **Formato (opção A).** Envelope em dois níveis com AES-256-GCM, nonce aleatório de 96 bits e etiqueta de 128 bits.
   - Uma chave de dados nova para cada versão de segredo.
   - Os dados associados de cada bloco levam a versão do formato (`arp-vault/1`), o identificador do cofre, o segredo, a versão, o ambiente, o tipo e, para a chave de dados, a chave mestra.
   - Os valores ficam em `vault.db`, um SQLite do módulo do cofre (ADR-004), com `secure_delete` ligado.
   - Substituir um segredo grava a versão nova e apaga as antigas na mesma transação.
2. **Protetor (opção I).** A chave mestra é cifrada por uma chave RSA CNG persistida no repositório da máquina, não exportável.
   - A DACL dá controle total só ao SYSTEM e à conta do serviço do core, que apaga os protetores aposentados.
   - Provedor de software (RSA-3072) por padrão. TPM (RSA-2048) ou HSM como opção, pelo provedor CNG.
   - O texto cifrado leva o identificador do cofre e o da chave mestra, conferidos ao abrir. O RSA-OAEP do .NET não aceita rótulo.
   - DPAPI fica fora: o de máquina não protege contra as contas de vaga, e o de usuário não traz vantagem sobre o CNG.
3. **Recuperação (opção R1).** Um par de chaves de recuperação, criado na configuração inicial.
   - A frase secreta tem no mínimo 16 caracteres e chega só por digitação oculta ou entrada padrão (RF-018).
   - O arquivo cifrado da chave privada é entregue ao administrador para guarda fora do servidor.
   - Cada chave mestra, a ativa e as aposentadas, guarda a sua cópia de recuperação. Por isso o mesmo arquivo restaura backups de antes e de depois de uma rotação.
4. **Rotação da chave mestra (CA-011.5).** É feita pelo core, numa única transação:
   - gera a chave nova e a cifra para cada protetor ativo e para a chave de recuperação;
   - recifra todas as chaves de dados;
   - aposenta a chave antiga, que perde os protetores e mantém a cópia de recuperação.

   A chave antiga fica na memória por um período curto, para as leituras que começaram antes da gravação. Uma queda no meio da rotação deixa a chave antiga ativa. O comando é da CLI local (RF-018), que pede a rotação ao core.
5. **Troca de protetor** (por exemplo, passar para o TPM).
   - O administrador cria a chave nova pela CLI local, e o cofre a registra como pendente, só com a chave pública.
   - O core cifra a chave mestra para ela, aposenta o protetor antigo e apaga a chave dele.
6. **Restauração num servidor limpo (CA-018.4).**
   - A CLI local do administrador abre a chave de recuperação com a frase secreta e recupera a chave mestra ativa do backup.
   - Ela cria o protetor do servidor novo e aposenta os do servidor antigo.
   - Em seguida o core abre o cofre normalmente.
7. **Memória.** As chaves ficam em vetores fixados e são zeradas ao fim do uso. Um valor só é decifrado para a entrega a uma tentativa e é zerado depois. O .NET não garante que nenhuma cópia sobreviva, e quem é SYSTEM ou administrador pode ler a memória do core (T-14).
8. **Arquivo.** O diretório do cofre dá acesso de modificação à conta do serviço (o SQLite em WAL grava o `-shm` até para ler), controle total ao SYSTEM e aos administradores, e nada às demais contas. Defesa em profundidade: o PoC-08 mostrou que, mesmo com o arquivo legível, o protetor recusa as outras contas.
9. **Sem dependência nova.** AES-GCM, RSA-OAEP, PBKDF2 e CNG vêm da biblioteca padrão do .NET 10. O SQLite usa o driver do ADR-004.
10. **Interface de provedor.** O módulo do cofre expõe uma interface de provedor de valores (DEC-31). A implementação da v1 é esta, e um cofre externo entra depois, sem mudar os fluxos.

## Justificativa

- **O protetor precisa recusar as outras contas da máquina, não só proteger o arquivo.** As tentativas rodam em contas locais (ADR-006). O PoC-08 mostrou o seguinte nas três versões, com o arquivo do cofre deliberadamente legível:
  - com DPAPI de máquina, um usuário comum abre a chave mestra;
  - com a chave CNG, ele recebe `Keyset does not exist` (`Access denied` no TPM), e o administrador também é recusado.
- **Um só mecanismo de chaves.** A chave de promoção (ADR-010) já é uma chave CNG da máquina com a mesma DACL. Usar o mesmo para o cofre reduz o código de plataforma e o que a documentação de endurecimento precisa explicar, e dá TPM e HSM sem código novo.
- **A rotação não interrompe nada, porque as chaves de dados separam a chave mestra dos valores.** Rotacionar 10 000 segredos levou de 0,32 a 0,43 s no Windows. Quatro leitores simultâneos não tiveram nenhuma falha em mais de 65 000 leituras, e uma queda forçada no meio da transação deixou o cofre íntegro na chave antiga.
- **A recuperação por par de chaves tira as pessoas da rotação.** O core escreve a cópia de recuperação com a chave pública, sem frase secreta, e nenhum backup fica sem recuperação por esquecimento. A restauração entre versões diferentes (2025 para 2019, 2019 para 2022 e 2022 para 2025) reproduziu os valores.
- **O custo é baixo.**
  - Abrir o cofre, uma vez no início do core, leva menos de 10 ms com CNG e cerca de 35 ms com TPM.
  - Ler um segredo leva cerca de 20 µs.
  - Gravar leva alguns milissegundos no Windows, por causa da sincronização em disco, o que basta para uma operação rara.

## Consequências

- **Positivas.**
  - O CA-011.2 e o CA-011.5 ganham um mecanismo testado.
  - O CA-018.4 tem um procedimento de restauração com chave de recuperação.
  - A troca para TPM ou HSM não muda o formato.
  - O apagamento de uma versão é definitivo (RNF-016).
- **Negativas e custos assumidos.**
  - A empresa guarda mais um segredo, o arquivo de recuperação e a sua frase, fora do servidor. Perder os dois e o servidor perde os segredos, por desenho.
  - Um administrador do Windows pode reescrever a DACL da chave e usar o cofre (T-14). O TPM não muda isso, porque o administrador pode agir como o serviço.
  - O formato `arp-vault/1` é próprio e precisa de documentação e testes de compatibilidade.
- **O que muda nos requisitos** (aprovado com a DEC-81):
  - O RF-018 ganha os comandos locais da chave de recuperação (criação na configuração inicial e substituição), da troca de protetor e da restauração do cofre.
  - O RF-020 ganha os eventos de rotação da chave mestra, de troca de protetor, de substituição da chave de recuperação e de restauração do cofre.
  - O T-12 da Arquitetura v0 passa a citar a chave de recuperação.
- **O que depende de outra ADR.** O administrador não abre a chave mestra, então a rotação e a ativação do protetor rodam dentro do core. O comando da CLI chega ao core pelo canal de administração local, que ainda não tem ADR (Q-DM.2 do Modelo de dados). Até lá, esses comandos não são implementados.
- **O que precisa ser feito na implementação.**
  - Um diagnóstico da CLI que liste as chaves do cofre que nenhum protetor registrado usa: o PoC-08 deixou uma chave órfã depois de uma execução interrompida.
  - Registrar o protetor antes de depender dele.
  - O guia de instalação com a guarda da chave de recuperação.

## Resultado do protótipo

O PoC-08 rodou em 03/11/2026. O FINDINGS.md da branch `poc/poc-08-vault` tem o detalhe, de F-1 a F-15. A suíte tem 18 casos, todos aprovados:

- no Linux, com o protetor de arquivo usado só em teste, para 1 000 e 10 000 segredos;
- no Windows Server 2019, 2022 e 2025 (`Standard_B2s_v2`, vTPM), com o protetor CNG para 1 000 e 10 000 segredos e com o TPM para 1 000.

| Verificação | Resultado |
| --- | --- |
| Quem abre a chave mestra (arquivo deliberadamente legível por todos) | CNG e TPM: só o serviço e o SYSTEM, nas três versões. DPAPI de máquina: todas as contas. DPAPI de usuário do serviço: só o serviço |
| Exportação da chave privada CNG | Cinco formas recusadas; política de exportação `None` |
| CA-011.2: valores nos arquivos (`vault.db`, `-wal`, `-shm`) | Nenhum encontrado, em UTF-8 ou UTF-16 |
| Adulteração de um segredo guardado (seis formas) e chave mestra de outro cofre | Todas recusadas pela etiqueta GCM ou pela verificação de identificadores |
| Versão antiga depois de substituir o segredo | Nenhuma cópia com `secure_delete`; o controle sem ele deixa o texto cifrado no arquivo |
| CA-011.5: rotação com leituras simultâneas | Nenhuma falha; 10 000 segredos em 0,32 a 0,43 s (CNG) |
| Queda no meio da rotação | Chave antiga ativa, banco íntegro, todos os valores legíveis |
| CA-018.4: restauração em outra VM, de outra versão do Windows | Mesmos valores; frase errada recusada; usuário comum recusado depois; rotação funciona depois da restauração |
| Passagem para o TPM | O core ativou o protetor novo e apagou a chave antiga; os valores continuaram iguais |
| Custo | Abertura: 6 a 9 ms (CNG) e cerca de 35 ms (TPM). Leitura: p50 de 16 a 20 µs. Gravação: 2 a 8 ms no Windows |

## Validação

- O CA-011.1, o CA-011.2, o CA-011.5 e o CA-018.4 viram testes permanentes do produto, com os casos do PoC-08 como ponto de partida (RNF-009):
  - a varredura dos arquivos;
  - as seis adulterações;
  - a rotação com leitores;
  - a queda injetada;
  - a restauração entre servidores.
- O teste de quem abre a chave roda nas três versões do Windows no CI de integração, com uma conta comum que precisa ser recusada.
- Reabre esta ADR:
  - uma vulnerabilidade no AES-GCM ou no RSA-OAEP do CNG;
  - a exigência de um cofre externo na v1 (DEC-31);
  - um uso da chave CNG por uma conta fora da DACL, observado em qualquer versão suportada;
  - a migração para algoritmos pós-quânticos, que o identificador de formato permite fazer.

## Questões para os mantenedores

Os mantenedores aprovaram as recomendações em 03/11/2026, antes do protótipo, e o PoC-08 as confirmou (DEC-81).

| ID | Questão | Resposta |
| --- | --- | --- |
| Q-12.1 | Formato em envelope de dois níveis (chave de dados por versão, chave mestra) com AES-256-GCM? | Sim |
| Q-12.2 | Protetor da chave mestra: chave RSA CNG da máquina, não exportável, com DACL só para o serviço e o SYSTEM, como na ADR-010? | Sim; DPAPI recusado |
| Q-12.3 | TPM ou HSM como opção, pelo provedor CNG, e troca de protetor sem mudar o formato? | Sim, opcional; o padrão é o provedor de software |
| Q-12.4 | Cópia de recuperação por par de chaves (R1), com o arquivo da chave privada cifrado por frase secreta de no mínimo 16 caracteres, guardado fora do servidor? | Sim |
| Q-12.5 | Derivação da frase secreta com PBKDF2-HMAC-SHA256 e 600 000 iterações, da biblioteca padrão, em vez de Argon2id, que exigiria uma dependência? | Sim; revisar se a biblioteca padrão ganhar Argon2 |
| Q-12.6 | Substituir um segredo apaga as versões antigas na mesma transação, com `secure_delete`? | Sim. As execuções em andamento já receberam o valor na entrega |
| Q-12.7 | Rotação e ativação de protetor feitas pelo core, a pedido da CLI local pelo canal de administração local? | Sim. Os comandos esperam a ADR do canal (Q-DM.2) |
