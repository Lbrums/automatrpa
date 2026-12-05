# Guias de uso (pt-BR)

Situação: M8 (RNF-017, RNF-018, DEC-157). A documentação de uso do AutomatRPA fica no repositório e é versionada
com cada release. Estes guias são a versão em pt-BR da v1; a versão em inglês fica em
[`docs/guides`](../guides/README.md). As duas versões mudam juntas, no mesmo pull request, e um teste confere
que cada guia em inglês tem o seu par em pt-BR (`tests/AutomatRpa.Architecture.Tests/GuideTranslationTests.cs`).

| Guia | Para | Arquivo |
| --- | --- | --- |
| Instalação pelo programa de instalação (o caminho normal) | quem instala, atualiza ou remove o AutomatRPA | [`instalador.md`](instalador.md) |
| Instalação pela CLI | quem instala o core e os agentes à mão | [`instalacao.md`](instalacao.md), [`seguranca-da-instalacao.md`](seguranca-da-instalacao.md) |
| Assinatura de código dos instaladores | mantenedores | [`assinatura-de-codigo.md`](assinatura-de-codigo.md) |
| Operação | operadores e administradores | [`operacao.md`](operacao.md) |
| Backup e restauração | administradores | [`backup-restauracao.md`](backup-restauracao.md) |
| Desenvolvimento de fluxos | quem desenvolve fluxos | [`desenvolvimento-de-fluxos.md`](desenvolvimento-de-fluxos.md) |
| Desenvolvimento de passos | quem desenvolve passos | [`desenvolvimento-de-passos.md`](desenvolvimento-de-passos.md), [`sdk/python/README.md`](../../sdk/python/README.md) |
| API | integradores | [`api.md`](api.md), [`api-specification.md`](../architecture/api-specification.md), [`openapi.yaml`](../api/openapi.yaml) |
| Segurança e privacidade (LGPD) | segurança e o encarregado de dados | [`seguranca-e-privacidade.md`](seguranca-e-privacidade.md) |
| Compatibilidade e versões | todos | [`compatibilidade.md`](compatibilidade.md) |
| Arquivos de release e a sua verificação | mantenedores e quem recebe uma release | [`release.md`](release.md) |
| Decisões de arquitetura | contribuidores | [`adr/`](../adr/), [`decisions.md`](../decisions.md) |
| Contribuição | contribuidores | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) |

A tabela que liga cada requisito à sua documentação de uso (RNF-018) fica em
[`docs/guides/README.md`](../guides/README.md); as seções citadas lá têm os mesmos números nestes guias.
