# ADR-010 — Assinatura dos pacotes de promoção e gestão das chaves

**Estado:** Proposta em 31/10/2026. A aceitação depende das respostas às questões Q-10.1 a Q-10.7 e do protótipo PoC-06 (seção "Validação").
**Decisões relacionadas:** DEC-23, DEC-26, DEC-27, DEC-34, DEC-35, DEC-50, DEC-53
**Requisitos afetados:** RF-027 (CA-027.2, CA-027.4), RF-018, RF-020, RF-024, RF-011, RF-026, RNF-002, RNF-003, RNF-012

## Contexto

Entre instalações separadas, uma versão vai do desenvolvimento para a produção num pacote exportado de uma e importado na outra (RF-027). O modelo de ameaças mostrou que o hash de integridade dentro do pacote não basta: quem altera o pacote recalcula o hash (T-05, risco residual médio). A proposta P-01, aprovada pela DEC-53, virou regra do RF-027: o pacote é assinado com a chave da instalação de origem, e a produção só importa pacotes de origens cadastradas pela CLI local. Esta ADR decide como assinar, onde guardar a chave e como a produção confia na origem.

Restrições já aprovadas, que esta ADR não reabre:

- **Conteúdo do pacote** (RF-027). O pacote leva:
  - a versão do fluxo e as versões dos tipos de etapa usados;
  - as bibliotecas exigidas;
  - as credenciais referenciadas só pelo nome.

  Nenhum valor de segredo vai no pacote (RF-011, RNF-003).
- **Validação no destino antes de ativar** (RF-027):
  - integridade;
  - bibliotecas no catálogo de produção (DEC-23, RF-024);
  - credenciais cadastradas;
  - compatibilidade de contrato.

  Um pacote alterado depois da exportação é recusado (CA-027.2). O que roda em produção tem o mesmo hash do que foi testado (CA-027.4).
- **Aprovação** (DEC-27). A ativação em produção exige um usuário com permissão de aprovação; a autoaprovação é permitida, com auditoria e alerta (DEC-53, P-04). A assinatura prova a origem e a integridade, não a aprovação.
- **Modo Misto** (DEC-26, RF-026). A promoção é interna: os dois ambientes compartilham o mesmo core e o mesmo banco.
- **Operações sensíveis só pela CLI local** (RF-018, DEC-35, T-14). Quem é administrador do Windows no servidor controla a instalação por desenho.
- **Rede interna, muitas vezes sem internet** (CA-024.5). O pacote viaja como arquivo (compartilhamento, mídia removível). Não pode depender de autoridade de carimbo de tempo, log de transparência nem CA na internet.
- **Plataforma** (ADR-003, AP-08). C# no .NET 10, Windows Server 2019, 2022 e 2025. O código específico do Windows fica nos módulos de plataforma.
- **Dependências** (RNF-012). Cada uma precisa de licença compatível e justificativa.

## Alternativas

### Formato da assinatura

| Opção | A favor | Contra |
| --- | --- | --- |
| A. Manifesto JSON com o SHA-256 de cada arquivo, assinado num envelope DSSE (*Dead Simple Signing Envelope*, o envelope do in-toto e do Sigstore) | Formato pequeno e aberto: assina os bytes exatos do manifesto, sem canonicalização; o tipo do conteúdo (`payloadType`) entra na assinatura e impede que uma assinatura de outro uso seja aproveitada; o identificador da chave e o algoritmo vão no envelope, o que permite trocar de algoritmo depois; implementável só com a biblioteca padrão do .NET (ECDSA, SHA-256, ZIP); verificável com ferramentas externas | Código da casa para o envelope e o manifesto, pouco, mas a testar; não traz cadeia de certificados (a confiança vem do cadastro, ver abaixo) |
| B. CMS/PKCS#7 (`SignedCms`) com certificado X.509 | Padrão antigo e suportado pela biblioteca padrão; integra com a PKI da empresa e com chaves em repositório de certificados | ASN.1 e CMS são complexos de usar corretamente (atributos assinados, cadeia, revogação); a revogação por CRL ou OCSP exige rede; a validade do certificado expira e precisa de renovação mesmo sem troca de chave |
| C. JWS (JSON Web Signature) | Conhecido de quem trabalha com APIs | Exige biblioteca ou implementação própria; mais opções (cabeçalhos, algoritmos) que precisam ser travadas; nada a mais que o DSSE para este uso |
| D. Sigstore (cosign, Rekor, Fulcio) | Estado da arte para cadeia de suprimentos | Feito para identidade federada e log de transparência na internet; sem internet sobra só a assinatura por chave, que é a opção A. Descartada |
| E. OpenPGP (GnuPG) | Ferramenta conhecida | Ferramenta externa no Windows Server, formato complexo, licença GPL da ferramenta principal. Descartada |

### Algoritmo

| Opção | A favor | Contra |
| --- | --- | --- |
| 1. ECDSA P-256 com SHA-256 | Disponível no CNG das três versões do Windows Server e no .NET sem dependência; aceito por FIPS 186; chaves e assinaturas pequenas; suportado por provedores de TPM e HSM | Não resiste a computador quântico (vale para todas as opções clássicas) |
| 2. RSA-3072 com PSS | Igualmente universal | Chaves e assinaturas maiores; geração mais lenta; sem ganho de segurança para este uso |
| 3. Ed25519 | Simples e rápido | Sem classe pública no .NET 10: exigiria uma dependência de criptografia |
| 4. ML-DSA (pós-quântico) | Resistente a computador quântico; já tem API no .NET 10 | Depende de suporte do sistema operacional, ausente no Windows Server 2019 e 2022 (a confirmar no 2025). Fica como migração futura, possível porque o envelope identifica o algoritmo |

### Guarda da chave privada

| Opção | A favor | Contra |
| --- | --- | --- |
| I. Chave CNG persistida no repositório de chaves da máquina, marcada como não exportável, com permissão só para a conta de serviço do core | Nativo do Windows, sem dependência; a chave não sai como arquivo nem por API; o mesmo código serve para TPM e HSM trocando o nome do provedor (*Key Storage Provider*) | Um administrador do Windows ainda pode usar a chave (T-14, aceito por desenho); sem cópia de segurança: perder o servidor exige gerar outra chave e recadastrar |
| II. TPM (*Microsoft Platform Crypto Provider*) | Chave presa ao hardware, não extraível nem por administrador | Nem todo servidor ou VM tem TPM utilizável; trocar de máquina exige nova chave |
| III. HSM da empresa, pelo provedor CNG do fabricante | Padrão de empresas com exigência maior | Custo e dependência do fabricante; não pode ser o padrão |
| IV. Arquivo com a chave cifrada por DPAPI | Simples; permite cópia de segurança | O arquivo exportável é mais um lugar de onde a chave pode sair; nenhum ganho real sobre a opção I |

### Confiança na origem

| Opção | A favor | Contra |
| --- | --- | --- |
| α. Chaves públicas fixadas: o administrador da produção cadastra, pela CLI local, a chave pública de cada origem, conferindo a impressão digital por um canal à parte | Simples, sem rede, sem expiração; é o que a DEC-53 descreve; a remoção do cadastro revoga na hora | A conferência da impressão digital é um passo manual; cada produção cadastra cada origem |
| β. Certificados X.509 emitidos pela PKI da empresa, com a raiz cadastrada na produção | Reaproveita a PKI existente; troca de chave sem recadastro | Revogação depende de CRL ou OCSP alcançáveis; certificados expiram; muitas empresas não têm PKI própria para isso |

## Decisão

**A + 1 + I + α**, com o provedor de chaves configurável para TPM ou HSM (II, III).

1. **Pacote.** Um arquivo ZIP com:
   - `manifest.json`: versão do formato, identificador único do pacote, identificador e nome da instalação de origem, quem exportou e quando, fluxo e versão, tipos de etapa e versões, bibliotecas exigidas (nome, versão exata e hash do catálogo), nomes das credenciais e conexões referenciadas, o SHA-256 de cada arquivo do conteúdo e o hash do conteúdo da versão (o mesmo do CA-027.4);
   - os arquivos do conteúdo (o fluxo, os tipos de etapa e seus manifestos);
   - `signature.dsse.json`: o envelope DSSE sobre os bytes exatos do `manifest.json`, com `payloadType` `application/vnd.automatrpa.promotion.v1+json`, o identificador da chave (impressão digital) e a assinatura.
2. **Algoritmo.** ECDSA P-256 com SHA-256. O algoritmo fica identificado no envelope, para que uma troca futura (por exemplo, ML-DSA) seja uma nova versão do formato, sem ambiguidade.
3. **Chave da instalação.** Uma chave por instalação que exporta, criada pela CLI local (na configuração inicial dos modos Desenvolvimento e Misto, ou depois por comando). Fica no repositório de chaves CNG da máquina, não exportável, com acesso só para a conta de serviço do core. O provedor é o de software por padrão e pode ser trocado na criação pelo TPM ou pelo provedor de um HSM. A chave não tem cópia de segurança: perder ou trocar o servidor significa gerar outra chave e recadastrá-la nas produções.
4. **Cadastro de origens na produção.** Pela CLI local, o administrador cadastra a chave pública de cada origem (arquivo exportado pela CLI da origem), confere a impressão digital mostrada pelas duas CLIs e dá um nome à origem. O cadastro, a remoção e cada importação vão para a auditoria (RF-020).
5. **Importação.** O pacote é tratado como entrada não confiável até ser verificado, nesta ordem:
   1. limites de tamanho e de quantidade de arquivos; nomes sem caminho absoluto, `..`, duplicados ou ligações;
   2. assinatura do envelope com uma chave cadastrada e ativa, e `payloadType` esperado;
   3. só então o `manifest.json` é lido; cada arquivo do ZIP precisa constar dele com o mesmo SHA-256, e nenhum arquivo a mais é aceito;
   4. as validações do RF-027 (bibliotecas com o mesmo hash no catálogo de produção, credenciais cadastradas, contrato).

   Uma falha em qualquer passo recusa o pacote inteiro, com o motivo na resposta e na auditoria (CA-027.2). Um pacote já importado (mesmo identificador) não cria nova versão.
6. **Ativação.** A importação aceita só deixa a versão disponível. A ativação em produção continua sendo a promoção do RF-027, por aprovador (DEC-27). A assinatura não substitui a aprovação.
7. **Modo Misto.** A promoção interna não usa assinatura, porque não atravessa nenhuma fronteira de confiança: o core é o único gravador do banco (AP-04). O hash do conteúdo continua sendo verificado (CA-027.4).

### Regras

- **Segredos.** A exportação recusa um pacote que contenha qualquer valor de segredo. Credenciais e conexões só vão pelo nome (RF-011).
- **Bibliotecas.** O pacote não leva os arquivos das bibliotecas, só a referência com hash. A produção exige o mesmo hash no seu catálogo, não só o mesmo nome e versão (RF-024, DEC-23).
- **Rotação e revogação.** Trocar a chave da origem é um comando da CLI local, que gera a nova chave e exporta a chave pública. A produção cadastra a nova e remove a antiga quando quiser. Pacotes assinados por uma chave removida passam a ser recusados. Versões já importadas ou ativas não são afetadas, e a auditoria guarda a chave que assinou cada uma.
- **Hora da assinatura.** A data que vai no manifesto é informativa: sem carimbo de tempo confiável, ela não é usada para aceitar ou recusar.
- **Interface de provedor.** Assinar e verificar ficam atrás de uma interface do módulo de plataforma (AP-08), com o provedor CNG como implementação da v1.

## Justificativa

- **O DSSE é o menor formato que resolve o problema.** A assinatura cobre os bytes exatos do manifesto, então não há canonicalização de JSON a acertar. O `payloadType` assinado impede que uma assinatura de outro contexto seja reaproveitada. O manifesto com o hash de cada arquivo faz o ZIP inteiro ficar coberto, sem assinar o ZIP em si, cujo formato varia entre ferramentas. Tudo isso cabe na biblioteca padrão do .NET (RNF-012). O CMS faria o mesmo trabalho com muito mais complexidade e traria expiração e revogação que dependem de rede.
- **ECDSA P-256** funciona nas três versões do Windows Server, no CNG e nos provedores de TPM e HSM, sem dependência. O identificador de algoritmo no envelope mantém aberta a migração pós-quântica.
- **Chave não exportável no CNG.** A chave não existe como arquivo copiável, e o mesmo código atende TPM e HSM. A ausência de cópia de segurança é deliberada: uma chave de assinatura não guarda dados. Perdê-la custa um recadastro, enquanto copiá-la multiplica os lugares de onde pode vazar.
- **Chaves fixadas** são o modelo da DEC-53 e funcionam sem rede. A conferência da impressão digital é o único passo manual, e acontece uma vez por origem. A PKI da empresa fica como evolução (Q-10.4).
- **A assinatura não substitui a aprovação.** Ela fecha a T-05 (adulteração no caminho). A T-02 (código próprio levado à produção) continua tratada pela aprovação e pelos avisos de autoaprovação (DEC-27, DEC-53).
- **Sem assinatura no modo Misto** porque o pacote não sai do core. Assinar ali só acrescentaria uma chave para guardar sem fechar nenhuma ameaça.

## Consequências

- **Positivas.**
  - O CA-027.2 vale contra quem altera o pacote e recalcula o hash: o risco residual da T-05 cai de Médio para Baixo.
  - Nenhuma dependência nova. Pacote e envelope são formatos abertos, verificáveis fora da plataforma.
  - TPM e HSM são opções de instalação, não mudanças de código.
- **Negativas e custos assumidos.**
  - O envelope, o manifesto e a importação defensiva são código da casa, sensível, e precisam de testes de adulteração permanentes.
  - A conferência da impressão digital depende de o administrador fazê-la. A CLI deve exigir a confirmação explícita e mostrar a impressão digital de forma legível.
  - Perder o servidor de origem exige gerar uma nova chave e recadastrar as produções.
  - Um administrador do Windows na origem consegue assinar qualquer pacote (T-14, aceito). A aprovação em produção continua sendo a barreira contra código indevido.
- **O que precisa ser feito em decorrência.**
  - RF-018: acrescentar aos comandos de administração local a criação e a rotação da chave de promoção, a exportação da chave pública e o cadastro, a listagem e a remoção de origens. Isso altera a tabela do RF-018 e exige aprovação dos mantenedores, no PR do aceite.
  - RF-020: acrescentar à lista de eventos a criação e a rotação da chave, o cadastro e a remoção de origens e cada importação aceita ou recusada.
  - Arquitetura v0: atualizar o resíduo da T-05 e citar a chave de promoção entre os ativos protegidos.
  - Formato: publicar o esquema do `manifest.json` e do envelope, com versão.
  - Guia de instalação: criação da chave, escolha do provedor (software, TPM, HSM), conferência da impressão digital e procedimento de perda da chave.

## Validação

Antes da aceitação, um protótipo descartável (DEC-50), fora do `main`, numa branch `poc/poc-06-promotion-signing`:

1. **Exportar e importar** um pacote com um fluxo, dois tipos de etapa, bibliotecas e credenciais por nome, de uma instalação simulada para outra. O hash do conteúdo é igual nos dois lados (CA-027.4).
2. **Chave CNG não exportável** criada pela CLI no repositório da máquina, usada pela conta de serviço do core (conta virtual de serviço) e recusada para outra conta comum. Tentar exportá-la falha.
3. **Adulteração.** Cada caso é recusado com o motivo certo:
   - um byte alterado num arquivo do conteúdo;
   - o manifesto editado e o hash recalculado;
   - um arquivo acrescentado ou removido;
   - a assinatura de outro pacote;
   - um `payloadType` diferente;
   - uma chave não cadastrada;
   - uma chave removida do cadastro;
   - nomes com `..` ou caminho absoluto;
   - um ZIP acima do limite ou com milhares de entradas;
   - um ZIP malformado.
4. **Repetição.** Importar de novo o mesmo pacote não cria nova versão.
5. **Rotação.** Uma nova chave na origem, cadastrada na produção; pacotes da chave antiga recusados depois da remoção dela; versões já importadas intactas.
6. **Interoperabilidade.** O envelope é verificado por uma ferramenta externa (por exemplo, OpenSSL com a chave pública), para confirmar que o formato não depende do código da casa.
7. **Windows Server 2019, 2022 e 2025.** Criação da chave, assinatura e verificação nas três versões, com assinatura numa versão e verificação em outra. TPM se a VM oferecer um (opcional).
8. **Medição.** Tempo para assinar e verificar um pacote de referência de 50 MB.

Execução: formato, testes de adulteração e interoperabilidade no Linux, com uma chave em memória no lugar do CNG. O item 2 e o item 7 exigem o Windows Server e só serão declarados verificados se executados lá.

O que reabriria a decisão:

- a chave CNG não exportável não puder ser usada por uma conta de serviço sem privilégio;
- a verificação externa do envelope não for possível sem código da casa;
- os mantenedores preferirem integrar com a PKI da empresa já na v1 (Q-10.4).

## Questões para os mantenedores

| ID | Questão | Recomendação |
| --- | --- | --- |
| Q-10.1 | Formato da assinatura: envelope DSSE sobre um manifesto com o hash de cada arquivo, ou CMS/PKCS#7 com certificado X.509? | DSSE com manifesto, pelas razões da "Justificativa" |
| Q-10.2 | Algoritmo: ECDSA P-256 com SHA-256? | Sim, com o algoritmo identificado no envelope para a migração pós-quântica |
| Q-10.3 | Guarda da chave: CNG não exportável no repositório da máquina por padrão, com TPM e HSM como opção na criação, e sem cópia de segurança da chave? | Sim; a perda da chave se resolve com chave nova e recadastro |
| Q-10.4 | Confiança na origem: chaves públicas fixadas pela CLI local, com conferência da impressão digital, ou certificados da PKI da empresa? | Chaves fixadas na v1, que é o modelo da DEC-53; PKI da empresa como evolução, com ADR própria se aparecer a demanda |
| Q-10.5 | Assinar também a promoção interna do modo Misto? | Não: ela não atravessa fronteira de confiança; o hash do conteúdo continua verificado |
| Q-10.6 | Rotação e revogação: troca de chave pela CLI da origem, recadastro na produção e recusa de pacotes de chaves removidas, sem afetar versões já importadas? | Sim |
| Q-10.7 | Limites provisórios da importação? | Pacote de até 100 MB e até 10 000 arquivos, configuráveis, revistos com as medições do PoC-06 |
