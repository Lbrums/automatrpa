# Arquivos de release: build, SBOM e assinatura

Situação: versão em pt-BR do [`release.md`](../operations/release.md) (RNF-017, DEC-157). M8, DEC-150 e
DEC-153. Requisito: RNF-012 (releases assinadas, um SBOM para cada release, build reproduzível). Os comandos
abaixo rodaram em Linux; a verificação de reprodutibilidade também roda no job `reproducible` de
`.github/workflows/build.yml`. A chave de release fica no Azure Key Vault (seção 4).

## 1. O que uma release contém

`python3 eng/release.py build --out <nova pasta> --version <x.y.z>` escreve:

- `automatrpa-core-<versão>-win-x64.zip`, `automatrpa-agent-<versão>-win-x64.zip` e
  `automatrpa-cli-<versão>-win-x64.zip`: cada host publicado para win-x64, dependente do framework (o servidor
  precisa do runtime do .NET 10, como o instalador espera). A interface web é o `web/dist` construído antes, ao
  lado do core;
- `automatrpa-sbom.cdx.json`: um SBOM CycloneDX 1.5 com cada pacote NuGet dos projetos do produto (a partir dos
  arquivos `packages.lock.json`, com o hash SHA-512 do conteúdo) e cada pacote npm da interface web que não é
  dependência de desenvolvimento (a partir de `web/package-lock.json`, com a sua licença e integridade). O SDK
  Python usa somente a biblioteca padrão;
- `SHA256SUMS`: o SHA-256 de cada arquivo acima;
- depois da assinatura, `SHA256SUMS.sig`: uma assinatura ECDSA P-256 com SHA-256 do `SHA256SUMS`.

`python3 eng/release.py sbom --out <novo arquivo> --version <x.y.z>` escreve somente o SBOM.

## 2. Build reproduzível

As entradas dos ZIPs são ordenadas, e todas têm o mesmo horário e o mesmo modo. O horário é o
`SOURCE_DATE_EPOCH` quando ele está definido, senão o horário do commit. Os binários são construídos com
`ContinuousIntegrationBuild` e `Deterministic`, de modo que nenhum caminho de máquina e nenhum horário de build
entra neles. Dois builds do mesmo commit dão os mesmos bytes:

```sh
python3 eng/release.py build --out ../rel-a --version 0.6.0
git clean -xdf -e global.json
python3 eng/release.py build --out ../rel-b --version 0.6.0
python3 eng/release.py compare ../rel-a ../rel-b   # saída 0: o mesmo SHA-256 para cada arquivo
```

## 3. Verifique uma release

Quem recebe uma release a verifica com a chave pública publicada:

```sh
python3 eng/release.py verify --dir <pasta da release> --public-key eng/release-signing-key.pub.pem
```

O comando sai com 0 somente quando a assinatura do `SHA256SUMS` confere e cada arquivo corresponde ao seu hash.
Sem Python, `openssl dgst -sha256 -verify <chave> -signature SHA256SUMS.sig SHA256SUMS` e
`sha256sum -c SHA256SUMS` (ou `Get-FileHash` no Windows) verificam a mesma coisa.

## 4. A chave de release

A DEC-153 substitui a chave armazenada da DEC-150. A chave de release é uma chave EC P-256 chamada
`release-signing` no Azure Key Vault `kv-arp-rel-6f7tr6ku` (grupo de recursos `rg-automatrpa-release`). Ela não
pode ser exportada, então a chave privada nunca existe fora do cofre: nem no repositório, nem num segredo do
GitHub, nem numa máquina.

- O workflow manual `.github/workflows/release.yml` faz o build duas vezes, compara e assina o `SHA256SUMS` pelo
  cofre (`python3 eng/release.py sign-key-vault ...`). O job entra como a identidade gerenciada
  `id-automatrpa-github` por OpenID Connect: a identidade confia no branch `main` deste repositório por uma
  credencial federada e tem o papel Key Vault Crypto User somente nesse cofre. O cofre devolve a assinatura
  ES256 como `r || s`; o script a escreve como DER, que o `openssl` e o `release.py verify` leem.
- A chave pública é `eng/release-signing-key.pub.pem`. O workflow manual
  `.github/workflows/release-public-key.yml` a lê do cofre e a compara com o arquivo do repositório.
- Recuperação: o cofre guarda as chaves apagadas por 90 dias e recusa a eliminação definitiva (purge
  protection). Uma chave nova significa um arquivo de chave pública novo num pull request. As releases
  assinadas antes continuam verificáveis com o arquivo antigo, a partir do histórico do repositório.

O workflow não publica nada e não envia nenhum artefato. Disponibilizar uma release continua sendo um ato dos
mantenedores (DEC-152).
