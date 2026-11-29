# Guia da API

Situação: M8 (RNF-018, RNF-017; versão em pt-BR do [`api.md`](../guides/api.md), DEC-157). A API pública está
especificada em [`api-specification.md`](../architecture/api-specification.md), com as regras, e em
[`openapi.yaml`](../api/openapi.yaml), com cada rota, schema e permissão. Este guia é a versão curta para quem
desenvolve chamadas à API. Onde os dois divergirem, valem a especificação e o documento OpenAPI.

## 1. Base, formato e versões

- URL base: `https://<host do core>:<porta da API>/api/v1`. Somente TLS 1.2 ou superior (RNF-002).
- JSON em UTF-8. Os erros são `application/problem+json` (RFC 9457), com um `code` estável e um
  `correlationId`. Nunca há stack trace nem caminho interno.
- Toda resposta traz `X-Correlation-Id`. Envie o seu próprio para acompanhar uma chamada nos logs do core.
- Os horários são RFC 3339 em UTC. As durações são milissegundos inteiros, em campos terminados em `Ms`.
- Mudanças compatíveis (campos novos, tipos de evento novos) acontecem dentro da v1; ignore os campos que
  você não conhece. Uma mudança incompatível só vem em `/api/v2`, depois do prazo de descontinuação do
  RNF-011.
- Uma rota descontinuada continua funcionando até a sua data. Até lá ela envia `Deprecation`, `Sunset` e um
  `Link` para as notas de migração; depois da data ela responde `410 route.retired` (DEC-148). Nenhuma rota
  está descontinuada na v1.

## 2. Autenticação

| Cliente | Credencial |
| --- | --- |
| Uma pessoa no navegador | Cookie de sessão; toda alteração também precisa do cabeçalho `X-CSRF-Token` com o valor de `GET /session` |
| A CLI | `automatrpa login` obtém um token pessoal por `POST /tokens` |
| Um sistema externo | `Authorization: Bearer arp_<prefixo>_<segredo>`, um token de conta de serviço com escopo, validade e revogação imediata (RF-019) |

O valor de um token é mostrado uma vez, quando ele é criado; o core guarda somente o seu hash. Uma chamada sem
credencial responde 401. A única exceção é `GET /health/live`.

## 3. Autorização

- Cada operação exige uma permissão (`x-permission` no documento OpenAPI). Os papéis são concedidos por
  ambiente e, opcionalmente, por pasta.
- Um recurso que você não pode ver responde **404**. Um recurso visível cuja permissão você não tem responde
  **403**.
- No modo misto, as rotas de listagem e de criação recebem `environment=production|development`.

## 4. Escrever com segurança

- `Idempotency-Key` no disparo de uma execução, na criação de um fluxo ou de uma versão, ou numa solicitação de
  promoção. Enviar de novo a mesma chave e o mesmo corpo devolve o recurso original com
  `Idempotent-Replayed: true`.
- Os recursos editáveis devolvem um `ETag`. Uma alteração precisa de `If-Match`: 412 quando a versão está
  desatualizada, 428 quando o cabeçalho falta.
- Requisições demais respondem `429 rate.limited` com `Retry-After` (DEC-147). Espere esse tempo antes de
  tentar de novo.

## 5. Leitura

- As listas paginam por cursor (`limit` até 200, `cursor`, depois `page.nextCursor`), das mais novas para as
  mais antigas.
- Logs, saídas, nomes de artefatos e mensagens de erro vêm do código dos passos. Trate-os como texto não
  confiável (T-09). Os artefatos são baixados como anexos, e cada download é auditado.
- Dados que passaram da retenção respondem `410 run.data_purged` (CA-010.5).
- Avisos em tempo real: `GET /api/v1/events` (Server-Sent Events) e o fluxo de logs de uma tentativa
  (ADR-009). A API continua sendo a fonte da verdade: busque o recurso de novo quando um aviso chegar.

## 6. Exemplo: disparar uma execução e acompanhá-la

```sh
# IDEMPOTENCY_KEY: de 8 a 128 caracteres que nomeiam este disparo, iguais em cada nova tentativa
curl --fail -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: $IDEMPOTENCY_KEY" \
     -H "Content-Type: application/json" \
     -d '{"flow": {"key": "invoices", "environment": "production"}, "parameters": {"customer": "ACME"}}' \
     https://core.example.internal:8443/api/v1/runs
curl --fail -H "Authorization: Bearer $TOKEN" https://core.example.internal:8443/api/v1/runs/<id da execução>
```

O corpo segue `RunCreate` no documento OpenAPI. A resposta é `201` com a execução no estado `queued`. Sem
curl, `automatrpa run trigger --flow invoices --param customer=ACME` e `automatrpa run show <id da execução>`
fazem o mesmo, depois de `automatrpa login`.
