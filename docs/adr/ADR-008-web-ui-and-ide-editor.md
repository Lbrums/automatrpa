# ADR-008 — Tecnologia da interface web e do editor da IDE

**Estado:** Aceita em 30/10/2026 (DEC-74). Os mantenedores aprovaram as recomendações Q-08.1 a Q-08.6, e o protótipo PoC-03 as confirmou (branch `poc/poc-03-web-ui`, nunca integrada; DEC-50), com os ajustes da seção "Resultado do protótipo". Proposta em 30/10/2026.
**Decisões relacionadas:** DEC-74, DEC-03, DEC-08, DEC-10, DEC-15, DEC-25, DEC-28, DEC-44, DEC-50, DEC-73
**Requisitos afetados:** RF-016, RF-025, RF-013 (CA-013.3), RF-015, RF-017, RF-019, RNF-002, RNF-003, RNF-009, RNF-012, RNF-013, RNF-017, RNF-019

## Contexto

A interface web é o único ponto de interação das pessoas com a plataforma (DEC-08, DEC-10). Ela reúne as áreas de Operação, Desenvolvimento (a IDE web), Administração e Auditoria (RF-016). A IDE é o caminho principal para desenvolver (DEC-25) e o componente de interface mais trabalhoso da v1 (R-12). Esta ADR escolhe a tecnologia da aplicação e do editor de código. O canal de eventos em tempo real fica na ADR-009, que depende desta.

Restrições já aprovadas, que esta ADR não reabre:

- **Aplicação estática que usa só a API pública** (AP-06, RF-016, CA-016.1). Isso exclui renderização no servidor e qualquer modelo com estado de tela mantido no core.
- **Segurança no navegador** (RF-016, RNF-003, T-09). A sessão fica em cookie inacessível a scripts, com proteção contra CSRF. A política de segurança de conteúdo (CSP) é restritiva e bloqueia scripts de origem externa (CA-016.4). Nenhum segredo fica no navegador. Logs, saídas, artefatos e páginas capturadas vêm de código não confiável e são exibidos sempre como texto.
- **Instalação sem internet** (CA-024.5, rede interna). Nenhum recurso pode vir de CDN em tempo de execução. Fontes, ícones e workers fazem parte do pacote.
- **Internacionalização** (RNF-017, CA-016.3). Nenhum texto visível fica fixo no código. A v1 sai em pt-BR, e datas e horas aparecem no fuso do usuário, com o fuso indicado (RNF-007).
- **Acessibilidade WCAG 2.2 nível AA** (RNF-013, CA-016.5). Inclui o editor de código, que costuma ser o ponto fraco.
- **Navegadores:** versões atuais de Edge, Chrome e Firefox, em desktop (padrão provisório do RF-016).
- **Editor da IDE** (RF-025):
  - realce de sintaxe para fluxos YAML, expressões `${{ }}` e etapas Python;
  - validação em tempo real com os mesmos erros da publicação (CA-025.2), vindos do validador único em C# pela API (ADR-005, DEC-73);
  - comparação entre versões e exportação em texto (DEC-28);
  - nada disso exige Python na estação (CA-025.1).
- **Fora da v1** (RF-025): depuração passo a passo, navegador ao vivo, edição simultânea e editor visual de fluxos. O diagrama somente leitura (DEC-44) não está fora.
- **Capacidade do projeto** (C-04, R-02). São 1 a 2 mantenedores, ampliados por agentes de IA. Contribuidores já precisam de C# e Python (ADR-003), e a tecnologia da interface é a terceira trilha. Ecossistema grande, componentes acessíveis prontos e ferramentas maduras pesam mais que preferências.
- **Licenças** compatíveis com Apache-2.0, versões fixadas com hash e justificadas (RNF-012).

## Alternativas

### Framework da aplicação

| Opção | A favor | Contra |
| --- | --- | --- |
| A. React com TypeScript | Maior ecossistema e maior base de contribuidores; bibliotecas de componentes acessíveis maduras (React Aria, Radix); escapa texto por padrão (T-09); agentes de IA geram e revisam código React com mais acerto; tipagem estrita com TypeScript | Biblioteca, não framework: roteamento, estado, formulários e i18n são escolhas separadas; ritmo de mudança do ecossistema; terceira linguagem para contribuidores |
| B. Angular com TypeScript | Framework completo e opinativo (rotas, formulários, injeção de dependência, i18n nativo); estável em aplicações corporativas longas; atualizações guiadas por ferramenta | Mais conceitos para aprender; ecossistema de componentes acessíveis menor que o do React; pacote inicial maior; terceira linguagem |
| C. Vue ou Svelte com TypeScript | Simples, pacotes pequenos, curva de aprendizado curta | Ecossistemas menores, menos componentes acessíveis prontos, menor base de contribuidores |
| D. Blazor WebAssembly (C#) | Uma linguagem a menos: interface em C#, como o core; poderia rodar o validador no navegador; arquivos estáticos (atende AP-06) | Baixa o runtime .NET no navegador (pacote inicial de vários MB e partida mais lenta); a CSP precisa liberar `wasm-unsafe-eval`; o editor de código continua sendo JavaScript, acessado por interop; bibliotecas de componentes acessíveis menos maduras; base de contribuidores de interface menor |
| E. Páginas renderizadas no servidor (Razor Pages, Blazor Server, htmx) | Pouco JavaScript | Fere o AP-06 e o RF-016 (aplicação estática só sobre a API pública). Descartada |

### Editor de código da IDE

| Opção | A favor | Contra |
| --- | --- | --- |
| 1. CodeMirror 6 | Modular: carrega só o que usa; modos para YAML e Python; comparação lado a lado (`@codemirror/merge`); acessibilidade tratada desde o desenho (leitores de tela, teclado, toque); estilos injetados aceitam *nonce*, compatível com CSP restritiva; licença MIT | Autocompletar por esquema, realce de `${{ }}` e diagnósticos remotos são extensões a escrever (pouco código, mas nosso) |
| 2. Monaco (editor do VS Code) | Experiência familiar; comparação e minimapa prontos; extensões existentes para YAML com JSON Schema; licença MIT | Pacote grande; feito para desktop e para o VS Code, não para embutir; workers e fontes exigem fontes `blob:` e `data:` na CSP, e a injeção de estilos complica a CSP sem `unsafe-inline` (a verificar no protótipo); a extensão YAML valida no navegador com outro validador, o que diverge do CA-025.2 se não for desligada |
| 3. Área de texto com realce simples | Mínimo de dependências | Não atende validação em tempo real com posição, autocompletar nem comparação; experiência inaceitável para o caminho principal (DEC-25) |

### Onde a IDE valida o fluxo

| Opção | A favor | Contra |
| --- | --- | --- |
| I. Pela API do core, com espera curta após a digitação | Mesmos erros da publicação por construção (CA-025.2); um só validador (DEC-73); o catálogo de tipos de etapa e subfluxos já está no core; cerca de 40 ms por validação com o processo aquecido (PoC-02) | Depende da rede interna e do core; cada pausa na digitação gera uma chamada (precisa de limite de taxa por identidade, RF-017) |
| II. No navegador, com o validador em C# compilado para WebAssembly | Validação sem ida ao servidor | Exige o runtime .NET no navegador e `wasm-unsafe-eval` na CSP; o catálogo precisa ir ao navegador de qualquer forma; duas formas de executar o mesmo validador |
| III. No navegador, com um validador de JSON Schema em JavaScript | Rápido para erros estruturais | Só cobre a estrutura; mensagens diferentes das do validador (fere o CA-025.2) |

## Decisão

**A + 1 + I.**

1. **Aplicação.** React com TypeScript em modo estrito, empacotada como arquivos estáticos (HTML, JavaScript, CSS, fontes e ícones locais), sem nenhum recurso externo em tempo de execução.
2. **Editor.** CodeMirror 6, com extensões da plataforma:
   - realce de YAML, de `${{ }}` (CEL) e de Python;
   - autocompletar guiado pelo JSON Schema `automatrpa/flow/v1` e pelo catálogo de tipos de etapa obtido pela API;
   - diagnósticos vindos da API;
   - comparação entre versões.
3. **Validação.** Sempre pela API do core (validador único da ADR-005). O JSON Schema no navegador serve só para autocompletar e ajuda, nunca para mostrar erros próprios.
4. **Base comum** (propostas, ver Q-08.5):
   - Vite para o build.
   - Cliente da API gerado da especificação OpenAPI do RF-017, o que facilita verificar o CA-016.1.
   - Componentes acessíveis de React Aria.
   - Textos externalizados com FormatJS (ICU MessageFormat).
   - Testes com Vitest (unidade), Playwright (ponta a ponta) e axe-core (acessibilidade).
5. **Hospedagem.** Interface e API na mesma origem (mesmo esquema, nome e porta), para o cookie de sessão restrito ao site e sem CORS. O próprio core serve a interface. O IIS na frente, como proxy reverso, fica como opção documentada (Q-08.3).

### Regras para a interface

- Nenhum HTML vindo de dados é inserido na página. `dangerouslySetInnerHTML`, `eval`, `new Function` e estilos inline vindos de dados são proibidos por regra de análise estática no CI (T-09, RNF-019).
- CSP de referência, entregue pelo servidor: `default-src 'self'; script-src 'self'; style-src 'self' 'nonce-…'; img-src 'self' blob:; font-src 'self'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'`.
  Sem `unsafe-inline` nem `unsafe-eval`. O *nonce* de estilos é necessário (resultado do protótipo): o CodeMirror e o React Aria injetam elementos `<style>` e leem o *nonce* de `<meta name="csp-nonce">`. Por isso o `index.html` é gerado pelo core a cada resposta, com um *nonce* novo e sem cache. Os demais arquivos têm nome com hash e cache imutável.
- Capturas de tela (CA-013.3, CA-025.5) vêm da API como imagens com tipo de conteúdo verificado e são exibidas como `<img>`. Logs e saídas são texto, com listas virtualizadas para volumes grandes.
- Os rastros do Playwright são baixados e abertos no visualizador do próprio Playwright, fora da interface. Não são embutidos na v1 (ver Q-08.4).
- A interface consome eventos em tempo real por uma camada própria, sem conhecer o transporte, que é decidido na ADR-009.
- Telas da v1 em desktop. O código não assume largura fixa, para não fechar a porta ao celular.

## Justificativa

- **React** é a opção com maior oferta de componentes acessíveis prontos. Isso reduz o maior risco desta área: cumprir WCAG 2.2 AA (RNF-013) com 1 a 2 mantenedores sem construir componentes complexos do zero (R-02, R-12). O ecossistema e a base de contribuidores também favorecem um projeto aberto, e o escape de texto por padrão ajuda contra T-09. A fragmentação (rotas, estado, i18n) é tratada fixando as escolhas nesta ADR.
- **Blazor WebAssembly** seria a escolha natural pela linguagem, e por isso consta da Q-08.1. Seu ganho principal, rodar o validador no navegador, não é necessário: o CA-025.2 já é garantido pela API (opção I), e a validação custa cerca de 40 ms no PoC-02. O editor continuaria sendo JavaScript, e a CSP precisaria liberar `wasm-unsafe-eval`.
- **Angular** é uma alternativa sólida e mais opinativa. A diferença decisiva a favor do React é a oferta de componentes acessíveis e de contribuidores; se os mantenedores preferirem um framework completo, Angular é a segunda escolha.
- **CodeMirror 6** é menor e modular, tem acessibilidade como objetivo de desenho e aceita CSP restritiva. O Monaco traz mais pronto, mas puxa um validador YAML próprio que teria de ser desligado e complica a CSP.
- **Validação pela API** é a consequência direta da DEC-73. Validador único, mesmo resultado em toda parte.

Bibliotecas candidatas (licenças declaradas a confirmar no PR que as introduzir; RNF-012):

| Uso | Candidato | Licença declarada |
| --- | --- | --- |
| Aplicação | React, React DOM | MIT |
| Linguagem e build | TypeScript; Vite | Apache-2.0; MIT |
| Editor | CodeMirror 6 (`@codemirror/*`, incluindo `lang-yaml`, `lang-python` e `merge`) | MIT |
| Componentes acessíveis | React Aria Components | Apache-2.0 |
| Rotas | React Router ou TanStack Router (escolha na implementação) | MIT |
| Dados da API | TanStack Query; cliente gerado por `openapi-typescript` | MIT |
| Textos e formatos | FormatJS (`react-intl`) | BSD-3-Clause |
| Testes | Vitest; Playwright; axe-core (`@axe-core/playwright`) | MIT; Apache-2.0; MPL-2.0 (só em teste, não é distribuída) |

## Consequências

- **Positivas.**
  - A interface tem uma pilha definida, e o RF-016 e o RF-025 podem ser detalhados em telas.
  - O CA-025.2 vale por construção.
  - O Playwright passa a servir para os testes da própria interface.
  - A CSP restritiva e a ausência de HTML vindo de dados tornam a T-09 verificável no CI.
- **Negativas e custos assumidos.**
  - TypeScript e React são a terceira trilha para contribuidores (ADR-003). A documentação para contribuidores deve separar as trilhas.
  - As extensões do editor são código da casa e precisam de testes: autocompletar por esquema e catálogo, realce de CEL e diagnósticos remotos.
  - A validação depende do core. Com o core fora do ar, a IDE edita, mas não valida, e deve dizer isso claramente.
  - O ecossistema de npm muda rápido. Dependências fixadas com hash (lockfile), atualização deliberada e varredura de vulnerabilidades e licenças no CI (RNF-012).
- **O que precisa ser feito em decorrência.**
  - API: endpoint de validação de rascunho que devolve os diagnósticos da ADR-005 com linha, coluna e caminho, e endpoints para o JSON Schema e o catálogo de tipos de etapa.
  - Limite de taxa por identidade (RF-017) com folga para validação durante a digitação.
  - CI da interface: formatação, análise estática (incluindo as proibições acima), verificação de tipos, testes, axe-core nas telas principais (CA-016.5) e teste de textos fixos (CA-016.3).
  - Implantação (Arquitetura v0): o core serve a interface e a API na mesma origem. O IIS na frente é opcional, como proxy reverso (URL Rewrite e ARR, instalados à parte), e o guia de instalação documenta os cabeçalhos que ele acrescenta e como removê-los.
  - Editor: `tabindex` explícito na área de edição e editores somente leitura com `EditorState.readOnly`, sem desligar a edição, para que fiquem focáveis (resultado do protótipo).
  - IDE: validar logo ao abrir um arquivo e aplicar a espera só às edições.
  - API: diagnósticos com código e argumentos, com os textos no catálogo da interface (RNF-017). No protótipo, as mensagens do validador ainda vêm em inglês.
  - CI da interface no Windows: navegadores rodando com uma conta comum, porque o Edge não inicia como SYSTEM.
  - ADR-009: escolher o canal de eventos compatível com a mesma origem e com a CSP (`connect-src 'self'`).

## Validação

Antes da aceitação, um protótipo descartável (DEC-50), fora do `main`, numa branch `poc/poc-03-web-ui`:

1. **Pacote estático servido pelo IIS no Windows Server**, sem acesso à internet, com a CSP de referência em cabeçalho. Nenhuma violação de CSP no console de Edge, Chrome e Firefox.
2. **Editor CodeMirror com um fluxo da PoC-02:**
   - realce de YAML e de `${{ }}`;
   - autocompletar de chaves e tipos de etapa a partir do JSON Schema e de um catálogo de exemplo;
   - diagnósticos de uma API de exemplo que chama o validador da PoC-02, iguais aos da CLI nos 44 exemplos (CA-025.2);
   - comparação entre duas versões.
3. **Acessibilidade:**
   - axe-core sem erros críticos numa tela de lista de execuções e na tela do editor (CA-016.5);
   - uso só por teclado do editor e da navegação;
   - verificação manual com NVDA no Windows, se disponível.
4. **Textos:** todos externalizados, com um teste que falha diante de texto fixo (CA-016.3).
5. **Medições propostas:**
   - pacote inicial sem o editor abaixo de 300 KB comprimidos, com o editor carregado só na IDE;
   - primeira tela utilizável em até 2 s na rede interna;
   - diagnóstico visível em até 500 ms após a pausa na digitação.

Execução: build e testes de navegador no Linux. Os itens 1 e 3 (NVDA) exigem o Windows Server e só serão declarados verificados se executados lá.

O que reabriria a decisão:

- o CodeMirror não funcionar sob a CSP de referência sem `unsafe-inline` em scripts;
- a validação pela API não atingir a meta de tempo;
- os mantenedores preferirem Blazor ou Angular (Q-08.1).

### Resultado do protótipo (PoC-03, 30/10/2026)

O protótipo rodou em dois ambientes:

- **Linux:** Chromium e Firefox do Playwright 1.56.
- **Windows Server 2025:** VM no Azure (Standard_B4s_v2, DEC-55), com Edge 156 e Firefox 142. O host foi testado direto (Kestrel) e com IIS + URL Rewrite + ARR na frente.

Detalhes, números e comandos estão no `FINDINGS.md` da branch `poc/poc-03-web-ui`.

| Item | Resultado |
| --- | --- |
| 1. Pacote no Windows Server com a CSP de referência | Confirmado, com *nonce* de estilos. Nenhuma violação de CSP, diálogo ou erro de página nos três navegadores, com o host direto e com o IIS na frente. Scripts externos e inline injetados são bloqueados. A interface não faz nenhuma requisição a outra origem (CA-024.5) |
| 2. Editor CodeMirror | Confirmado. Os 44 exemplos do PoC-02 mostram exatamente os diagnósticos da CLI (código, mensagem, arquivo, linha, coluna e caminho) nos três navegadores (CA-025.2). O autocompletar cobre as chaves do esquema, os tipos de etapa do catálogo, as entradas `with` do manifesto e os nomes em `${{ params.… }}`. A comparação de versões funciona |
| 3. Acessibilidade | Confirmada para o axe e o teclado. O axe (WCAG 2.0, 2.1 e 2.2, níveis A e AA) não encontrou nenhuma violação, de qualquer gravidade, em seis telas, nos três navegadores e nos dois sistemas. Para isso foram necessários dois ajustes no editor (ver "Consequências"). Não há armadilha de teclado: Esc e depois Tab sai do editor. **A verificação com NVDA não foi feita** (a VM não teve sessão interativa) |
| 4. Textos externalizados | Confirmado. Um teste com pseudolocalidade não encontra texto fixo visível nem em `aria-label` (CA-016.3), e o ESLint barra literais em JSX |
| 5. Medições | Metas atingidas, detalhadas abaixo |

Testes:

| Ambiente | Resultado |
| --- | --- |
| Windows, host direto | 152 de 152 |
| Windows, IIS na frente | 152 de 152 |
| Linux, Chromium | 76 de 76 |
| Linux, Firefox | 72 aprovados, 3 instáveis e 1 falha. Os quatro casos vêm do driver do Firefox no Playwright, não da interface: a página estava renderizada |

Medições, com o método de tempo corrigido (registro na própria página):

| Medição | Meta | Resultado |
| --- | --- | --- |
| Pacote inicial, sem o editor | Abaixo de 300 KB comprimidos | 210 KB. O editor (170 KB) carrega só com a IDE |
| Primeira tela | Até 2 s | p95 de 0,29 s no Edge (Windows) e de 0,96 s com rede lenta emulada (20 Mbit/s, 20 ms de RTT) |
| Diagnóstico após a última tecla | Até 500 ms | 305 a 330 ms, dos quais 300 ms são a espera deliberada e 5 a 30 ms a ida e volta da API |
| IDE pronta | Sem meta | Cerca de 0,6 s, dominada pela espera de 300 ms (ver "Consequências") |

Ajustes incorporados a esta ADR:

- *nonce* de estilos obrigatório e `index.html` gerado pelo core;
- configuração acessível do CodeMirror;
- hospedagem pelo core, com o IIS como proxy opcional (cabeçalhos `Server` e `X-Powered-By: ARR/3.0` acrescentados pelo IIS);
- validação imediata ao abrir um arquivo;
- diagnósticos com código e argumentos;
- navegadores do CI do Windows com uma conta comum.

Não verificado: leitor de tela, Windows Server 2019 e 2022, HTTPS com certificado real e rede interna real (a latência foi só emulada). O servidor só entrega arquivos e a API, e o host é o mesmo código .NET 10 nas três versões do Windows.

Nenhuma das condições que reabririam a decisão ocorreu.

## Questões para os mantenedores

Respondidas em 30/10/2026: todas as recomendações foram aprovadas (DEC-74).

| ID | Questão | Recomendação aprovada |
| --- | --- | --- |
| Q-08.1 | Framework da interface: React com TypeScript, Angular, ou Blazor WebAssembly para manter uma só linguagem? | React com TypeScript; Angular como segunda opção |
| Q-08.2 | Editor da IDE: CodeMirror 6 ou Monaco? | CodeMirror 6 |
| Q-08.3 | Hospedagem dos arquivos estáticos: o próprio core os serve na mesma origem da API (instalação mais simples, IIS opcional na frente) ou o IIS serve os arquivos e encaminha a API ao core? Hoje a Arquitetura v0 diz "IIS ou outro" | O core serve por padrão, e o IIS na frente fica como opção documentada; em ambos os casos, mesma origem |
| Q-08.4 | Rastros do Playwright: só download para abrir no visualizador do Playwright na v1, ou embutir o visualizador na IDE? | Só download na v1; capturas de tela continuam visíveis na IDE (CA-025.5) |
| Q-08.5 | Aprovar a base comum (Vite, React Aria, FormatJS, TanStack Query, cliente gerado da OpenAPI, Vitest, Playwright, axe-core), com a escolha do roteador deixada para a implementação? | Sim |
| Q-08.6 | Edição de etapas Python na v1: só realce de sintaxe, ou também autocompletar e análise (que exigiriam um servidor de linguagem Python, no navegador ou no core)? | Só realce na v1, que é o que o RF-025 exige; análise de Python fica para depois, com ADR própria, porque um servidor de linguagem no core seria Python rodando no core (AP-01 só proíbe executar código de etapa, mas a superfície cresce) |
