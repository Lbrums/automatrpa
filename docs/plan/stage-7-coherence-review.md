# Revisão de coerência da Etapa 7 — rodada completa antes do M0

**Estado:** Feita em 04/11/2026. As correções que só alinham textos a decisões já aprovadas entraram no mesmo PR deste relatório (seção 3). As recomendações das questões Q-R7.1 a Q-R7.8 (seção 4) foram aprovadas pelos mantenedores em 04/11/2026 (DEC-84) e aplicadas no PR de aceite.
**Escopo:** todos os documentos de `docs/` e o `CLAUDE.md`: Relatório de Descoberta, Especificação de Requisitos, Registro de decisões, ADR-001 a ADR-012, Arquitetura v0, Modelo de dados (e o SQL), Especificação da API (e o OpenAPI), Estratégia de testes e Plano de entregas.
**Base:** DEC-83 (Q-E6.2): a Etapa 7 faz uma rodada completa antes do M0 e uma curta no fim de cada marco.

## 1. Método

1. **Verificação automática das referências.** Um *script* leu todos os documentos e conferiu:
   - que cada DEC-nn, ADR-nnn, RF-nnn, RNF-nnn e CA-nnn.n citado existe na sua fonte de verdade;
   - que cada link relativo aponta para um arquivo existente;
   - que as faixas de critérios da matriz de rastreabilidade ("CA-011.1 a 6") batem com os critérios definidos em cada requisito;
   - que todo critério de aceitação aparece no critério de saída de algum marco do Plano de entregas.
2. **Leitura cruzada.** Cada documento foi lido contra as decisões posteriores a ele. A pergunta era: o texto ainda diz o que as DEC-68 a DEC-83 decidiram?

## 2. Resultado da verificação automática

| Verificação | Resultado |
| --- | --- |
| Identificadores citados e não definidos | Nenhum. As únicas ocorrências fora da numeração do projeto são números de requisitos do produto de referência, nas justificativas da Especificação (Q-R7.5) |
| Links relativos quebrados | Nenhum |
| Faixas de critérios da matriz | Todas batem com os 150 critérios definidos |
| Critérios sem marco | **16 critérios** não aparecem no critério de saída de nenhum marco (Q-R7.1) |

O *script* é o rascunho do verificador de rastreabilidade do M0 (Estratégia de testes, seção 7), e não foi versionado: o verificador do produto é escrito no M0, com testes.

## 3. Achados corrigidos neste PR

Nenhuma destas correções muda requisito, critério ou decisão: elas só fazem o texto repetir o que já foi aprovado.

| ID | Documento | Achado | Correção |
| --- | --- | --- | --- |
| A-01 | Registro de decisões | Cabeçalho de 31/10 e "setenta e oito decisões"; faltavam as DEC-79 a DEC-83 na contagem | Data e contagem atualizadas (83 decisões) |
| A-02 | Mapa da documentação | Estado dizia "Etapa 3 em andamento; PoC-01 encerrada" | Estado atual; este relatório entra no mapa |
| A-03 | `CLAUDE.md` | AP-02 a AP-05 como "Approved as PoC basis", mas a DEC-71 os aprovou em definitivo; RF-029 como P1 sem dizer que entra na v1 (DEC-83) | Estados e nota corrigidos; este relatório entra na tabela de fontes |
| A-04 | Especificação | Cabeçalho de 30/10; "propõe os novos RF-023 a RF-029", que estão aprovados | Data e texto corrigidos |
| A-05 | Especificação | RNF: "metas abertas até a prova de conceito (DP-18)"; matriz do RNF-004: "prova de conceito DP-20" | Apontam para a DEC-70 e para a suíte de contenção da ADR-006 (DEC-75) |
| A-06 | Especificação | RF-011 ("o mecanismo é decidido em ADR"), RF-029 ("decidido junto com a ADR-006") e RF-004 ("transporte decidido em ADR") ainda falavam de ADRs futuras | Citam a ADR-012, a ADR-006 e a ADR-007, sem mudar a regra |
| A-07 | Especificação | A matriz dizia que os componentes seguem a "topologia ainda hipotética H-01" | Texto atualizado; a confirmação formal da H-01 é a Q-R7.6 |
| A-08 | Arquitetura v0 | O diagrama punha a administração local da CLI passando pela API, o que contradiz a Especificação da API (seção 1: os comandos locais não têm rota) | O diagrama separa os comandos de domínio (pela API) da administração local (canal local, ADR pendente) |
| A-09 | Arquitetura v0 | "Pendente de ADR: nenhuma", sem a ADR-011 e a ADR-012 na lista do que foi decidido | Lista o canal de administração local como pendente e acrescenta as ADR-011 e ADR-012 |
| A-10 | Arquitetura v0 | O Modelo de dados (aceito, DEC-79) tem um módulo Promoção, que a Estratégia de testes conta entre os módulos críticos, mas a Arquitetura v0 não o listava | A Promoção entra na tabela de componentes; os pedidos de promoção continuam na Orquestração, como no Modelo de dados |
| A-11 | Arquitetura v0 | T-10 dizia que as quotas de disco "ainda não estão especificadas", mas o RF-010 já as tem (P1, DEC-53); Q-29 não citava a DEC-71 | T-10 e Q-29 atualizados; cabeçalho e base das decisões atualizados |
| A-12 | Modelo de dados | Seção 12 ainda dizia "o cofre não tem ADR"; a seção 6.12 deixava a agregação das recusas "a definir na especificação da API", que já a definiu | Apontam para a ADR-012 e para a seção 2.4 da Especificação da API; a ADR-012 entra nas fontes |
| A-13 | Especificação da API | A lista de comandos locais não tinha os do cofre (ADR-012) | Acrescentados; a ADR-012 entra nas fontes |
| A-14 | Plano de entregas | Fontes com a Estratégia de testes "(proposta)"; M7 com "CA-029.1 a 3, se o P1 entrar", mas a DEC-83 pôs o RF-029 na v1; "CA-012.x da credencial e da revogação" não é um identificador que o verificador entenda | Estratégia como DEC-82; RF-029 sem condição; CA-012.1 |
| A-15 | Estratégia de testes | Falava da "coluna de tarefas" da matriz, que virou a coluna Marco | Texto atualizado |
| A-16 | Relatório de Descoberta | DP-16, DP-18 e DP-20 ainda pendentes; contagem de decisões e próximas etapas da versão 1.0 apresentadas como atuais | DP resolvidas com a decisão de cada uma; as contagens e etapas são marcadas como da versão 1.0, com ponteiro para o Plano de entregas |

## 4. Achados que pedem decisão dos mantenedores

Respostas: todas as recomendações abaixo foram aprovadas pelos mantenedores em 04/11/2026 (DEC-84).

### Q-R7.1 — 16 critérios de aceitação sem marco

O verificador de rastreabilidade bloqueia o PR desde o M0 (DEC-82) e precisa saber, critério a critério, quando cada um passa a ser obrigatório. A coluna Marco da matriz dá o marco por **requisito**, e um requisito com seta (M1 → M4) não diz quais critérios fecham no primeiro marco. Os critérios de saída dos marcos resolvem isso, mas 16 critérios não estão em nenhum:

| Critério | O que pede | Marco recomendado | Motivo |
| --- | --- | --- | --- |
| CA-004.6 | Saída fora do tipo declarado falha como erro permanente | M1 | O manifesto e o esquema das saídas tipadas são pré-requisito do M1 |
| CA-012.2 | Agente de versão incompatível é recusado | M1 | Faz parte do `Hello` do protocolo (ADR-007) |
| CA-012.3 | Agente sem porta de entrada aberta | M1 | O agente inicia a conexão desde o M1 (AP-03) |
| CA-012.4 | Diretório da tentativa removido depois dela | M2 | Limpeza da ADR-006 |
| CA-012.5 | Agente em drenagem conclui as atuais e não recebe novas | M2 | Protocolo e fila; a rota da API vem no M3 |
| CA-012.6 | Duas etapas no mesmo agente não leem os arquivos uma da outra | M2 | Suíte de contenção (ADR-006) |
| CA-017.1 | Especificação e implementação conferidas no CI | M3 | Primeira API |
| CA-017.2 | Mesma chave de idempotência, uma execução | M3 | `POST /runs` |
| CA-017.3 | Erro sem rastro de pilha nem caminho interno | M3 | Erros RFC 9457 |
| CA-017.4 | Token restrito a um fluxo | M7 | Contas de serviço com escopo |
| CA-017.5 | Rota descontinuada avisa e funciona até a data | M8 | Não há rota descontinuada antes da 1.0; o mecanismo é testado com uma rota de teste |
| CA-018.2 | Comandos de domínio com a mesma matriz da API | M3 | CLI de domínio |
| CA-018.5 | Saída estruturada em JSON válido | M3 | CLI de domínio; vale para cada comando novo depois |
| CA-023.2 | Toda transição gera evento com estado anterior, novo e horário | M1 (histórico) → M3 (evento) | O histórico de estados existe no M1; o evento sai no M3 (ADR-009) |
| CA-023.3 | Máquinas publicadas na documentação e na API | M3 | Publicação com a API |
| CA-012.1 | Agente com credencial revogada não conecta | M2 | Já corrigido no M2 (A-14) e listado aqui só para completar |

**Recomendação:** aprovar a tabela e acrescentar ao Plano de entregas uma lista **critério → marco** (seção 5), que o verificador lê. Com isso, o RF-023 passa a M1 → M3 na matriz.

### Q-R7.2 — CA-018.4 fala em "com a chave mestra"

O CA-018.4 diz que um backup restaurado num servidor limpo, "com a chave mestra", reproduz tudo. Pela ADR-012, a chave mestra nunca sai do servidor: a restauração usa o **arquivo de recuperação** e a **frase secreta**, e o PoC-08 provou exatamente isso (F-9). O texto do critério leva a testar outra coisa.

**Recomendação:** trocar por "com o arquivo de recuperação do cofre e a frase secreta (ADR-012)". É mudança de critério de aceitação e exige aprovação (regra 4).

### Q-R7.3 — Administração local no servidor do agente

O RF-018 diz que a administração local roda "apenas no servidor do core". Mas a ADR-006 (DEC-75, Q-06.5) manda rotacionar as senhas das contas de vaga "pela CLI local (RF-018), com auditoria", e as contas de vaga ficam **no servidor do agente**, que pode ser outro. Também falta a rotação das senhas de vaga na lista do RF-018 e nos eventos do RF-020.

**Recomendação:**

- O RF-018 ganha um grupo "administração local do agente", executado no servidor do agente por administrador do sistema operacional: rotação das senhas de vaga e diagnóstico do agente. O cadastro do agente continua com o código de uso único emitido pela CLI do core (T-01).
- O RF-020 registra a rotação das senhas de vaga. O agente não grava no banco (AP-04), então o evento chega ao core pelo protocolo e é gravado lá.
- A ADR do canal de administração local cobre também esse lado.

### Q-R7.4 — Nome do repositório

A DEC-72 diz que os repositórios GitHub seguem o novo nome, mas o repositório único escolhido pela DEC-83 se chama `automatos-core`. Esse é o nome com marca registrada de terceiros (R-11). Renomear depois do M0 quebra mais coisas: *workflows*, *badges*, caminhos de pacotes e links na documentação.

**Recomendação:** renomear o repositório para `automatrpa` antes do M0 e arquivar ou renomear `automatos-client` e `automatos-front`, que estão vazios. O GitHub redireciona o nome antigo. A troca é providência dos mantenedores; o PR seguinte ajusta as referências na documentação (DEC-83 e Plano de entregas).

### Q-R7.5 — Números de requisitos do produto de referência na Especificação

Seis justificativas citam a numeração do documento de referência ("seu RF-12", "seu RNF-02", "seus RF-06, RF-07 e RF-08", "seu RF-03", "RNF-04 da referência", "seu RNF-01"). O próprio Relatório de Descoberta diz que os códigos do produto de referência não são reutilizados, e a regra 5 do `CLAUDE.md` proíbe copiar nomes e estrutura dele. Um número de requisito não é texto copiado, mas revela a estrutura do documento de origem e não serve a quem lê.

**Recomendação:** tirar os números e manter a frase ("a referência mantinha senhas em texto claro"). O texto é justificativa de requisito aprovado, por isso pede aprovação.

### Q-R7.6 — Hipótese H-01 (topologia)

A H-01 (core e 1..N agentes, no mesmo servidor ou em outros) ainda aparece como hipótese "a formalizar em ADR". Na prática ela já está decidida: os AP-02 e AP-03 foram aprovados (DEC-71), a ADR-007 fixou o protocolo entre agente e core, e a ADR-006 e o Plano de entregas a pressupõem.

**Recomendação:** registrar a H-01 como confirmada pela DEC-71 e pela ADR-007, sem ADR própria, e tirar a ressalva da matriz.

### Q-R7.7 — Estado da Arquitetura v0

A Arquitetura v0 segue "Proposta", embora os princípios estejam aprovados (DEC-71) e todos os documentos aceitos dependam dos componentes, da implantação e do modelo de ameaças dela.

**Recomendação:** aceitá-la como base do M0, com os riscos residuais T-02 (alto, com autoaprovação), T-03, T-06, T-07, T-10 e T-11 (médios) mantidos como estão. Cada revisão curta de fim de marco revê esses riscos.

### Q-R7.8 — Papel do Relatório de Descoberta

O mapa da documentação diz que o Relatório de Descoberta é a fonte de verdade do escopo, dos casos de uso, das restrições e dos riscos. Mas as seções de requisitos (4), decisões (7) e próximas etapas (8) ficaram da versão 1.0 e envelhecem: a correção A-16 foi a terceira do tipo.

**Recomendação:** congelar as seções 4, 7 e 8 como histórico da versão 1.0, com um aviso no início de cada uma apontando para a Especificação, o Registro de decisões e o Plano de entregas. As seções de problema, escopo, casos de uso, restrições e riscos continuam mantidas, e a tabela de riscos passa pela revisão curta de cada marco.

## 5. O que esta rodada não cobriu

- O conteúdo técnico de cada ADR contra o código: não há código de produto.
- O `openapi.yaml` contra o catálogo de rotas, além do que o Redocly confere: as rotas sem ✔ ainda não estão no arquivo (Especificação da API, seção 8).
- A tradução dos documentos (DEC-15): continua pendente e fora do M0.

## 6. Próxima rodada

A revisão curta do fim do M0 confere:

- as respostas da seção 4 aplicadas;
- o verificador de rastreabilidade lendo a lista critério → marco;
- o nome do repositório nas referências;
- a ADR do canal de administração local, se já estiver aceita.
